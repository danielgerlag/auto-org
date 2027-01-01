using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// Induction on a finite prefix of logical kernel deliveries. The unchanged keys and envelopes cancel:
/// one step replaces one actor's fields and the consumed payload with its new fields and committed outbox.
/// No bound on the number of keys, turns or pending messages enters the query.
/// </summary>
internal sealed class ConservationProver(OrgSpec spec, ConservationDecl claim, SmtSession solver, SmtProofArtifacts? artifacts)
{
    private readonly HashSet<string> _tracked = claim.Left.Concat(claim.Right)
        .Where(t => t.InTransit).Select(t => t.Owner).ToHashSet(StringComparer.Ordinal);

    public InductionObligation Prove(string subject)
    {
        if (spec.Verifications.Any(v => v.EffectList.Count > 0))
            throw new EncodingUnsupportedException(ConservationDecl.EffectsUnsupported);
        if (spec.Agents.Count != 0 || spec.Roles.Count != 0 || spec.Budgets.Count != 0 || spec.Migrations.Count != 0)
            throw new EncodingUnsupportedException("Conservation requires an actor-only org without roles, budgets or migrations.");
        if (spec.Actors.Select(a => a.Name).Distinct().Count() != spec.Actors.Count)
            throw new EncodingUnsupportedException("Ambiguous actor declarations.");
        foreach (var msg in spec.Messages)
            if (msg.Fields.Any(f => f.TypeName is not ("Id" or "Int")) || msg.Fields.Select(f => f.Name).Distinct().Count() != msg.Fields.Count)
                throw new EncodingUnsupportedException($"{msg.Name}: expected unique Int or Id fields.");

        var inputs = spec.Verifications.SelectMany(v => v.ExternalEmits)
            .Concat(spec.Worlds.SelectMany(w => w.Profiles).Select(p => new ExternalEmitSpec(p.ExternalName, p.MsgType, p.TargetActor)));
        foreach (var e in inputs)
            if (_tracked.Contains(e.MsgType) || ExternalIngressGuard.IsInternalPrincipal(spec, e.ExternalName))
                throw new EncodingUnsupportedException($"External input {e.ExternalName}:{e.MsgType} bypasses closed transit accounting.");

        int turns = 0;
        foreach (var actor in spec.Actors)
        {
            if (actor.IsStateless || actor.IsReentrant || actor.Name == ExternalIngressGuard.ExternalTarget ||
                actor.KeyBy is { TypeName: not "Id" } || actor.StateFields.Select(f => f.Name).Distinct().Count() != actor.StateFields.Count ||
                actor.StateFields.Any(f => f.TypeName != "Int" || f.Name == actor.KeyBy?.Name))
                throw new EncodingUnsupportedException($"{actor.Name}: expected a serial actor with distinct Int state and optional Id key.");

            ActorInstanceState initial;
            try { initial = ActorInstanceState.CreateInitial(actor); }
            catch (Exception ex) when (ex is OrgValueTypeException or InvalidOperationException or OverflowException)
            {
                throw new EncodingUnsupportedException($"{actor.Name}: invalid initial state: {ex.Message}");
            }
            if (initial.Fields.Values.Any(v => v is not int))
                throw new EncodingUnsupportedException($"{actor.Name}: expected Int32 defaults.");
            long InitialSum(IReadOnlyList<ConservationTerm> terms) => terms
                .Where(t => !t.InTransit && t.Owner == actor.Name)
                .Sum(t => (long)(int)initial.Fields[t.Field]!);
            if (InitialSum(claim.Left) != InitialSum(claim.Right))
                return new("conservation", subject, InductionStatus.NotInductive,
                    $"A fresh {actor.Name} key has nonzero contribution to {claim}.");

            for (int index = 0; index < actor.Handlers.Count; index++)
            {
                turns++;
                var handler = actor.Handlers[index];
                var msg = spec.Messages.FirstOrDefault(m => m.Name == handler.MsgType);
                if (msg is null || handler.HandlerKind != "message" || handler.IsReentrant ||
                    handler.ParamName == actor.KeyBy?.Name || initial.Fields.ContainsKey(handler.ParamName))
                    throw new EncodingUnsupportedException($"{actor.Name}.{handler.MsgType}: expected a declared serial message handler without shadowing.");
                ValidateBody(actor, handler, msg);
                if (CheckStep(actor, index, msg, subject) is { } failure) return failure;
            }
        }
        return new("conservation", subject, InductionStatus.Proved,
            $"{claim}: zero per fresh key; {turns} handler(s) preserve the sum for arbitrary keys and Int32 payloads. " +
            "Logical kernel steps: closed internal transit, one delivery per pending envelope, no transport loss.");
    }

    private InductionObligation? CheckStep(ActorDecl actor, int index, MsgDecl msg, string subject)
    {
        var script = new SmtScript();
        var encoder = new SymbolicEncoder(spec, script, arrayMaps: false);
        var pre = encoder.FreshState(actor, "pre");
        var payload = encoder.FreshPayload(msg, "input");
        var run = encoder.RunHandler(actor, actor.Handlers[index], pre, encoder.Fresh(SSort.Str, "key"), payload,
            "true", "turn", null, pruneAborts: false);
        foreach (var site in run.Emits)
        {
            if (site.IllTyped is { } why) throw new EncodingUnsupportedException(why);
            if (!_tracked.Contains(site.MsgType)) continue;
            foreach (var target in site.Targets)
            {
                var receiver = spec.Actors.FirstOrDefault(a => a.Name == target);
                if (receiver is null || !receiver.Handlers.Any(h => h.MsgType == site.MsgType && h.AllowedSources.Contains(actor.Name)))
                    throw new EncodingUnsupportedException($"{actor.Name} -> {target}: tracked {site.MsgType} can be dropped (no authorized actor route).");
            }
        }

        var before = new List<string>();
        var after = new List<string>();
        var consumedLeft = new List<string>();
        var consumedRight = new List<string>();
        Add(claim.Left, before, after, consumedLeft);
        Add(claim.Right, after, before, consumedRight);
        var lost = Smt.Not($"(= {Sum(consumedLeft)} {Sum(consumedRight)})");
        var imbalance = Smt.Not($"(= {Sum(before)} {Sum(after)})");
        var violation = Smt.Or(run.Untrusted, Smt.Ite(run.Aborts, lost, imbalance));
        artifacts?.Add("conservation", [subject], $"{actor.Name}/handler{index}", script, [], violation);
        script.Assert(violation);
        solver.Reset(produceUnsatCores: false);
        solver.Send(script.Flush());
        var name = $"{actor.Name} on {msg.Name}";
        switch (solver.CheckSat())
        {
            case SmtSat.Unsat: return null;
            case SmtSat.Sat:
                bool aborted = solver.GetValues([run.Aborts]).Single().TryGetBool(out var b) && b;
                var cti = new CtiReport(name, Bind(pre), Bind(payload.Fields!), [], Bind(aborted ? pre : run.Final.Fields));
                return new("conservation", subject, InductionStatus.NotInductive,
                    $"{name}: {(aborted ? "rollback can discard a nonzero input" : "state and outbox deltas do not balance")} for {claim}.", cti);
            default: return new("conservation", subject, InductionStatus.Unknown, $"Solver returned unknown for {name}.");
        }

        void Add(IReadOnlyList<ConservationTerm> terms, List<string> from, List<string> to, List<string> consumed)
        {
            foreach (var term in terms)
            {
                if (!term.InTransit)
                {
                    if (term.Owner != actor.Name) continue;
                    from.Add(pre[term.Field].Term);
                    to.Add(run.Final.Fields[term.Field].Term);
                    continue;
                }
                if (term.Owner == msg.Name)
                {
                    var amount = payload.Fields![term.Field].Term;
                    from.Add(amount);
                    consumed.Add(amount);
                }
                foreach (var site in run.Emits.Where(e => e.MsgType == term.Owner))
                    foreach (var _ in site.Targets)
                        to.Add(Smt.Ite(site.PathCondition, site.Payload[term.Field].Term, Smt.Zero));
            }
        }
    }

    // Each local list contains at most Int32.MaxValue signed Int32 terms. Widen BEFORE adding:
    // 64 bits are exact for this one step, not a modular representation of the global total.
    private static string Sum(List<string> terms)
    {
        if (terms.Count == 0) return "(_ bv0 64)";
        var sum = new StringBuilder();
        Append(0, terms.Count);
        return sum.ToString();

        void Append(int start, int count)
        {
            if (count == 1)
            {
                sum.Append("((_ sign_extend 32) ").Append(terms[start]).Append(')');
                return;
            }
            int half = count / 2;
            sum.Append("(bvadd ");
            Append(start, half);
            sum.Append(' ');
            Append(start + half, count - half);
            sum.Append(')');
        }
    }

    private List<ModelBinding> Bind(IReadOnlyDictionary<string, SVal> fields)
    {
        var numbers = fields.Where(f => f.Value.Sort == SSort.Int).ToList();
        return numbers.Zip(solver.GetValues(numbers.Select(f => f.Value.Term).ToList()),
            (f, value) => new ModelBinding(f.Key, value.Render())).ToList();
    }

    private void ValidateBody(ActorDecl actor, ActorHandler handler, MsgDecl msg)
    {
        var location = $"{actor.Name} on {msg.Name}";
        bool external = handler.AllowedSources.Any(s => !spec.Actors.Any(a => a.Name == s) || s == "*");
        if (_tracked.Contains(msg.Name))
        {
            if (external)
                throw new EncodingUnsupportedException($"{location}: tracked messages require exclusively internal actor senders.");
            if (spec.Verifications.Any(v => v.Invariants.Any(i => i.TargetCollection == actor.Name)))
                throw new EncodingUnsupportedException($"{location}: a receiver's local invariant can reject a tracked delivery.");
        }
        if (external)
        {
            // CoercePayload rejects non-Int values, but missing/null fields survive. A leading numeric
            // comparison must evaluate each Int (or abort the untracked turn) before any writes/emits.
            var guards = handler.Body.TakeWhile(s => s is RequireStmt).Cast<RequireStmt>();
            foreach (var f in msg.Fields.Where(f => f.TypeName == "Int"))
                if (!guards.Any(g => g.Condition is BinaryExpr { Op: "<" or ">" or "<=" or ">=",
                        Left: MemberExpr { Target: IdentExpr p } m } && p.Name == handler.ParamName && m.Member == f.Name))
                    throw new EncodingUnsupportedException($"{location}: guard possibly null {handler.ParamName}.{f.Name} with a leading numeric `require`.");
        }
        Check(handler.Body);

        void Check(IReadOnlyList<ActorStmt> body)
        {
            foreach (var stmt in body)
                switch (stmt)
                {
                    case RequireStmt r when Condition(r.Condition): break;
                    case AssignStmt { SetAdd: false } a when actor.StateFields.Any(f => f.Name == a.TargetField) && Number(a.Value): break;
                    case IfStmt i when Condition(i.Condition):
                        Check(i.ThenBranch);
                        Check(i.ElseBranch);
                        break;
                    case EmitStmt e when spec.Messages.FirstOrDefault(m => m.Name == e.MsgType) is { } output &&
                        e.Args.Count == output.Fields.Count && e.Targets.Count > 0 &&
                        e.Args.Zip(output.Fields).All(pair => pair.Second.TypeName == "Int" ? Number(pair.First) : Id(pair.First)):
                        break;
                    default: throw new EncodingUnsupportedException($"{location}: unsupported {stmt.GetType().Name} or ill-typed expression.");
                }
        }

        bool Member(MemberExpr m, string type) => m.Target is IdentExpr p && p.Name == handler.ParamName &&
            msg.Fields.Any(f => f.Name == m.Member && f.TypeName == type);
        bool Id(Expr e) => e is LiteralExpr { Value: string } || e is IdentExpr id && id.Name == actor.KeyBy?.Name ||
            e is MemberExpr m && Member(m, "Id");
        bool Number(Expr e) => e switch
        {
            LiteralExpr { Value: int } => true,
            IdentExpr id => actor.StateFields.Any(f => f.Name == id.Name),
            MemberExpr m => Member(m, "Int"),
            UnaryExpr { Op: "-" } u => Number(u.Operand),
            BinaryExpr { Op: "+" or "-" } b => Number(b.Left) && Number(b.Right),
            _ => false
        };
        bool Condition(Expr e) => e switch
        {
            LiteralExpr { Value: bool } => true,
            UnaryExpr { Op: "!" } u => Condition(u.Operand),
            BinaryExpr { Op: "&&" or "||" or "implies" } b => Condition(b.Left) && Condition(b.Right),
            BinaryExpr { Op: "<" or ">" or "<=" or ">=" or "==" or "!=" } b => Number(b.Left) && Number(b.Right),
            _ => false
        };
    }
}
