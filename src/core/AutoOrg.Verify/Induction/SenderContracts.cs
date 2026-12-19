using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// A payload predicate that an actor guarantees for every message of one type it emits, inferred and solver-checked
/// by `aorg prove` (<c>forall m in MsgType: Predicate</c>). <see cref="Stratum"/> 1 contracts are proven from the
/// sender's handlers alone (path conditions, under the other inferred contracts on its inputs); stratum 2 contracts
/// additionally use the sender's own proven state invariants. <see cref="Receivers"/> are the actors whose handlers
/// accept the message only from actors with contracts, so their proofs may assume it. <see cref="Predicate"/> is a
/// readable summary; <see cref="Atoms"/> are every proven conjunct (an empty list with predicate <c>false</c> means the
/// sender never emits the message).
/// </summary>
public sealed record InferredContract(string Sender, string MsgType, string Predicate, int Stratum, int Sites,
    IReadOnlyList<string> Receivers, IReadOnlyList<string> Atoms);

public static partial class InductiveInvariantProver
{
    private sealed partial class ProverContext
    {
        private const string ContractVar = "m";
        private const int MaxContractConstants = 24;
        private const int MaxContractStrings = 12;

        /// <summary>
        /// (sender, message) → proven payload atoms (their conjunction holds at every emit); null when the sender never
        /// emits the message. Pairs without an entry carry no contract.
        /// </summary>
        private readonly Dictionary<(string Sender, string Msg), List<Expr>?> _senderContracts = new();
        private readonly Dictionary<(string Sender, string Msg), int> _contractStrata = new();
        private readonly Dictionary<(string Sender, string Msg), int> _contractSites = new();
        private bool _inferring;

        /// <summary>Receiver actor → "Sender→Message" contracts its proofs assumed on incoming payloads.</summary>
        public Dictionary<string, SortedSet<string>> AppliedContracts { get; } = new(StringComparer.Ordinal);

        private bool IsPureActor(string name) =>
            spec.Actors.Any(a => a.Name == name) && spec.Agents.All(a => a.Name != name) && !_roles.Contains(name);

        /// <summary>
        /// A handler may assume sender contracts only when every allowed sender is a declared actor: the runtime
        /// authenticates internal senders (external ingress cannot use an actor's name), so each payload it accepts was
        /// emitted by one of those actors. Agents, roles and external senders stay unconstrained.
        /// </summary>
        private bool ContractGate(ActorHandler h) =>
            h.HandlerKind == "message" && _messages.ContainsKey(h.MsgType) && !_illTyped.ContainsKey(h.MsgType) &&
            h.AllowedSources.Count > 0 && h.AllowedSources.All(IsPureActor);

        /// <summary>The atoms <paramref name="sender"/> guarantees for <paramref name="msgType"/>; null when it never emits it.</summary>
        private bool TryContract(string sender, string msgType, out List<Expr>? atoms) =>
            _senderContracts.TryGetValue((sender, msgType), out atoms);

        /// <summary>The disjunction, over the handler's allowed senders, of each sender's proven contract (null when unconstrained).</summary>
        private string? SenderContractConstraint(ActorDecl actor, ActorHandler h, SVal payload, SymbolicEncoder enc)
        {
            if (!ContractGate(h)) return null;
            var parts = new List<string>();
            var used = new List<string>();
            foreach (var src in h.AllowedSources.Distinct(StringComparer.Ordinal))
            {
                if (!TryContract(src, h.MsgType, out var atoms) || atoms is { Count: 0 }) return null;
                used.Add($"{src}→{h.MsgType}");
                if (atoms is null)
                {
                    parts.Add("false");
                    continue;
                }
                try { parts.Add(Smt.And(atoms.Select(a => enc.EncodeMessagePredicate(a, ContractVar, payload)).ToArray())); }
                catch (EncodingUnsupportedException) { return null; }
            }
            if (!_inferring)
            {
                var set = AppliedContracts.TryGetValue(actor.Name, out var s) ? s : AppliedContracts[actor.Name] = new(StringComparer.Ordinal);
                set.UnionWith(used);
            }
            return Smt.Or(parts);
        }

        /// <summary>Whether a concrete payload from <paramref name="sender"/> satisfies the contract the encoding assumed.</summary>
        private bool SatisfiesSenderContract(ActorHandler h, string sender, IReadOnlyDictionary<string, object?> payload)
        {
            if (!ContractGate(h) || !TryContract(sender, h.MsgType, out var atoms)) return true;
            if (atoms is null) return false;
            var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [ContractVar] = payload };
            try { return atoms.All(a => ExprEvaluator.ToBool(ExprEvaluator.Evaluate(a, env))); }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { return false; }
        }

        /// <summary>
        /// Infers sender contracts for every actor-to-actor message whose receiving handler accepts it only from actors.
        /// <para>
        /// Stratum 1 is a greatest fixpoint (Houdini) over payload atoms of every such (sender, message): each round
        /// assumes the surviving atoms on every gated input and drops atoms that some emit can falsify, until no atom
        /// is dropped. Every surviving atom then holds at every emit under the surviving contracts, which is sound by
        /// induction over message causality (the first violating message would have been emitted by a turn whose
        /// inputs all satisfied their contracts). Stratum 2 rechecks the remaining atoms with the sender's state
        /// invariants as hypotheses, proven under stratum 1 contracts only, so it adds no circularity. Domain
        /// assumptions are never used here, so these contracts do not depend on their discharge.
        /// </para>
        /// </summary>
        public void InferSenderContracts(IReadOnlyDictionary<string, List<Pred>> invariantsByActor)
        {
            if (!options.InferSenderContracts || options.Artifacts is not null) return;
            var receivers = new Dictionary<(string Sender, string Msg), SortedSet<string>>();
            foreach (var r in spec.Actors)
                foreach (var h in r.Handlers.Where(ContractGate))
                    foreach (var src in h.AllowedSources)
                        (receivers.TryGetValue((src, h.MsgType), out var set) ? set : receivers[(src, h.MsgType)] = new(StringComparer.Ordinal)).Add(r.Name);
            if (receivers.Count == 0) return;

            var candidates = new Dictionary<(string Sender, string Msg), List<Expr>>();
            foreach (var ((src, m), rs) in receivers)
            {
                var sender = spec.Actors.Single(a => a.Name == src);
                if (!EmitsMessage(sender, m)) _senderContracts[(src, m)] = null;
                else candidates[(src, m)] = ContractCandidates(sender, _messages[m], rs, invariantsByActor);
            }

            _inferring = true;
            try
            {
                foreach (var (key, atoms) in candidates) _senderContracts[key] = atoms.ToList();
                var senders = candidates.Keys.Select(k => k.Sender).Distinct(StringComparer.Ordinal).ToList();
                var bySender = senders.ToDictionary(n => n, n => candidates.Keys.Where(k => k.Sender == n).ToList(), StringComparer.Ordinal);
                for (bool changed = true; changed;)
                {
                    changed = false;
                    foreach (var name in senders)
                        changed |= FilterEmits(spec.Actors.Single(a => a.Name == name),
                            bySender[name].ToDictionary(k => k.Msg, k => _senderContracts[k]!, StringComparer.Ordinal), []);
                }
                foreach (var key in candidates.Keys) _contractStrata[key] = 1;
            }
            catch (Exception ex) when (ex is SmtSolverException or EncodingUnsupportedException)
            {
                // Inference is best-effort: without contracts, receivers keep unconstrained inputs.
                RestartSession();
                foreach (var key in candidates.Keys) _senderContracts.Remove(key);
                Notes.Add($"Sender contract inference abandoned ({ex.Message}); actor-to-actor payloads stay unconstrained.");
                _inferring = false;
                return;
            }

            try
            {
                // Stratum 2: atoms stratum 1 dropped, rechecked with the sender's invariants (proven under stratum 1
                // contracts) as hypotheses. Every input, including the sender's own, keeps its stratum 1 contract.
                var stratum2 = new Dictionary<(string Sender, string Msg), List<Expr>>();
                foreach (var name in candidates.Keys.Select(k => k.Sender).Distinct(StringComparer.Ordinal))
                {
                    var keys = candidates.Keys.Where(k => k.Sender == name).ToList();
                    var failed = keys.ToDictionary(k => k.Msg, k => candidates[k].Where(a => !_senderContracts[k]!.Contains(a)).ToList(), StringComparer.Ordinal);
                    if (failed.Values.All(f => f.Count == 0) || !invariantsByActor.TryGetValue(name, out var invariants)) continue;
                    var actor = spec.Actors.Single(a => a.Name == name);
                    try
                    {
                        var hypotheses = SenderHypotheses(actor, invariants);
                        if (hypotheses.Count == 0) continue;
                        FilterEmits(actor, failed, hypotheses);
                        foreach (var k in keys.Where(k => failed[k.Msg].Count > 0)) stratum2[k] = failed[k.Msg];
                    }
                    catch (Exception ex) when (ex is SmtSolverException or EncodingUnsupportedException)
                    {
                        RestartSession();
                        Notes.Add($"{name}: state-dependent sender contracts skipped ({ex.Message}).");
                    }
                }
                foreach (var (k, extra) in stratum2)
                {
                    _senderContracts[k] = [.. _senderContracts[k]!, .. extra];
                    _contractStrata[k] = 2;
                }
            }
            finally
            {
                _inferring = false;
            }

            foreach (var (key, rs) in receivers.OrderBy(kv => kv.Key.Sender, StringComparer.Ordinal).ThenBy(kv => kv.Key.Msg, StringComparer.Ordinal))
            {
                if (!_senderContracts.TryGetValue(key, out var atoms) || atoms is { Count: 0 }) continue;
                InferredContracts.Add(new InferredContract(key.Sender, key.Msg,
                    atoms is null ? "false" : DisplayContract(_messages[key.Msg], atoms),
                    _contractStrata.GetValueOrDefault(key), _contractSites.GetValueOrDefault(key), rs.ToList(),
                    (atoms ?? []).Select(AorgExprPrinter.Print).ToList()));
            }
        }

        public List<InferredContract> InferredContracts { get; } = [];

        /// <summary>The sender's declared invariants that hold initially and survive Houdini under stratum 1 contracts.</summary>
        private List<Pred> SenderHypotheses(ActorDecl actor, List<Pred> invariants)
        {
            if (InitialStateOutsideEncoding(actor) is not null) return [];
            var initial = ActorInstanceState.CreateInitial(actor);
            var holding = invariants.Where(p => HoldsInState(p, initial)).ToList();
            if (holding.Count == 0) return [];
            var outcome = Houdini(actor, holding);
            return outcome.Unknown || outcome.Error is not null ? [] : outcome.Survivors;
        }

        /// <summary>
        /// Drops every atom in <paramref name="contracts"/> (message → atoms, filtered in place) that some emit of
        /// <paramref name="actor"/> can falsify, under <paramref name="hypotheses"/> on the pre-state and the current
        /// contracts on the actor's own inputs, until the remaining atoms hold at every emit. Returns whether any atom
        /// was dropped.
        /// </summary>
        private bool FilterEmits(ActorDecl actor, Dictionary<string, List<Expr>> contracts, List<Pred> hypotheses)
        {
            var active = contracts.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            if (active.Count == 0) return false;
            bool dropped = false;
            void Clear()
            {
                foreach (var atoms in active.Values) atoms.Clear();
                dropped = true;
            }

            ActorEnc enc;
            try { enc = EncodeActor(actor, hypotheses, []); }
            catch (EncodingUnsupportedException)
            {
                Clear();
                return true;
            }
            var goals = new List<(List<Expr> Atoms, Expr Atom, string Goal)>();
            var unsupported = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
            var sites = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var h in enc.Handlers)
                foreach (var site in h.Run.Emits.Where(e => active.ContainsKey(e.MsgType)))
                {
                    var atoms = active[site.MsgType];
                    sites[site.MsgType] = sites.GetValueOrDefault(site.MsgType) + 1;
                    if (site.IllTyped is not null)
                    {
                        dropped |= atoms.Count > 0;
                        atoms.Clear();
                        continue;
                    }
                    var payload = SVal.Record(site.Payload);
                    foreach (var atom in atoms)
                    {
                        string ok;
                        try { ok = enc.Encoder.EncodeMessagePredicate(atom, ContractVar, payload); }
                        catch (EncodingUnsupportedException)
                        {
                            unsupported.Add(atom);
                            continue;
                        }
                        var goal = enc.Script.Fresh($"contract_h{h.Index}_{site.Ordinal}", "Bool");
                        DefineGoal(enc.Script, goal, Smt.And(h.Guard, site.PathCondition), ok, h.Run.Untrusted);
                        goals.Add((atoms, atom, goal));
                    }
                }
            foreach (var (m, n) in sites) _contractSites[(actor.Name, m)] = n;
            foreach (var atoms in active.Values)
                if (atoms.RemoveAll(unsupported.Contains) > 0) dropped = true;

            var indicators = enc.Preds.Select(p => enc.Indicators[p.Name]).ToList();
            while (true)
            {
                var open = goals.Where(g => g.Atoms.Contains(g.Atom, ReferenceEqualityComparer.Instance)).ToList();
                if (open.Count == 0) break;
                SmtSat r;
                if (enc.OneShot)
                    r = CheckSatOneShot(enc, indicators.Append(Smt.Or(open.Select(g => g.Goal))));
                else
                {
                    var any = enc.Script.Fresh("anycontract", "Bool");
                    enc.Script.Assert($"(= {any} {Smt.Or(open.Select(g => g.Goal))})");
                    Session.Send(enc.Script.Flush());
                    r = Session.CheckSat(indicators.Append(any).ToList());
                }
                if (r == SmtSat.Unsat) break;
                if (r != SmtSat.Sat)
                {
                    Clear();
                    break;
                }
                var values = Session.GetValues(open.Select(g => g.Goal).ToList());
                bool progress = false;
                for (int i = 0; i < open.Count; i++)
                    if (values[i].TryGetBool(out var b) && b)
                        progress |= open[i].Atoms.RemoveAll(a => ReferenceEquals(a, open[i].Atom)) > 0;
                dropped |= progress;
                if (!progress)
                {
                    Clear();
                    break;
                }
            }
            return dropped;
        }

        /// <summary>
        /// Candidate payload atoms over <c>m</c>, built generically from the declared field types and the constants and
        /// string literals in the sender's handlers and the receivers' handlers and invariants: bounds and (dis)equalities
        /// against those constants, Boolean fields, enum variants, non-empty strings and ordering between numeric fields.
        /// </summary>
        private List<Expr> ContractCandidates(ActorDecl sender, MsgDecl msg, IEnumerable<string> receiverNames,
            IReadOnlyDictionary<string, List<Pred>> invariantsByActor)
        {
            var exprs = ActorExprs(sender).ToList();
            foreach (var r in receiverNames)
            {
                exprs.AddRange(ActorExprs(spec.Actors.Single(a => a.Name == r)));
                exprs.AddRange((invariantsByActor.GetValueOrDefault(r) ?? []).Select(p => p.Expr));
            }
            var numbers = new SortedSet<double> { 0 };
            var strings = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var e in exprs)
            {
                CollectNumbers(e, numbers);
                CollectStrings(e, strings);
            }
            var constants = numbers.Concat(numbers.Select(n => -n)).Where(double.IsFinite).Distinct()
                .OrderBy(Math.Abs).ThenBy(n => n).Take(MaxContractConstants).ToList();
            var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);

            Expr Field(string name) => new MemberExpr(new IdentExpr(ContractVar), name);
            static Expr Number(double d) => new LiteralExpr(d == Math.Floor(d) && d is > int.MinValue and <= int.MaxValue ? (object)(int)d : d);
            var atoms = new List<Expr>();
            var numeric = new List<string>();
            foreach (var f in msg.Fields)
            {
                if (enums.TryGetValue(f.TypeName, out var variants))
                {
                    if (variants.Count == 0) continue;
                    atoms.Add(variants.Select(v => (Expr)new BinaryExpr("==", Field(f.Name), new IdentExpr(v))).Aggregate((a, b) => new BinaryExpr("||", a, b)));
                    atoms.AddRange(variants.Select(v => new BinaryExpr("!=", Field(f.Name), new IdentExpr(v))));
                    continue;
                }
                switch (SymbolicEncoder.SortOfType(f.TypeName))
                {
                    case SSort.Int or SSort.Real:
                        numeric.Add(f.Name);
                        foreach (var c in constants)
                            foreach (var op in new[] { ">=", ">", "<=", "<", "==", "!=" })
                                atoms.Add(new BinaryExpr(op, Field(f.Name), Number(c)));
                        break;
                    case SSort.Bool:
                        atoms.Add(Field(f.Name));
                        atoms.Add(new UnaryExpr("!", Field(f.Name)));
                        break;
                    case SSort.Str:
                        atoms.Add(new UnaryExpr("!", new CallExpr("is_empty", [Field(f.Name)])));
                        foreach (var lit in strings.Take(MaxContractStrings))
                        {
                            atoms.Add(new BinaryExpr("==", Field(f.Name), new LiteralExpr(lit)));
                            atoms.Add(new BinaryExpr("!=", Field(f.Name), new LiteralExpr(lit)));
                        }
                        break;
                }
            }
            foreach (var a in numeric)
                foreach (var b in numeric.Where(b => b != a))
                    atoms.Add(new BinaryExpr("<=", Field(a), Field(b)));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return atoms.Where(a => seen.Add(AorgExprPrinter.Print(a))).ToList();
        }

        /// <summary>A readable summary of proven atoms: per field, the tightest bounds and the remaining facts.</summary>
        private static string DisplayContract(MsgDecl msg, IReadOnlyList<Expr> atoms)
        {
            // Contradictory atoms all hold only when no emit is reachable, e.g. behind another sender contract.
            var equalities = atoms.OfType<BinaryExpr>().Where(b => b is { Op: "==", Left: MemberExpr, Right: LiteralExpr })
                .GroupBy(b => ((MemberExpr)b.Left).Member);
            if (equalities.Any(g => g.Select(b => AorgExprPrinter.Print(b.Right)).Distinct().Count() > 1) ||
                atoms.OfType<UnaryExpr>().Any(u => atoms.Contains(u.Operand)))
                return "false";
            var shown = new List<Expr>();
            var rest = atoms.ToList();
            foreach (var f in msg.Fields)
            {
                var mine = rest.Where(a => a is BinaryExpr { Left: MemberExpr { Member: var m }, Right: LiteralExpr { Value: var v } } &&
                    m == f.Name && ExprEvaluator.IsNumeric(v)).Cast<BinaryExpr>().ToList();
                if (mine.Count == 0) continue;
                rest.RemoveAll(a => mine.Contains(a));
                double Value(BinaryExpr b) => ExprEvaluator.ToDouble(((LiteralExpr)b.Right).Value);
                if (mine.FirstOrDefault(b => b.Op == "==") is { } eq)
                {
                    shown.Add(eq);
                    continue;
                }
                var lower = mine.Where(b => b.Op is ">" or ">=").OrderByDescending(Value).ThenBy(b => b.Op == ">" ? 0 : 1).FirstOrDefault();
                var upper = mine.Where(b => b.Op is "<" or "<=").OrderBy(Value).ThenBy(b => b.Op == "<" ? 0 : 1).FirstOrDefault();
                if (lower is not null) shown.Add(lower);
                if (upper is not null) shown.Add(upper);
                shown.AddRange(mine.Where(b => b.Op == "!=" &&
                    (lower is null || Value(b) > Value(lower) || Value(b) == Value(lower) && lower.Op == ">=") &&
                    (upper is null || Value(b) < Value(upper) || Value(b) == Value(upper) && upper.Op == "<=")));
            }
            var strings = rest.OfType<BinaryExpr>().Where(b => b.Op == "==" && b.Right is LiteralExpr { Value: string }).ToList();
            foreach (var a in rest)
            {
                // String disequalities are kept as proof atoms but rarely help a reader.
                if (a is BinaryExpr { Op: "!=", Right: LiteralExpr { Value: string } }) continue;
                if (a is UnaryExpr { Operand: CallExpr { Args: [MemberExpr { Member: var m3 }] } } && strings.Any(e => e.Left is MemberExpr { Member: var m4 } && m3 == m4)) continue;
                shown.Add(a);
            }
            return string.Join(" && ", shown.Select(a => a is BinaryExpr { Op: "||" } ? $"({AorgExprPrinter.Print(a)})" : AorgExprPrinter.Print(a)));
        }
    }
}
