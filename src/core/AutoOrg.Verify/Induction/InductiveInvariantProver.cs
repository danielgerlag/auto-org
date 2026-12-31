using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>Renders `.aorg` expressions back to source syntax (for suggested lemmas and reports).</summary>
public static class AorgExprPrinter
{
    public static string Print(Expr e) => Print(e, 0);

    /// <summary>
    /// A double as an `.aorg` literal that parses back to the same value and type: plain decimal notation (the grammar
    /// has no exponents) that always contains a `.` (otherwise it would re-parse as an Int). Negative values are
    /// printed as unary minus.
    /// </summary>
    public static string FormatDouble(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) throw new ArgumentOutOfRangeException(nameof(d), "non-finite literal");
        var neg = d < 0 || (d == 0 && double.IsNegative(d));
        var s = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        int e = s.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            var mantissa = s[..e].Replace(".", "");
            int exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
            int point = (s.IndexOf('.') is var p and >= 0 && p < e ? p : e) + exp;
            s = point <= 0
                ? "0." + new string('0', -point) + mantissa
                : point >= mantissa.Length
                    ? mantissa + new string('0', point - mantissa.Length)
                    : mantissa[..point] + "." + mantissa[point..];
        }
        if (!s.Contains('.')) s += ".0";
        return neg ? "-" + s : s;
    }

    private static int Prec(string op) => op switch
    {
        "implies" => 1,
        "||" => 2,
        "&&" => 3,
        "==" or "!=" => 4,
        "<" or "<=" or ">" or ">=" or "in" or "subset_of" => 5,
        "+" or "-" => 6,
        _ => 7
    };

    private static string Print(Expr e, int parentPrec)
    {
        switch (e)
        {
            case LiteralExpr { Value: string s }: return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            case LiteralExpr { Value: bool b }: return b ? "true" : "false";
            case LiteralExpr { Value: null }: return "null";
            case LiteralExpr { Value: double d }: return FormatDouble(d);
            case LiteralExpr l: return Convert.ToString(l.Value, CultureInfo.InvariantCulture) ?? "";
            case TunableExpr t:
                return $"tunable({FormatDouble(t.DefaultVal)}, {FormatDouble(t.MinVal)}..{FormatDouble(t.MaxVal)})";
            case IdentExpr i: return i.Name;
            case MemberExpr m: return Print(m.Target, 8) + "." + m.Member;
            case SetLiteralExpr s: return "{" + string.Join(", ", s.Elements.Select(x => Print(x, 0))) + "}";
            case UnaryExpr u: return u.Op + Print(u.Operand, 8);
            case CallExpr c: return c.FuncName + "(" + string.Join(", ", c.Args.Select(x => Print(x, 0))) + ")";
            case BinaryExpr b:
            {
                int p = Prec(b.Op);
                // `implies` is right-associative; everything else left-associative.
                var left = Print(b.Left, b.Op == "implies" ? p + 1 : p);
                var right = Print(b.Right, b.Op == "implies" ? p : p + 1);
                var text = $"{left} {b.Op} {right}";
                return p < parentPrec ? "(" + text + ")" : text;
            }
            default: return e.ToString() ?? "";
        }
    }
}

public enum InductionStatus
{
    /// <summary>Inductive as stated: holds for all keys, all payload values, all interleavings.</summary>
    Proved,
    /// <summary>True in every reachable state; proof needed solver-checked auxiliary lemmas (listed as suggestions).</summary>
    ProvedWithLemmas,
    /// <summary>Real bug: a concrete whole-org execution from world inputs violates the property.</summary>
    Violated,
    /// <summary>Counterexample to induction; no strengthening found and no reachable violation within the BMC depth.</summary>
    NotInductive,
    /// <summary>An assume-guarantee assumption that no proven peer guarantee entails.</summary>
    Undischarged,
    Unsupported,
    Unknown,
    Unavailable,
    /// <summary>
    /// The actor's own turns reach a violation from its initial state, but the trace's inputs were not reproduced
    /// end-to-end (some sender actor was not shown to emit them). Not a proof and not a confirmed bug.
    /// </summary>
    LocallyReachable
}

public sealed record ModelBinding(string Name, string Value);

/// <summary>Counterexample to induction: an (invariant-satisfying) pre-state, the message, and the violating post-state.</summary>
public sealed record CtiReport(
    string Handler,
    IReadOnlyList<ModelBinding> PreState,
    IReadOnlyList<ModelBinding> Message,
    IReadOnlyList<ModelBinding> Effects,
    IReadOnlyList<ModelBinding> PostState)
{
    /// <summary>The actor whose turn the counterexample executes, when it is a single actor instance.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Actor { get; init; }

    /// <summary>That instance's actor key, as rendered in the bindings.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }
}

public sealed record CounterexampleStep(
    string Handler,
    IReadOnlyList<ModelBinding> Message,
    IReadOnlyList<ModelBinding> Effects,
    IReadOnlyList<ModelBinding> StateAfter);

public sealed record InductionObligation(
    string Kind,          // "invariant" | "effect" | "guarantee" | "assumption" | "ranked_response" | "conservation"
    string Subject,       // Actor.Invariant | Verify.Property | Domain.Guarantee | Domain.Assumption
    InductionStatus Status,
    string Detail,
    CtiReport? Cti = null,
    IReadOnlyList<string>? SuggestedLemmas = null,
    IReadOnlyList<CounterexampleStep>? Trace = null,
    IReadOnlyList<ModelBinding>? InitialState = null,
    IReadOnlyList<string>? Covers = null) // `Verify.Property` declarations covered by this obligation
{
    public bool Holds => Status is InductionStatus.Proved or InductionStatus.ProvedWithLemmas;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResponseRanking? Ranking { get; init; }
    public bool? FuzzValidated { get; init; }
    /// <summary>Per-spec translation validation of the handlers this proof depends on (null when not run).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TranslationValidationEvidence? Validation { get; init; }
}

public sealed record InductionReport(
    string OrgName,
    bool SolverAvailable,
    string Solver,
    IReadOnlyList<InductionObligation> Obligations,
    IReadOnlyList<string> BoundedOnly,
    IReadOnlyList<string> Notes,
    long ElapsedMs,
    int SolverQueries)
{
    public bool Passed => SolverAvailable && Obligations.All(o => o.Holds);
    public IReadOnlyList<string> OutsideFragmentReasons { get; init; } = [];
    /// <summary>Solver-checked payload contracts of actor-to-actor messages that receivers' proofs may assume.</summary>
    public IReadOnlyList<InferredContract> InferredContracts { get; init; } = [];
}

/// <summary>Context handed to an optional (e.g. LLM-backed) lemma proposer. Proposals are never trusted: each is parsed, encoded and solver-checked.</summary>
public sealed record StrengtheningRequest(
    string Actor,
    string QuantVar,
    IReadOnlyList<StateFieldDecl> Fields,
    IReadOnlyList<string> Invariants,
    CtiReport? Cti);

public sealed class InductionOptions
{
    /// <summary>Depth of the symbolic (unbounded-data) BMC used to classify CTIs as real bugs.</summary>
    public int BmcDepth { get; init; } = 3;
    public bool Strengthen { get; init; } = true;
    public int MaxCandidates { get; init; } = 1500;
    /// <summary>Per-actor SMT query budget for optional Boolean clause discovery, excluding final proof checks.</summary>
    public int MaxBlockingQueries { get; init; }
    public int TimeoutMs { get; init; } = 30_000;
    /// <summary>Infer and solver-check payload contracts of actor-to-actor messages, and assume them at receivers that accept the message only from actors.</summary>
    public bool InferSenderContracts { get; init; } = true;
    public SmtSolverInfo? Solver { get; init; }
    internal SmtProofArtifacts? Artifacts { get; init; }
    /// <summary>Solver-independent SMT-LIB (no Z3 array-map extension), as used for portable proof evidence.</summary>
    internal bool PortableEncoding { get; init; }
    /// <summary>Optional external proposer (one `.aorg` boolean expression per returned string).</summary>
    public Func<StrengtheningRequest, IEnumerable<string>>? CandidateProposer { get; init; }
    /// <summary>
    /// Random kernel turns per handler for translation validation of proved obligations (plus up to as many
    /// solver-generated ones); 0 disables it.
    /// </summary>
    public int ValidationSamples { get; init; } = DefaultValidationSamples;
    public const int DefaultValidationSamples = 24;
    /// <summary>Sampling seed for translation validation; defaults to a hash of the org name (reproducible).</summary>
    public long? ValidationSeed { get; init; }
    /// <summary>Tests only: run kernel turns of this spec (same actors and handler order) to simulate an encoder bug.</summary>
    internal OrgSpec? ValidationKernelSpec { get; init; }
}

/// <summary>
/// Unbounded inductive verification of `.aorg` per-actor invariants, irreversible effects and message contracts.
/// <para>
/// Each keyed actor instance processes one turn at a time, so a state predicate <c>Inv</c> over one instance holds in
/// every reachable state if (1) it holds in the initial state and (2) <c>Inv(s) ∧ handler(s, msg) ⇒ Inv(s')</c> for
/// every handler, every key and every message payload. (2) is discharged by an SMT solver over symbolic payloads
/// (agents are demonic: every field may hold any value), symbolic judge outputs, unconstrained tool/extern results
/// (respecting `ensures`), and tunables anywhere within their declared ranges. Reentrant handlers are split at their
/// suspension points and resumed on an arbitrary invariant-satisfying state with their pending writes rebased.
/// </para>
/// </summary>
public static partial class InductiveInvariantProver
{
    private sealed record Pred(string Name, string QuantVar, Expr Expr, bool Original);

    private sealed record Assumption(string Domain, DomainContract Contract);

    internal static IEnumerable<Expr> CandidateExpressions(ActorDecl actor, string variable, IEnumerable<Expr> predicates)
        => ProverContext.BuiltInCandidates(actor, variable, predicates);

    // A separate context uses no assumed domain contracts or candidate state invariants.
    internal static (bool Excluded, int Queries) ExcludesGuard(OrgSpec spec, SmtSolverInfo solver,
        EffectAssertion effect, Expr guard, IReadOnlySet<LetCallStmt> unmatched)
    {
        using var ctx = new ProverContext(spec, new InductionOptions(), solver);
        ctx.CollectIllTypedMessages();
        var result = ctx.ProveEffect(effect.Name, effect with { Predicate = new UnaryExpr("!", guard) }, unmatched);
        return (result.Holds, ctx.Queries);
    }

    public static InductionReport Prove(OrgSpec spec, InductionOptions? options = null)
        => Prove(spec, options, null);

    /// <summary>
    /// Encodes, without solving, the portable inductive-step problem for <paramref name="actor"/> and exactly the given
    /// predicates (each <c>forall QuantVar in actor: Expr</c>). Used to mint and to check proof-carrying evidence.
    /// </summary>
    internal static (string Premises, string Violation) EncodeInductiveStep(OrgSpec spec, ActorDecl actor,
        IReadOnlyList<(string QuantVar, Expr Expr)> set, SmtSolverInfo solver)
    {
        var (_, assumptions, _) = CollectContracts(spec);
        using var ctx = new ProverContext(spec, new InductionOptions { PortableEncoding = true, Strengthen = false }, solver)
        {
            Assumptions = assumptions
        };
        ctx.CollectIllTypedMessages();
        return ctx.InductiveStep(actor, set.Select((p, i) => new Pred($"e{i}", p.QuantVar, p.Expr, true)).ToList());
    }

    internal static InductionReport Prove(OrgSpec spec, InductionOptions? options, VerifyDecl? candidates)
    {
        options ??= new InductionOptions();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var obligations = new List<InductionObligation>();
        var boundedOnly = new List<string>();
        var notes = new List<string>();

        // Only ordinary state induction sees conjectures. Ranking proofs must use the original
        // declared invariants, not a candidate set that Houdini has yet to check.
        var obligationsSpec = candidates is null ? spec : spec with { Verifications = [.. spec.Verifications, candidates] };
        foreach (var error in ProofReferenceBinder.Analyze(obligationsSpec))
            obligations.Add(new("binding", error.Subject, InductionStatus.Unsupported, error.ToString()));
        if (obligations.Count > 0)
            return new(spec.Name, false, "not run", obligations, boundedOnly, notes, sw.ElapsedMilliseconds, 0);

        var reason = "";
        var solver = options.Solver ?? SmtSolverLocator.Locate(out reason);
        if (solver is null)
        {
            obligations.Add(new InductionObligation("solver", "SMT", InductionStatus.Unavailable,
                $"Unbounded proofs need an SMT solver. {reason}"));
            return new InductionReport(spec.Name, false, "unavailable", obligations, boundedOnly, notes, sw.ElapsedMilliseconds, 0);
        }

        var ctx = new ProverContext(spec, options, solver);
        try
        {
            // 1. Collect per-actor invariants; global (correlation-scoped) invariants stay bounded-only.
            var invariantsByActor = new Dictionary<string, List<Pred>>(StringComparer.Ordinal);
            var covers = new Dictionary<string, List<string>>(StringComparer.Ordinal); // "Actor.PredName" -> ["Verify.Invariant"]
            foreach (var v in obligationsSpec.Verifications)
            {
                foreach (var inv in v.Invariants)
                {
                    if (inv.TargetCollection == "__global__")
                    {
                        boundedOnly.Add($"{v.Name}.{inv.Name}: correlation-scoped global invariant (cost/tokens/agent steps) — bounded model checking only");
                        continue;
                    }
                    var list = invariantsByActor.TryGetValue(inv.TargetCollection, out var l) ? l : invariantsByActor[inv.TargetCollection] = [];
                    // The runtime checks every invariant, so same-named invariants with different predicates are all kept.
                    var same = list.Where(p => p.Name == inv.Name || p.Name.StartsWith(inv.Name + "@", StringComparison.Ordinal)).ToList();
                    var dup = same.FirstOrDefault(p => p.QuantVar == inv.QuantifierVar && AorgExprPrinter.Print(p.Expr) == AorgExprPrinter.Print(inv.Predicate));
                    if (dup is not null)
                    {
                        covers[$"{inv.TargetCollection}.{dup.Name}"].Add($"{v.Name}.{inv.Name}");
                        continue;
                    }
                    var name = same.Count == 0 ? inv.Name : $"{inv.Name}@{v.Name}" + (same.Any(p => p.Name == $"{inv.Name}@{v.Name}") ? $"#{same.Count}" : "");
                    list.Add(new Pred(name, inv.QuantifierVar, inv.Predicate, true));
                    covers[$"{inv.TargetCollection}.{name}"] = [$"{v.Name}.{inv.Name}"];
                }
                foreach (var t in v.Temporals)
                    boundedOnly.Add($"{v.Name}.{t.Name}: liveness (`eventually`) property — bounded model checking only");
                foreach (var r in v.Responses ?? [])
                    if (r.Ranking is { } ranking)
                        obligations.Add(ctx.ProveResponse(v, r, ranking));
                    else
                        boundedOnly.Add($"{v.Name}.{r.Name}: recurring response — bounded model checking only");
                foreach (var p in v.Precedences ?? [])
                    boundedOnly.Add($"{v.Name}.{p.Name}: message precedence — bounded model checking only");
            }

            // 2. Assume/guarantee contracts.
            var (guarantees, assumptions, contractNotes) = CollectContracts(spec);
            notes.AddRange(contractNotes);
            ctx.Assumptions = assumptions;
            ctx.CollectIllTypedMessages();
            ctx.InferSenderContracts(invariantsByActor);

            // 3. Per-actor induction.
            foreach (var actor in spec.Actors)
            {
                var invs = invariantsByActor.GetValueOrDefault(actor.Name) ?? [];
                bool emitsGuaranteed = guarantees.Any(g => DomainOf(spec, actor.Name) == g.Domain && EmitsMessage(actor, g.Contract.MsgType));
                if (invs.Count == 0 && !emitsGuaranteed) continue;
                obligations.AddRange(ctx.AnalyzeActor(actor, invs));
            }

            // Effect-only actors also need a transition check, even with no state hypotheses.
            foreach (var v in spec.Verifications)
                foreach (var effect in v.EffectList)
                {
                    var obligation = ctx.ProveEffect($"{v.Name}.{effect.Name}", effect);
                    obligations.Add(obligation);
                    if (obligation.Status == InductionStatus.Unsupported)
                        boundedOnly.Add($"{obligation.Subject}: effect unsupported by induction; check with BFS");
                }

            // 4. Guarantees: discharged in the producing domain.
            var guaranteeStatus = new Dictionary<(string, string), InductionObligation>();
            foreach (var g in guarantees)
            {
                var ob = ctx.ProveGuarantee(g.Domain, g.Contract);
                guaranteeStatus[(g.Domain, g.Contract.Name)] = ob;
                obligations.Add(ob);
            }

            // 5. Assumptions: entailed by every peer exporter's proven guarantees.
            foreach (var a in assumptions)
                obligations.Add(ctx.DischargeAssumption(a, guarantees, guaranteeStatus));

            // 6. Proofs that used an assumption are only as good as its discharge: propagate failures to a fixpoint
            //    (cyclic A/G is sound when every link holds, by induction over message causality).
            PropagateAssumptionFailures(spec, obligations, ctx.AppliedAssumptions);

            foreach (var block in spec.Verifications)
                foreach (var claim in block.ConservationClaims)
                    obligations.Add(ctx.ProveConservation(block, claim));

            // 7. Same-key relations, after the per-actor proofs they may use as hypotheses.
            foreach (var block in spec.Verifications)
                foreach (var relation in block.KeyRelationClaims)
                    obligations.Add(ctx.ProveKeyRelation(block, relation));

            for (int i = 0; i < obligations.Count; i++)
                if (obligations[i].Kind == "invariant" && covers.TryGetValue(obligations[i].Subject, out var c))
                    obligations[i] = obligations[i] with { Covers = c };
            for (int i = 0; i < obligations.Count; i++)
                if (obligations[i] is { Kind: "invariant", Holds: true } o &&
                    ctx.AppliedContracts.TryGetValue(o.Subject.Split('.', 2)[0], out var used))
                    obligations[i] = o with { Detail = $"{o.Detail} Assumes inferred sender contract(s): {string.Join(", ", used)}." };
            foreach (var contract in ctx.InferredContracts)
                notes.Add($"Inferred sender contract{(contract.Stratum == 2 ? " (using the sender's invariants)" : "")}: " +
                          (contract.Predicate == "false"
                              ? $"{contract.Sender} never emits {contract.MsgType} (no emit is reachable under the other contracts) "
                              : $"{contract.Sender} emits {contract.MsgType} only with `{contract.Predicate}` ") +
                          $"({contract.Sites} emit site(s); assumed by {string.Join(", ", contract.Receivers)}).");

            if (options.ValidationSamples > 0)
                ctx.AttachTranslationValidation(obligations);

            notes.AddRange(ctx.Notes.Distinct(StringComparer.Ordinal));
        }
        finally
        {
            ctx.Dispose();
        }

        sw.Stop();
        // Fragment membership is per obligation (its cone of influence); the report lists the union for display.
        var fragmentObligations = obligations.Where(o => o.Kind is "invariant" or "guarantee" or "assumption"
            || (o.Kind == "effect" && InductionFuzzFragment.OutsideReasons(spec, o) is not null)).ToList();
        var outside = fragmentObligations.Count == 0
            ? InductionFuzzFragment.OutsideReasons(spec)
            : fragmentObligations.SelectMany(o => InductionFuzzFragment.OutsideReasons(spec, o) ?? [$"{o.Subject}: unknown declaration"])
                .Distinct(StringComparer.Ordinal).ToList();
        return new InductionReport(spec.Name, true, solver.Description,
            obligations.Select(o => o.Holds ? o with
            {
                // A kernel turn outside the encoding means the proof may not hold for this spec, whatever the fragment says.
                FuzzValidated = InductionFuzzFragment.Covers(spec, o) && o.Validation is not { Mismatches: > 0 }
            } : o).ToList(),
            boundedOnly, notes, sw.ElapsedMilliseconds, ctx.Queries) { OutsideFragmentReasons = outside, InferredContracts = ctx.InferredContracts };
    }

    internal static string? DomainOf(OrgSpec spec, string actorOrAgent)
        => spec.Domains.FirstOrDefault(d => Members(d).Contains(actorOrAgent))?.Name;

    /// <summary>Every principal name a domain lists, under `actors:` or `agents:`.</summary>
    private static HashSet<string> Members(DomainDecl d) => d.Actors.Concat(d.Agents).ToHashSet(StringComparer.Ordinal);

    private static void PropagateAssumptionFailures(OrgSpec spec, List<InductionObligation> obligations, Dictionary<string, HashSet<string>> applied)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            var failedAssumptions = obligations.Where(o => o.Kind == "assumption" && !o.Holds).Select(o => o.Subject).ToHashSet(StringComparer.Ordinal);
            var failedGuarantees = obligations.Where(o => o.Kind == "guarantee" && !o.Holds).Select(o => o.Subject).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < obligations.Count; i++)
            {
                var o = obligations[i];
                if (!o.Holds) continue;
                IEnumerable<string> actors = o.Kind switch
                {
                    "invariant" => [o.Subject.Split('.')[0]],
                    "effect" => spec.Verifications.SelectMany(v => v.EffectList
                        .Where(e => $"{v.Name}.{e.Name}" == o.Subject).Select(e => e.ActorName)),
                    "guarantee" => spec.Domains.FirstOrDefault(d => d.Name == o.Subject.Split('.')[0]) is { } gd ? Members(gd) : [],
                    _ => []
                };
                var broken = actors.SelectMany(a => applied.GetValueOrDefault(a) ?? []).Where(failedAssumptions.Contains).Distinct().ToList();
                if (o.Kind == "assumption" && o.Detail.StartsWith("Discharged", StringComparison.Ordinal))
                {
                    // An assumption discharged by a guarantee that has since been invalidated.
                    var via = failedGuarantees.Where(g => o.Detail.Contains(g, StringComparison.Ordinal)).ToList();
                    broken.AddRange(via);
                }
                if (broken.Count == 0) continue;
                obligations[i] = o with
                {
                    Status = InductionStatus.Undischarged,
                    Detail = $"Proof relies on {string.Join(", ", broken)}, which does not hold. (Conditional result: {o.Detail})"
                };
                changed = true;
            }
        }
    }

    private static bool EmitsMessage(ActorDecl actor, string msgType)
    {
        static bool Any(IEnumerable<ActorStmt> stmts, string m) => stmts.Any(s => s switch
        {
            EmitStmt e => e.MsgType == m,
            IfStmt i => Any(i.ThenBranch, m) || Any(i.ElseBranch, m),
            _ => false
        });
        return actor.Handlers.Any(h => Any(h.Body, msgType));
    }

    private static (List<Assumption> Guarantees, List<Assumption> Assumptions, List<string> Notes) CollectContracts(OrgSpec spec)
    {
        var guarantees = new List<Assumption>();
        var assumptions = new List<Assumption>();
        var notes = new List<string>();
        foreach (var d in spec.Domains)
        {
            foreach (var c in d.ContractList)
            {
                if (c.Kind == DomainContract.GuaranteeKind) guarantees.Add(new Assumption(d.Name, c));
                else assumptions.Add(new Assumption(d.Name, c));
            }
        }
        foreach (var d in spec.Domains)
        {
            foreach (var tag in d.Assumes)
            {
                if (assumptions.Any(a => a.Domain == d.Name && a.Contract.Name == tag)) continue;
                var peer = guarantees.FirstOrDefault(g => g.Domain != d.Name && g.Contract.Name == tag);
                if (peer is not null)
                    assumptions.Add(new Assumption(d.Name, peer.Contract with { Kind = DomainContract.AssumeKind }));
                else
                    notes.Add($"{d.Name} assumes '{tag}': tag-only contract (no predicate) — not semantically checked; " +
                              $"declare `guarantee {tag}: forall m in <Msg>: <predicate>` in the producing domain to prove it.");
            }
            foreach (var tag in d.Guarantees)
            {
                if (guarantees.Any(g => g.Domain == d.Name && g.Contract.Name == tag)) continue;
                notes.Add($"{d.Name} guarantees '{tag}': tag-only contract (no predicate) — not proven.");
            }
        }
        return (guarantees, assumptions, notes);
    }

    // ==================================================================================================

    private sealed partial class ProverContext(OrgSpec spec, InductionOptions options, SmtSolverInfo solver) : IDisposable
    {
        // Portable artifacts must not depend on Z3's (_ map and) extension.
        private bool UseArrayMaps => options.Artifacts is null && !options.PortableEncoding && solver.Kind != "cvc5";

        private SmtSession? _session;
        private int _closedQueries;
        private readonly Dictionary<string, List<Pred>> _inductiveSets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Pred>> _strengthenedSets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MsgDecl> _messages = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        private readonly HashSet<string> _roles = spec.Roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);

        public List<Assumption> Assumptions { get; set; } = [];

        /// <summary>Messages some actor emits with arguments that do not match the declared fields.</summary>
        private readonly Dictionary<string, string> _illTyped = new(StringComparer.Ordinal);
        private readonly HashSet<(string Message, string Field)> _boxedEmits = [];

        /// <summary>
        /// Every consumer proof assumes incoming payloads match their declared field types. That holds for agent emits
        /// (coerced to the schema) and is a documented trust assumption for external ingress; for actor emits it is
        /// checked here, and handlers of messages that some actor emits ill-typed are treated as untrusted.
        /// </summary>
        public void CollectIllTypedMessages()
        {
            foreach (var actor in spec.Actors)
            {
                var script = new SmtScript();
                var enc = new SymbolicEncoder(spec, script, UseArrayMaps);
                foreach (var h in actor.Handlers)
                {
                    try
                    {
                        var pre = enc.FreshState(actor, "p");
                        var payload = enc.FreshPayload(HandlerMessageDecl(actor, h), "m");
                        var run = enc.RunHandler(actor, h, pre, enc.Fresh(SSort.Str, "k"), payload, "true", "x", _ => enc.FreshState(actor, "y"));
                        foreach (var e in run.Emits)
                        {
                            if (e.IllTyped is not null) _illTyped.TryAdd(e.MsgType, $"{actor.Name}: {e.IllTyped}");
                            foreach (var (field, value) in e.Payload)
                                if (value.Sort == SSort.Real && value.MayBeInt) _boxedEmits.Add((e.MsgType, field));
                        }
                    }
                    catch (EncodingUnsupportedException ex)
                    {
                        foreach (var m in EmittedTypes(h.Body))
                            _illTyped.TryAdd(m, $"{actor.Name} ({Describe(h)}) could not be type-checked: {ex.Message}");
                    }
                }
            }
            foreach (var (m, why) in _illTyped)
                Notes.Add($"{m}: payloads may not match the declared fields ({why}); handlers of {m} are not trusted.");
        }

        private static IEnumerable<string> EmittedTypes(IEnumerable<ActorStmt> stmts) => stmts.SelectMany(s => s switch
        {
            EmitStmt e => [e.MsgType],
            IfStmt i => EmittedTypes(i.ThenBranch).Concat(EmittedTypes(i.ElseBranch)),
            _ => []
        });

        private MsgDecl? HandlerMessageDecl(ActorDecl actor, ActorHandler h)
        {
            if (_messages.TryGetValue(h.MsgType, out var md)) return md;
            var rt = spec.RoleTaskDecls.FirstOrDefault(t => t.Name == h.MsgType);
            if (rt is not null)
            {
                var fields = new List<FieldDecl>
                {
                    new("role", "Str"),
                    new("principal", "Str"),
                    new("hash", "Hash")
                };
                if (RoleTaskKey(actor) is { } responseKey) fields.Add(responseKey);
                foreach (var rf in rt.ResponseFields) fields.Add(new(rf.Name, rf.TypeName));
                return new MsgDecl(rt.Name, fields);
            }
            if (h.HandlerKind == "role_task_timeout")
            {
                var fields = new List<FieldDecl>
                {
                    new("role", "Str"),
                    new("task", "Str"),
                    new("hash", "Hash")
                };
                if (RoleTaskKey(actor) is { } timeoutKey) fields.Add(timeoutKey);
                return new MsgDecl(h.MsgType, fields);
            }
            return null;
        }

        private static FieldDecl? RoleTaskKey(ActorDecl actor) => actor.KeyBy switch
        {
            null => null,
            { TypeName: "Id" or "Str" } key => key,
            // Non-text keys can also be opaque routing strings (including the singleton key).
            // Do not model their payload field as a total scalar until the mixed representation is supported.
            var key => key with { TypeName = SymbolicEncoder.RoleTaskRoutingKeyType }
        };

        /// <summary>
        /// Declared `task` responses from role principals are materialized by the runtime (RoleTaskCodec)
        /// with the key field, `role`, `principal`, `hash`, and all typed response fields.
        /// </summary>
        private bool IsRoleTaskResponse(ActorHandler h, bool requireAllRoles)
        {
            if (!spec.RoleTaskDecls.Any(rt => rt.Name == h.MsgType) || h.AllowedSources.Count == 0) return false;
            bool IsPureRole(string s) => _roles.Contains(s) && spec.Actors.All(a => a.Name != s) && spec.Agents.All(a => a.Name != s);
            return requireAllRoles ? h.AllowedSources.All(IsPureRole) : h.AllowedSources.Any(IsPureRole);
        }

        private SVal ShapePayload(ActorDecl actor, ActorHandler h, SVal payload) => payload;
        public List<string> Notes { get; } = [];
        /// <summary>Actor name → assumption subjects (Domain.Name) its proofs used to constrain incoming payloads.</summary>
        public Dictionary<string, HashSet<string>> AppliedAssumptions { get; } = new(StringComparer.Ordinal);
        public int Queries => _closedQueries + (_session?.QueryCount ?? 0);

        private SmtSession Session
        {
            get
            {
                if (_session is null)
                    _session = SmtSession.Start(solver, options.TimeoutMs);
                return _session;
            }
        }

        private void RestartSession()
        {
            if (_session is not null)
            {
                _closedQueries += _session.QueryCount;
                _session.Dispose();
            }
            _session = null;
        }

        public void Dispose() => RestartSession();

        public InductionObligation ProveConservation(VerifyDecl block, ConservationDecl claim)
        {
            var subject = $"{block.Name}.{claim.Name}";
            try
            {
                return new ConservationProver(spec, claim, Session, options.Artifacts).Prove(subject) with { Covers = [subject] };
            }
            catch (EncodingUnsupportedException ex)
            {
                return new("conservation", subject, InductionStatus.Unsupported, ex.Message);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                return new("conservation", subject, InductionStatus.Unknown, "Solver error: " + ex.Message);
            }
        }

        public InductionObligation ProveKeyRelation(VerifyDecl block, KeyRelationDecl relation)
        {
            var subject = $"{block.Name}.{relation.Name}";
            // Only invariants proven without assume/guarantee contracts: those can be invalidated after this proof.
            IReadOnlyList<(string, Expr)> Proven(string actor) =>
                AppliedAssumptions.ContainsKey(actor) ? []
                : (_strengthenedSets.GetValueOrDefault(actor) ?? _inductiveSets.GetValueOrDefault(actor) ?? [])
                    .Select(p => (p.QuantVar, p.Expr)).ToList();
            try
            {
                return new CorrelationKeyProver(spec, relation, Session, UseArrayMaps, HandlerMessageDecl,
                    m => _illTyped.ContainsKey(m), Proven).Prove(subject);
            }
            catch (EncodingUnsupportedException ex)
            {
                return new("key_invariant", subject, InductionStatus.Unsupported, ex.Message, Covers: [subject]);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                return new("key_invariant", subject, InductionStatus.Unknown, "Solver error: " + ex.Message, Covers: [subject]);
            }
        }

        public InductionObligation ProveResponse(VerifyDecl verify, ResponseAssertion rule, ResponseRanking ranking)
        {
            var subject = $"{verify.Name}.{rule.Name}";
            InductionObligation Result(InductionStatus status, string detail) =>
                new("ranked_response", subject, status, detail, Covers: [subject]) { Ranking = ranking };
            try
            {
                var (status, detail) = RankedResponseProver.Check(spec, verify, rule, ranking, Session, options.Artifacts);
                return Result(status, detail);
            }
            catch (EncodingUnsupportedException ex)
            {
                return Result(InductionStatus.Unsupported, ex.Message);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                return Result(InductionStatus.Unknown, ex.Message);
            }
        }

        // ------------------------------------------------------------ translation validation

        private readonly Dictionary<string, TranslationValidationEvidence> _validation = new(StringComparer.Ordinal);

        /// <summary>
        /// Attaches per-spec translation validation evidence to proved obligations whose soundness rests on the encoding
        /// of specific handlers, and reports any kernel turn the encoding cannot produce as a likely encoder bug.
        /// </summary>
        public void AttachTranslationValidation(List<InductionObligation> obligations)
        {
            var actors = spec.Actors.GroupBy(a => a.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            for (int i = 0; i < obligations.Count; i++)
            {
                var o = obligations[i];
                if (!o.Holds) continue;
                var names = WithAssumedProducers(ValidatedActors(o)).Where(actors.ContainsKey).ToList();
                if (names.Count == 0) continue;
                obligations[i] = o with
                {
                    Validation = TranslationValidationEvidence.Combine(names.Select(n => ValidateTranslation(actors[n])).ToList())
                };
            }
            foreach (var (actor, evidence) in _validation.Where(v => v.Value.Mismatches > 0))
                Notes.Add($"{actor}: translation validation found {evidence.Mismatches} kernel turn(s) the SMT encoding cannot produce " +
                          $"(likely encoder bug; proofs over these handlers are not fuzz-validated). First: {evidence.FirstMismatch}");
        }

        /// <summary>
        /// A proof that used an assume/guarantee or inferred sender contract on its inputs is only as faithful as the encoding
        /// of the actors that emit that message: add them, transitively, so a producer mismatch also unvalidates the consumer's proof.
        /// </summary>
        private List<string> WithAssumedProducers(IEnumerable<string> actors)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(actors);
            while (queue.Count > 0)
            {
                var actor = queue.Dequeue();
                if (!seen.Add(actor)) continue;
                result.Add(actor);
                foreach (var producer in AssumedMessages(AppliedAssumptions.GetValueOrDefault(actor) ?? []).SelectMany(Emitters))
                    queue.Enqueue(producer);
                // Inferred sender contracts are recorded as `Sender→Message`.
                foreach (var contract in AppliedContracts.GetValueOrDefault(actor) ?? [])
                    queue.Enqueue(contract.Split('→', 2)[0]);
            }
            return result;
        }

        private IEnumerable<string> AssumedMessages(IEnumerable<string> contracts) => contracts.SelectMany(subject =>
            Assumptions.Where(a => $"{a.Domain}.{a.Contract.Name}" == subject).Select(a => a.Contract.MsgType));

        private IEnumerable<string> Emitters(string message) => spec.Actors.Where(a => EmitsMessage(a, message)).Select(a => a.Name);

        private IEnumerable<string> ValidatedActors(InductionObligation o)
        {
            switch (o.Kind)
            {
                case "assumption":
                    return AssumedMessages([o.Subject]).SelectMany(Emitters);
                case "invariant":
                    return [o.Subject.Split('.')[0]];
                case "effect":
                    return spec.Verifications.SelectMany(v => v.EffectList.Where(e => $"{v.Name}.{e.Name}" == o.Subject).Select(e => e.ActorName));
                case "guarantee":
                {
                    var parts = o.Subject.Split('.', 2);
                    var domain = spec.Domains.FirstOrDefault(d => d.Name == parts[0]);
                    var contract = domain?.ContractList.FirstOrDefault(c => parts.Length == 2 && c.Name == parts[1]);
                    if (domain is null || contract is null) return [];
                    return spec.Actors.Where(a => domain.Actors.Contains(a.Name) && EmitsMessage(a, contract.MsgType)).Select(a => a.Name);
                }
                case "key_invariant":
                    return spec.Verifications.SelectMany(v => v.KeyRelationClaims.Where(r => $"{v.Name}.{r.Name}" == o.Subject))
                        .SelectMany(r => r.Binders.Select(b => b.Actor));
                default:
                    return [];
            }
        }

        private TranslationValidationEvidence ValidateTranslation(ActorDecl actor)
        {
            if (_validation.TryGetValue(actor.Name, out var cached)) return cached;
            var seed = options.ValidationSeed ?? TranslationValidator.DefaultSeed(spec);
            TranslationValidationEvidence evidence;
            try
            {
                evidence = new TranslationValidator(spec, Session, UseArrayMaps, options.ValidationSamples, seed,
                    HandlerMessageDecl, PayloadConstraints, m => _illTyped.ContainsKey(m)) { KernelSpec = options.ValidationKernelSpec }.Validate(actor);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                evidence = new TranslationValidationEvidence(0, 0, 0, 0, 0, 0, 0, 0, 0, seed, [])
                {
                    Unvalidated = [$"{actor.Name} (solver error: {ex.Message})"]
                };
            }
            return _validation[actor.Name] = evidence;
        }

        // ------------------------------------------------------------ encoding of one actor

        private sealed class HandlerEnc
        {
            public required int Index { get; init; }
            public required ActorHandler Handler { get; init; }
            public required string Guard { get; init; }
            public required SVal Payload { get; init; }
            public required HandlerRun Run { get; init; }
            public Dictionary<string, string> Goals { get; } = new(StringComparer.Ordinal);
        }

        private sealed class ActorEnc
        {
            public required string ActorName { get; init; }
            public required Dictionary<string, SVal> Pre { get; init; }
            public required SVal Key { get; init; }
            public required List<HandlerEnc> Handlers { get; init; }
            public required Dictionary<string, string> Indicators { get; init; }
            public required List<Pred> Preds { get; init; }
            public required SymbolicEncoder Encoder { get; init; }
            public required SmtScript Script { get; init; }
            public required bool OneShot { get; init; }
            public bool BaseSanityChecked { get; set; }
        }

        private static string Describe(ActorHandler h) => h.HandlerKind == "message"
            ? $"on {h.ParamName}: {h.MsgType} from {string.Join(", ", h.AllowedSources)}"
            : $"on {h.HandlerKind} {h.MsgType}";

        /// <summary>
        /// Encodes one shared symbolic pre-state, every handler (each under its own guard literal), the given
        /// predicates as indicator-guarded hypotheses on the pre-state and on every reentrant resume state, and a goal
        /// literal per (handler, predicate) meaning "this committed turn falsifies the predicate".
        /// </summary>
        private ActorEnc EncodeActor(ActorDecl actor, IReadOnlyList<Pred> preds, List<Pred> unsupported, bool allowOneShot = true, bool solve = true)
        {
            var script = new SmtScript();
            var enc = new SymbolicEncoder(spec, script, UseArrayMaps);
            enc.InitialState(actor); // the encoded state space must contain the actual initial state
            var pre = enc.FreshState(actor, "pre");
            var key = enc.Fresh(SSort.Str, "key");

            var indicators = new Dictionary<string, string>(StringComparer.Ordinal);
            var ok = new List<Pred>();
            foreach (var p in preds)
            {
                try
                {
                    var term = enc.EncodeStatePredicate(p.Expr, p.QuantVar, pre);
                    var h = script.Fresh("h_" + p.Name, "Bool");
                    script.Assert($"(=> {h} {term})");
                    indicators[p.Name] = h;
                    ok.Add(p);
                }
                catch (EncodingUnsupportedException ex)
                {
                    if (p.Original) unsupported.Add(p with { Name = p.Name + "\u0000" + ex.Message });
                }
            }

            var handlers = new List<HandlerEnc>();
            for (int i = 0; i < actor.Handlers.Count; i++)
            {
                var h = actor.Handlers[i];
                var guard = script.Fresh($"guard_h{i}", "Bool");
                var payload = ShapePayload(actor, h, enc.FreshPayload(HandlerMessageDecl(actor, h), $"h{i}.{h.ParamName}"));
                foreach (var c in PayloadConstraints(actor, h, payload, key, enc))
                    script.Assert($"(=> {guard} {c})");
                int hi = i;
                Dictionary<string, SVal> YieldState(int k)
                {
                    var ys = enc.FreshState(actor, $"h{hi}.resume{k}");
                    foreach (var p in ok)
                        script.Assert($"(=> {indicators[p.Name]} {enc.EncodeStatePredicate(p.Expr, p.QuantVar, ys)})");
                    return ys;
                }
                var run = enc.RunHandler(actor, h, pre, key, payload, guard, $"h{i}", YieldState, _illTyped.ContainsKey(h.MsgType));
                var he = new HandlerEnc { Index = i, Handler = h, Guard = guard, Payload = payload, Run = run };
                foreach (var p in ok)
                    he.Goals[p.Name] = PredicateGoal(enc, he, p);
                handlers.Add(he);
            }

            // Z3's incremental solver (triggered by check-sat-assuming, push/pop, or a prior check-sat) disables its
            // fast non-incremental FP bit-blasting tactic, making FloatingPoint queries 15-35x slower. When the script
            // uses FP on Z3 and unsat cores are not required, solve each query as a fresh one-shot (check-sat).
            bool oneShot = allowOneShot && script.UsesFp && solver.Kind != "cvc5";
            var actorEnc = new ActorEnc
            {
                ActorName = actor.Name,
                Pre = pre,
                Key = key,
                Handlers = handlers,
                Indicators = indicators,
                Preds = ok,
                Encoder = enc,
                Script = script,
                OneShot = oneShot
            };

            if (!oneShot && solve)
            {
                Session.Reset();
                Session.Send(script.Flush());
                // Defense in depth: with every guard/indicator free the encoding must be satisfiable; otherwise an
                // unguarded constraint is contradictory and every UNSAT result would be vacuous.
                var sanity = Session.CheckSat();
                if (sanity != SmtSat.Sat)
                    throw new SmtSolverException($"internal consistency check of the {actor.Name} encoding returned {sanity}; refusing to report proofs.");
                actorEnc.BaseSanityChecked = true;
            }
            return actorEnc;
        }

        private static string PredicateGoal(SymbolicEncoder enc, HandlerEnc handler, Pred p)
        {
            var post = enc.EncodeStatePredicate(p.Expr, p.QuantVar, handler.Run.Final.Fields);
            var goal = enc.Script.Fresh($"goal_h{handler.Index}_{p.Name}", "Bool");
            // Untrusted (unmodelled) executions count as potential violations: nothing is claimed about them.
            DefineGoal(enc.Script, goal, handler.Guard, post, handler.Run.Untrusted);
            return goal;
        }

        private static void DefineGoal(SmtScript script, string goal, string guard, string post, string untrusted)
        {
            // Fold Boolean constants here: cvc5 otherwise emits holes for these rewrites in Alethe.
            var violation = Smt.And(guard, Smt.Or(Smt.Not(post), untrusted));
            script.Assert(violation == "false" ? Smt.Not(goal) : $"(= {goal} {violation})");
        }

        /// <summary>
        /// "This emit can break <paramref name="ok"/>": a modelled run reaching the emit with a payload that fails it, or
        /// any untrusted run of the handler, whose path the encoding may not represent (e.g. a null decision result).
        /// </summary>
        private static void DefineEmitGoal(SmtScript script, string goal, HandlerEnc h, EmitSite site, string ok)
        {
            var violation = Smt.And(h.Guard, Smt.Or(h.Run.Untrusted, Smt.And(site.PathCondition, Smt.Not(ok))));
            script.Assert(violation == "false" ? Smt.Not(goal) : $"(= {goal} {violation})");
        }

        private SmtSat CheckSatOneShot(ActorEnc enc, IEnumerable<string> asserts, string? extraDecls = null)
        {
            Session.Reset(produceUnsatCores: false);
            var sb = new StringBuilder(enc.Script.Snapshot());
            if (!string.IsNullOrEmpty(extraDecls)) sb.Append(extraDecls);
            foreach (var a in asserts)
                sb.Append("(assert ").Append(a).AppendLine(")");
            Session.Send(sb.ToString());
            var r = Session.CheckSat();
            if (r == SmtSat.Sat)
            {
                enc.BaseSanityChecked = true;
            }
            else if (r == SmtSat.Unsat && !enc.BaseSanityChecked)
            {
                Session.Reset(produceUnsatCores: false);
                Session.Send(enc.Script.Snapshot());
                var sanity = Session.CheckSat();
                if (sanity != SmtSat.Sat)
                    throw new SmtSolverException($"internal consistency check of the {enc.ActorName} encoding returned {sanity}; refusing to report proofs.");
                enc.BaseSanityChecked = true;
            }
            return r;
        }

        /// <summary>Runtime-guaranteed and assumed facts about an incoming message payload.</summary>
        private IEnumerable<string> PayloadConstraints(ActorDecl actor, ActorHandler h, SVal payload, SVal key, SymbolicEncoder enc)
        {
            var fields = payload.Fields!;
            // Signed role_task responses are materialized by the runtime with role = responding role, key = actor key, and valid enum variants.
            if (IsRoleTaskResponse(h, requireAllRoles: true))
            {
                if (fields.TryGetValue("role", out var role) && role.Sort == SSort.Str)
                    yield return Smt.Or(h.AllowedSources.Select(r => $"(= {role.Term} {enc.Script.Lit(r)})"));
                if (actor.KeyBy is not null && fields.TryGetValue(actor.KeyBy.Name, out var kf) && kf.Sort == SSort.Str)
                    yield return $"(= {kf.Term} {key.Term})";
                if (spec.RoleTaskDecls.FirstOrDefault(rt => rt.Name == h.MsgType) is { } taskDecl)
                {
                    foreach (var rf in taskDecl.ResponseFields)
                    {
                        var en = spec.Enums.FirstOrDefault(e => e.Name == rf.TypeName);
                        if (en is not null && fields.TryGetValue(rf.Name, out var fv) && fv.Sort == SSort.Str)
                            yield return Smt.Or(en.Values.Select(v => $"(= {fv.Term} {enc.Script.Lit(v)})"));
                    }
                }
            }
            if (SenderContractConstraint(actor, h, payload, enc) is { } contract)
                yield return contract;
            foreach (var a in ApplicableAssumptions(actor, h))
            {
                string? c = null;
                try { c = enc.EncodeMessagePredicate(a.Contract.Predicate, a.Contract.QuantifierVar, payload); }
                catch (EncodingUnsupportedException ex) { Notes.Add($"{a.Domain}.{a.Contract.Name}: assumption not applied ({ex.Message})"); }
                if (c is not null) yield return c;
            }
        }

        /// <summary>
        /// Assumptions on an imported message constrain a consumer handler only if every allowed sender lives in a
        /// peer domain that exports the message (so the producers' proven guarantees cover every arrival).
        /// </summary>
        private IEnumerable<Assumption> ApplicableAssumptions(ActorDecl actor, ActorHandler h)
        {
            // Inferred sender contracts must not rest on domain assumptions that may later prove undischarged.
            if (_inferring) yield break;
            var dom = DomainOf(spec, actor.Name);
            if (dom is null) yield break;
            var d = spec.Domains.First(x => x.Name == dom);
            if (!d.ImportsMsgs.Contains(h.MsgType)) yield break;
            var relevant = Assumptions.Where(a => a.Domain == dom && a.Contract.MsgType == h.MsgType).ToList();
            if (relevant.Count == 0) yield break;
            bool covered = h.AllowedSources.Count > 0 && h.AllowedSources.All(src =>
            {
                // Only declared actors/agents are internal principals; any other name is an external sender.
                if (spec.Actors.All(a => a.Name != src) && spec.Agents.All(a => a.Name != src)) return false;
                var sd = DomainOf(spec, src);
                return sd is not null && sd != dom && spec.Domains.First(x => x.Name == sd).ExportsMsgs.Contains(h.MsgType);
            });
            if (!covered)
            {
                Notes.Add($"{dom}: assumptions on {h.MsgType} not applied to {actor.Name} ({Describe(h)}): " +
                          "some allowed sender is not an actor/agent of a peer domain exporting it.");
                yield break;
            }
            foreach (var a in relevant)
            {
                (AppliedAssumptions.TryGetValue(actor.Name, out var set) ? set : AppliedAssumptions[actor.Name] = new(StringComparer.Ordinal))
                    .Add($"{a.Domain}.{a.Contract.Name}");
                yield return a;
            }
        }

        // ------------------------------------------------------------ Houdini

        private sealed record HoudiniOutcome(List<Pred> Survivors, List<Pred> Unsupported, bool Unknown, string? Error);

        private HoudiniOutcome Houdini(ActorDecl actor, List<Pred> preds)
        {
            var unsupported = new List<Pred>();
            ActorEnc enc;
            try
            {
                // Large candidate sets (strengthening) benefit from incremental clause reuse across Houdini rounds;
                // small invariant sets on FP specs benefit from Z3's non-incremental FP bit-blasting tactic.
                enc = EncodeActor(actor, preds, unsupported, allowOneShot: preds.Count <= 16);
            }
            catch (EncodingUnsupportedException ex)
            {
                return new HoudiniOutcome([], unsupported, false, "handler not encodable: " + ex.Message);
            }

            var active = enc.Preds.ToList();
            bool useOneShot = enc.OneShot;
            while (active.Count > 0)
            {
                var goals = enc.Handlers.SelectMany(h => active.Select(p => h.Goals[p.Name])).ToList();
                if (goals.Count == 0) break;
                options.Artifacts?.Add("invariant", active.Select(p => $"{actor.Name}.{p.Name}"), actor.Name,
                    enc.Script, active.Select(p => enc.Indicators[p.Name]), Smt.Or(goals));
                SmtSat r;
                if (useOneShot)
                {
                    r = CheckSatOneShot(enc, active.Select(p => enc.Indicators[p.Name]).Append(Smt.Or(goals)));
                }
                else
                {
                    var any = enc.Script.Fresh("any", "Bool");
                    enc.Script.Assert($"(= {any} {Smt.Or(goals)})");
                    Session.Send(enc.Script.Flush());
                    var assumptions = active.Select(p => enc.Indicators[p.Name]).Append(any).ToList();
                    r = Session.CheckSat(assumptions);
                    if (r == SmtSat.Unknown && enc.Script.UsesFp && solver.Kind != "cvc5")
                    {
                        useOneShot = true;
                        r = CheckSatOneShot(enc, active.Select(p => enc.Indicators[p.Name]).Append(Smt.Or(goals)));
                    }
                }
                if (r == SmtSat.Unsat) break;
                if (r == SmtSat.Unknown) return new HoudiniOutcome(active, unsupported, true, "solver returned unknown (timeout or incomplete theory)");
                var values = Session.GetValues(goals);
                var falsified = new HashSet<string>(StringComparer.Ordinal);
                int idx = 0;
                foreach (var h in enc.Handlers)
                    foreach (var p in active)
                        if (values[idx++].TryGetBool(out var b) && b) falsified.Add(p.Name);
                if (falsified.Count == 0) return new HoudiniOutcome(active, unsupported, true, "solver model did not identify a falsified predicate");
                active = active.Where(p => !falsified.Contains(p.Name)).ToList();
            }
            return new HoudiniOutcome(active, unsupported, false, null);
        }

        /// <summary>Indicator literals (predicates) needed to preserve <paramref name="target"/>, from unsat cores.</summary>
        private HashSet<string> Dependencies(ActorEnc enc, IReadOnlyList<Pred> set, Pred target)
        {
            var deps = new HashSet<string>(StringComparer.Ordinal);
            var byIndicator = set.ToDictionary(p => enc.Indicators[p.Name], p => p.Name, StringComparer.Ordinal);
            foreach (var h in enc.Handlers)
            {
                var assumptions = set.Select(p => enc.Indicators[p.Name]).Append(h.Goals[target.Name]).ToList();
                if (Session.CheckSat(assumptions) != SmtSat.Unsat) continue;
                foreach (var lit in Session.GetUnsatCore())
                    if (byIndicator.TryGetValue(lit, out var name)) deps.Add(name);
            }
            return deps;
        }

        /// <summary>
        /// The inductive-step problem for exactly <paramref name="preds"/>: premises (encoding plus every predicate on
        /// the pre-state) and the violation (some handler falsifies some predicate). Throws
        /// <see cref="EncodingUnsupportedException"/> when the set is not a self-contained, unconditional proof candidate.
        /// </summary>
        public (string Premises, string Violation) InductiveStep(ActorDecl actor, List<Pred> preds)
        {
            if (InitialStateOutsideEncoding(actor) is { } outside)
                throw new EncodingUnsupportedException("the initial state lies outside the encoded state space: " + outside);
            var initial = ActorInstanceState.CreateInitial(actor);
            foreach (var p in preds)
            {
                if (!initial.Fields.ContainsKey("escalated") && AorgSyntax.ReferencedPaths(p.Expr).Any(path =>
                        path is MemberExpr { Target: IdentExpr target, Member: "escalated" } && target.Name == p.QuantVar))
                    throw new EncodingUnsupportedException("synthetic 'escalated' depends on correlation-scoped transitions");
                if (!HoldsInState(p, initial))
                    throw new EncodingUnsupportedException($"`{LemmaText(actor, p)}` does not hold in the initial state");
            }
            var unsupported = new List<Pred>();
            var enc = EncodeActor(actor, preds, unsupported, allowOneShot: false, solve: false);
            if (unsupported.Count > 0 || enc.Preds.Count != preds.Count)
                throw new EncodingUnsupportedException("a predicate uses a construct the SMT encoding does not support");
            if (AppliedAssumptions.TryGetValue(actor.Name, out var applied) && applied.Count > 0)
                throw new EncodingUnsupportedException($"the proof is conditional on domain assumptions ({string.Join(", ", applied)})");
            var goals = enc.Handlers.SelectMany(h => enc.Preds.Select(p => h.Goals[p.Name]));
            return (SmtProofArtifacts.Premises(enc.Script, enc.Preds.Select(p => enc.Indicators[p.Name])), Smt.Or(goals));
        }

        // ------------------------------------------------------------ per-actor analysis

        public IEnumerable<InductionObligation> AnalyzeActor(ActorDecl actor, List<Pred> invariants)
        {
            var results = new List<InductionObligation>();
            var quantVar = invariants.FirstOrDefault()?.QuantVar ?? "x";

            // The step case ranges over values of the declared field types; a default outside them (the runtime does
            // not coerce defaults) starts the actor in a state the induction never considers.
            if (InitialStateOutsideEncoding(actor) is { } outside)
            {
                foreach (var inv in invariants)
                    results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Unsupported,
                        "The initial state lies outside the encoded state space: " + outside));
                _inductiveSets[actor.Name] = [];
                return results;
            }

            // Base case: concrete evaluation on the initial (default) state, exactly as the runtime would.
            var initial = ActorInstanceState.CreateInitial(actor);
            var baseOk = new List<Pred>();
            foreach (var inv in invariants)
            {
                if (!initial.Fields.ContainsKey("escalated") &&
                    AorgSyntax.ReferencedPaths(inv.Expr).Any(path =>
                        path is MemberExpr { Target: IdentExpr target, Member: "escalated" } && target.Name == inv.QuantVar))
                    results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Unsupported,
                        "Synthetic 'escalated' depends on correlation-scoped transitions; use bounded model checking."));
                else if (HoldsInState(inv, initial)) baseOk.Add(inv);
                else results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Violated,
                    "Violated by the initial state (field defaults).",
                    InitialState: initial.Fields.Select(kv => new ModelBinding(kv.Key, FormatConcrete(kv.Value))).ToList()));
            }

            if (baseOk.Count == 0)
            {
                _inductiveSets[actor.Name] = [];
                return results;
            }

            try
            {
                // Step case on the invariants alone.
                var first = Houdini(actor, baseOk);
                if (first.Error is not null && !first.Unknown)
                {
                    foreach (var inv in baseOk)
                        results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Unsupported, first.Error));
                    _inductiveSets[actor.Name] = [];
                    return results;
                }
                foreach (var u in first.Unsupported)
                {
                    var parts = u.Name.Split('\u0000');
                    results.Add(new InductionObligation("invariant", $"{actor.Name}.{parts[0]}", InductionStatus.Unsupported,
                        "Invariant uses a construct the SMT encoding does not support: " + parts[1]));
                }
                var supported = baseOk.Where(p => first.Unsupported.All(u => !u.Name.StartsWith(p.Name + "\u0000", StringComparison.Ordinal))).ToList();
                if (first.Unknown)
                {
                    foreach (var inv in supported)
                        results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Unknown, first.Error ?? "unknown"));
                    _inductiveSets[actor.Name] = [];
                    return results;
                }

                var proved = first.Survivors.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var inv in supported.Where(p => proved.Contains(p.Name)))
                    results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Proved,
                        $"Inductive: holds for all keys, all message payloads and all interleavings ({actor.Handlers.Count} handler(s)).{ReentrancyNote(actor)}"));
                _inductiveSets[actor.Name] = first.Survivors;

                var failing = supported.Where(p => !proved.Contains(p.Name)).ToList();
                if (failing.Count == 0) return results;

                // CTIs relative to the proven set (strongest available hypotheses).
                var ctis = failing.ToDictionary(f => f.Name, f => ExtractCti(actor, first.Survivors, f), StringComparer.Ordinal);

                // Strengthening: Houdini over invariants ∪ generated/proposed candidate lemmas.
                List<Pred> survivors = first.Survivors;
                Dictionary<string, List<string>> lemmasFor = new(StringComparer.Ordinal);
                if (options.Strengthen)
                {
                    try
                    {
                        var candidates = GenerateCandidates(actor, quantVar, supported, ctis.Values.FirstOrDefault(c => c is not null), initial);
                        var strong = Houdini(actor, supported.Concat(candidates).ToList());
                        if (strong.Unknown || strong.Error is not null)
                            Notes.Add($"{actor.Name}: lemma search inconclusive ({strong.Error ?? "solver returned unknown"})");
                        if (!strong.Unknown && strong.Error is null)
                        {
                            survivors = strong.Survivors;
                            if (options.MaxBlockingQueries > 0 && options.Artifacts is null)
                                LearnBlockingClauses(actor, initial, survivors, failing);
                            _strengthenedSets[actor.Name] = survivors;
                            var nowProved = failing.Where(f => survivors.Any(s => s.Name == f.Name)).ToList();
                            if (nowProved.Count > 0)
                            {
                                var enc = EncodeActor(actor, survivors, [], allowOneShot: false);
                                foreach (var f in nowProved)
                                    lemmasFor[f.Name] = LemmaClosure(actor, enc, survivors, f);
                            }
                        }
                    }
                    catch (SmtSolverException ex)
                    {
                        // Strengthening is best-effort: on a solver timeout, fall back to the unstrengthened result.
                        RestartSession();
                        lemmasFor.Clear();
                        _strengthenedSets.Remove(actor.Name);
                        Notes.Add($"{actor.Name}: lemma search abandoned ({ex.Message})");
                    }
                }

                foreach (var f in failing)
                {
                    var subject = $"{actor.Name}.{f.Name}";
                    if (lemmasFor.TryGetValue(f.Name, out var lemmas))
                    {
                        results.Add(new InductionObligation("invariant", subject, InductionStatus.ProvedWithLemmas,
                            $"Not inductive as stated, but proven for all reachable states with {lemmas.Count} solver-checked auxiliary lemma(s). " +
                            "Add them to the verify block to make the proof self-contained.",
                            Cti: ctis[f.Name], SuggestedLemmas: lemmas));
                        continue;
                    }
                    var trace = Bmc(actor, f, out var bmcNote, out var endToEnd);
                    if (trace is not null && endToEnd is not null)
                    {
                        // A local trace is a real bug only if the whole org can produce its inputs.
                        results.Add(endToEnd.Trace is { } full
                            ? new InductionObligation("invariant", subject, InductionStatus.Violated, endToEnd.Detail, Cti: ctis[f.Name], Trace: full)
                            : new InductionObligation("invariant", subject, InductionStatus.LocallyReachable, endToEnd.Detail, Cti: ctis[f.Name], Trace: trace));
                    }
                    else
                    {
                        results.Add(new InductionObligation("invariant", subject, InductionStatus.NotInductive,
                            $"Counterexample to induction (the pre-state satisfies every proven invariant). {bmcNote} " +
                            "Strengthen the invariant (or add a lemma that rules out the pre-state) and re-run.",
                            Cti: ctis[f.Name]));
                    }
                }
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                foreach (var inv in baseOk.Where(i => results.All(r => r.Subject != $"{actor.Name}.{i.Name}")))
                    results.Add(new InductionObligation("invariant", $"{actor.Name}.{inv.Name}", InductionStatus.Unknown, "Solver error: " + ex.Message));
                _inductiveSets[actor.Name] = [];
            }
            return results;
        }

        private static string LemmaText(ActorDecl actor, Pred p) => $"forall {p.QuantVar} in {actor.Name}: {AorgExprPrinter.Print(p.Expr)}";

        private static string ReentrancyNote(ActorDecl actor)
            => actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant)
                ? " Reentrant suspension points resume on an arbitrary invariant-satisfying state with pending writes rebased."
                : "";

        private List<string> LemmaClosure(ActorDecl actor, ActorEnc enc, List<Pred> set, Pred root)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { root.Name };
            var queue = new Queue<Pred>([root]);
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                foreach (var dep in Dependencies(enc, set, p))
                    if (visited.Add(dep)) queue.Enqueue(set.First(s => s.Name == dep));
            }
            return set.Where(s => !s.Original && visited.Contains(s.Name)).Select(s => LemmaText(actor, s)).ToList();
        }

        private string? InitialStateOutsideEncoding(ActorDecl actor)
        {
            try
            {
                new SymbolicEncoder(spec, new SmtScript()).InitialState(actor);
                return null;
            }
            catch (EncodingUnsupportedException ex)
            {
                return ex.Message;
            }
        }

        private static bool HoldsInState(Pred p, ActorInstanceState state)
        {
            try
            {
                var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [p.QuantVar] = state.Fields };
                return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(p.Expr, env));
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                return false;
            }
        }

        private static string FormatConcrete(object? v) => v switch
        {
            null => "null",
            string s => "\"" + s + "\"",
            bool b => b ? "true" : "false",
            IReadOnlyDictionary<string, object?> record => "{" + string.Join(", ", record.Select(f => $"{f.Key}: {FormatConcrete(f.Value)}")) + "}",
            IEnumerable<string> set => "{" + string.Join(", ", set.OrderBy(x => x, StringComparer.Ordinal)) + "}",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? ""
        };

        // ------------------------------------------------------------ CTI extraction

        private SmtSat CheckSatWith(SymbolicEncoder enc, IReadOnlyList<string> assumptions)
            => Session.CheckSat(assumptions.Count > 0 ? assumptions.ToList() : null);

        private CtiReport? ExtractCti(ActorDecl actor, List<Pred> proven, Pred target)
        {
            var set = proven.Where(p => p.Name != target.Name).Append(target).ToList();
            var enc = EncodeActor(actor, set, []);
            if (!enc.Indicators.ContainsKey(target.Name)) return null;
            foreach (var h in enc.Handlers)
            {
                var assumptions = set.Where(p => enc.Indicators.ContainsKey(p.Name)).Select(p => enc.Indicators[p.Name]).Append(h.Goals[target.Name]).ToList();
                var sat = enc.OneShot ? CheckSatOneShot(enc, assumptions) : CheckSatWith(enc.Encoder, assumptions);
                if (sat != SmtSat.Sat) continue;
                var universe = Universe(actor);
                var pre = ReadValues(enc.Script, enc.Pre.Select(kv => (kv.Key, kv.Value)), universe);
                var keyName = actor.KeyBy?.Name ?? "key";
                var msg = ReadValues(enc.Script, new[] { (keyName, enc.Key) }.Concat(h.Payload.Fields!.Select(kv => ($"{h.Handler.ParamName}.{kv.Key}", kv.Value))), universe);
                var effects = ReadValues(enc.Script, h.Run.Observables.Where(o => o.Value.Sort != SSort.Record || o.Value.Fields!.Count > 0), universe);
                var post = ReadValues(enc.Script, h.Run.Final.Fields.Select(kv => (kv.Key, kv.Value)), universe);
                return new CtiReport(Describe(h.Handler), pre, msg, effects, post) { Actor = actor.Name, Key = msg[0].Value };
            }
            return null;
        }

        private List<string> Universe(ActorDecl actor)
        {
            var lits = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var e in ActorExprs(actor)) CollectStrings(e, lits);
            foreach (var h in actor.Handlers.Where(h => spec.RoleTaskDecls.Any(rt => rt.Name == h.MsgType)))
                foreach (var s in h.AllowedSources) lits.Add(s);
            return lits.Take(16).ToList();
        }

        private IReadOnlyList<ModelBinding> ReadValues(SmtScript script, IEnumerable<(string Name, SVal Value)> items, List<string> universe)
        {
            // Only literals already in the encoding can be queried without changing the model.
            var lits = universe.Where(script.Literals.ContainsKey).ToList();
            var flat = new List<(string Name, string Term, bool IsSetMember, string? Elem, bool IsStr)>();
            void Add(string name, SVal v)
            {
                switch (v.Sort)
                {
                    case SSort.Record:
                        foreach (var (k, fv) in v.Fields!) Add($"{name}.{k}", fv);
                        break;
                    case SSort.Unsupported:
                        break;
                    case SSort.Set:
                        foreach (var u in lits) flat.Add((name, $"(select {v.Term} {script.Literals[u]})", true, u, false));
                        flat.Add((name, v.Card!, true, null, false));
                        break;
                    default:
                        flat.Add((name, v.Term, false, null, v.Sort == SSort.Str));
                        break;
                }
            }
            foreach (var (n, v) in items) Add(n, v);
            var values = Session.GetValues(flat.Select(f => f.Term).ToList());

            // Uninterpreted string values are rendered through the literal they equal (if any).
            var litNames = script.Literals.ToList();
            var litValues = flat.Any(f => f.IsStr) ? Session.GetValues(litNames.Select(l => l.Value).ToList()) : [];
            var byValue = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < litValues.Count; i++) byValue.TryAdd(litValues[i].ToString(), litNames[i].Key);
            var anon = new Dictionary<string, int>(StringComparer.Ordinal);
            string RenderStr(SExpr v)
            {
                var key = v.ToString();
                if (byValue.TryGetValue(key, out var lit)) return "\"" + lit + "\"";
                if (!anon.TryGetValue(key, out var n)) anon[key] = n = anon.Count + 1;
                return $"<string#{n}>";
            }

            var result = new List<ModelBinding>();
            var setMembers = new Dictionary<string, (List<string> Members, string Card)>(StringComparer.Ordinal);
            for (int i = 0; i < flat.Count; i++)
            {
                var f = flat[i];
                if (!f.IsSetMember)
                {
                    result.Add(new ModelBinding(f.Name, f.IsStr ? RenderStr(values[i]) : values[i].Render()));
                    continue;
                }
                if (!setMembers.TryGetValue(f.Name, out var sm))
                {
                    sm = ([], "");
                    setMembers[f.Name] = sm;
                    result.Add(new ModelBinding(f.Name, ""));
                }
                if (f.Elem is not null) { if (values[i].TryGetBool(out var b) && b) sm.Members.Add("\"" + f.Elem + "\""); }
                else setMembers[f.Name] = (sm.Members, values[i].Render());
            }
            return result.Select(r =>
            {
                if (!setMembers.TryGetValue(r.Name, out var sm)) return r;
                var known = sm.Members.Count;
                var more = decimal.TryParse(sm.Card, NumberStyles.Float, CultureInfo.InvariantCulture, out var card) && card > known
                    ? (known > 0 ? ", …" : "…")
                    : "";
                return new ModelBinding(r.Name, "{" + string.Join(", ", sm.Members) + more + "}");
            }).ToList();
        }
        // ------------------------------------------------------------ symbolic BMC from the initial state

        private List<CounterexampleStep>? Bmc(ActorDecl actor, Pred target, out string note, out EndToEndResult? endToEnd)
        {
            int depth = Math.Max(1, options.BmcDepth);
            note = $"No violation is reachable from the initial state within {depth} step(s) (payload values unbounded), so the CTI pre-state may be unreachable.";
            if (actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant))
                note += " (The bounded search explores atomic schedules only; with reentrancy the CTI may still be reachable through interleaved turns.)";
            List<CounterexampleStep>? trace = null;
            EndToEndResult? classified = null;
            try
            {
                var status = SymbolicSearch(actor, _ => true,
                    (enc, states, _) => states.Skip(1).Select((st, t) => Smt.Not(enc.EncodeStatePredicate(target.Expr, target.QuantVar, st))).ToList(),
                    (enc, key, selected) =>
                    {
                        if (ExtractPlan(actor, selected, enc, key) is not { } p || RunLocal(actor, target, p) is not { } t) return false;
                        var result = EndToEnd(actor, target, p);
                        // Keep the first local witness, but prefer any schedule that reproduces end-to-end.
                        if (trace is null || result.Trace is not null) (trace, classified) = (t, result);
                        return result.Trace is not null;
                    },
                    out var unknown, script => RefineNumericStrings(script, actor, target));
                endToEnd = classified;
                if (unknown) note = "Bounded search from the initial state was inconclusive (solver unknown).";
                else if (status && trace is null) note = "The symbolic witness could not be reproduced on the runtime kernel; reachability is inconclusive.";
                return trace;
            }
            catch (EncodingUnsupportedException ex)
            {
                note = "Bounded search from the initial state skipped: " + ex.Message;
                endToEnd = null;
                return null;
            }
        }

        /// <summary>
        /// Symbolic bounded search over atomic schedules of one instance of <paramref name="actor"/> from its initial
        /// state, with unbounded payload values. <paramref name="goals"/> gives one goal per step; for the first model
        /// satisfying some goal, <paramref name="onModel"/> receives the selected handler encodings up to that step and
        /// decides whether the witness is real. Returns whether the bounded encoding had a model.
        /// </summary>
        private bool SymbolicSearch(ActorDecl actor, Func<ActorHandler, bool> allow,
            Func<SymbolicEncoder, List<Dictionary<string, SVal>>, List<List<HandlerEnc>>, List<string>> goals,
            Func<SymbolicEncoder, SVal, List<HandlerEnc>, bool> onModel, out bool unknown, Action<SmtScript>? refine = null)
        {
            unknown = false;
            int depth = Math.Max(1, options.BmcDepth);
            Session.Reset(produceUnsatCores: false);
            var script = new SmtScript();
            var enc = new SymbolicEncoder(spec, script, UseArrayMaps);
            var key = enc.Fresh(SSort.Str, "key");
            var states = new List<Dictionary<string, SVal>> { enc.InitialState(actor) };
            var stepInfo = new List<(string Sel, List<HandlerEnc> Runs)>();
            int n = actor.Handlers.Count;
            for (int t = 1; t <= depth; t++)
            {
                var sel = script.Fresh($"sel{t}", "Int");
                script.Assert($"(and (>= {sel} (- 1)) (< {sel} {n}))");
                var prev = states[^1];
                var next = new Dictionary<string, SVal>(prev, StringComparer.Ordinal);
                var runs = new List<HandlerEnc>();
                for (int i = 0; i < n; i++)
                {
                    var h = actor.Handlers[i];
                    var guard = script.Define($"g{t}_{i}", "Bool", $"(= {sel} {i})");
                    if (!allow(h)) script.Assert(Smt.Not(guard));
                    var payload = ShapePayload(actor, h, enc.FreshPayload(HandlerMessageDecl(actor, h), $"s{t}.h{i}.{h.ParamName}"));
                    if (actor.KeyBy is { } by && payload.Fields!.GetValueOrDefault(by.Name) is { Sort: SSort.Str } id)
                        script.Assert(Smt.Implies(guard, $"(= {key.Term} {id.Term})"));
                    foreach (var c in PayloadConstraints(actor, h, payload, key, enc))
                        script.Assert($"(=> {guard} {c})");
                    // Bug-finding: an atomic (non-interleaved) schedule is always a valid execution.
                    var run = enc.RunHandler(actor, h with { IsReentrant = false }, prev, key, payload, guard, $"s{t}h{i}", null, _illTyped.ContainsKey(h.MsgType));
                    // Bug-finding only reports faithfully modelled executions.
                    script.Assert($"(=> {guard} (not {run.Untrusted}))");
                    runs.Add(new HandlerEnc { Index = i, Handler = h, Guard = guard, Payload = payload, Run = run });
                    foreach (var f in actor.StateFields)
                        next[f.Name] = enc.MergeVal(guard, run.Final.Fields[f.Name], next[f.Name], $"s{t}.{f.Name}");
                }
                states.Add(next);
                stepInfo.Add((sel, runs));
            }
            var reached = goals(enc, states, stepInfo.Select(s => s.Runs).ToList())
                .Select((g, t) => script.Define($"goal{t + 1}", "Bool", g)).ToList();
            script.Assert(Smt.Or(reached));
            Session.Send(script.Flush());
            var r = CheckSatWith(enc, []);
            if (r == SmtSat.Unknown) { unknown = true; return false; }
            if (r == SmtSat.Unsat) return false;

            string? block = null;
            bool ReplayModel()
            {
                block = null;
                var values = Session.GetValues(reached);
                int first = Enumerable.Range(0, depth).FirstOrDefault(i => values[i].TryGetBool(out var b) && b, -1) + 1;
                if (first == 0) return false;
                var sels = Session.GetValues(stepInfo.Take(first).Select(s => s.Sel).ToList());
                var selected = new List<HandlerEnc>();
                var chosen = new List<string>();
                for (int t = 0; t < first; t++)
                {
                    var rendered = sels[t].Render().Replace("(- ", "-", StringComparison.Ordinal).TrimEnd(')');
                    if (!int.TryParse(rendered, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si))
                        throw new EncodingUnsupportedException("cannot decode the selected handler");
                    chosen.Add($"(= {stepInfo[t].Sel} {(si < 0 ? $"(- {-si})" : si.ToString(CultureInfo.InvariantCulture))})");
                    if (si >= 0) selected.Add(stepInfo[t].Runs[si]);
                }
                block = Smt.Not(Smt.And(chosen.ToArray()));
                return onModel(enc, key, selected);
            }
            bool accepted = ReplayModel();
            if (!accepted && refine is not null && script.NumericStrings.Count > 0)
            {
                // Parsing and length are independent abstractions. Try a concrete spelling
                // of each number together, but never use this restricted search for proof.
                refine(script);
                Session.Reset(produceUnsatCores: false);
                Session.Send(script.Snapshot());
                if (Session.CheckSat() == SmtSat.Sat) accepted = ReplayModel();
            }
            // A rejected witness (e.g. an input the org cannot deliver) may have a deliverable alternative: try other
            // handler schedules. onModel may have used the session, so restart it from the script.
            for (int attempt = 1; !accepted && block is not null && attempt < MaxWitnessSchedules; attempt++)
            {
                script.Assert(block);
                Session.Reset(produceUnsatCores: false);
                Session.Send(script.Snapshot());
                if (Session.CheckSat() != SmtSat.Sat) break;
                accepted = ReplayModel();
            }
            return true;
        }

        private const int MaxWitnessSchedules = 4;

        private void RefineNumericStrings(SmtScript script, ActorDecl actor, Pred target)
        {
            var cuts = new SortedSet<double>();
            foreach (var expr in ActorExprs(actor).Append(target.Expr)) CollectNumbers(expr, cuts);
            var terms = script.NumericStrings.ToList();
            var values = Session.GetValues(terms.Select(t => $"({Smt.Parsed} {t})").ToList());
            var lengths = script.UsesStringLength
                ? Session.GetValues(terms.Select(t => $"({Smt.Length} {t})").ToList()) : null;
            for (int i = 0; i < terms.Count; i++)
            {
                var numbers = new List<string> { values[i].Render() };
                foreach (var cut in cuts)
                    foreach (var n in new[] { cut, cut - 1, cut + 1, -cut, -cut - 1, -cut + 1 })
                        numbers.Add(n.ToString("R", CultureInfo.InvariantCulture));
                var length = lengths is not null && int.TryParse(lengths[i].Render(), CultureInfo.InvariantCulture, out var size)
                    && size is > 0 and <= ValueDomains.MaxDerivedStringLength ? size : 0;
                var alternatives = numbers.Distinct(StringComparer.Ordinal).Take(32)
                    .SelectMany(s => s.Length < length ? new[] { s, s.PadLeft(length) } : new[] { s })
                    .Select(s => $"(= {terms[i]} {script.Lit(s)})");
                script.Assert(Smt.Implies($"({Smt.Parses} {terms[i]})", Smt.Or(alternatives)));
            }
        }

        // ------------------------------------------------------------ Boolean clause discovery

        private void LearnBlockingClauses(ActorDecl actor, ActorInstanceState initial, List<Pred> survivors, List<Pred> failing)
        {
            var targets = failing.ExceptBy(survivors.Select(p => p.Name), p => p.Name).ToList();
            if (targets.Count == 0) return;
            if (actor.StateFields.Count is < 1 or > 12 || actor.StateFields.Any(f => f.TypeName != "Bool") ||
                actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant))
            {
                Notes.Add($"{actor.Name}: clause learning requires 1-12 Boolean state fields and non-reentrant handlers.");
                return;
            }

            int remaining = options.MaxBlockingQueries;
            foreach (var target in targets)
            {
                if (remaining == 0) return;
                try
                {
                    int start = Queries;
                    var trial = BlockPredecessors(actor, initial, survivors, target, remaining);
                    remaining -= Queries - start;
                    if (trial is null) continue;

                    // No trial clause is evidence. Rebuild the encoding and require the entire conjunction
                    // (including the target and all mutually supporting clauses) to survive ordinary Houdini.
                    var checkedSet = Houdini(actor, trial);
                    if (checkedSet.Error is not null || checkedSet.Unknown || checkedSet.Survivors.Count != trial.Count)
                    {
                        Notes.Add($"{actor.Name}.{target.Name}: clause validation failed ({checkedSet.Error ?? "not inductive"}).");
                        return;
                    }
                    survivors.AddRange(trial.Skip(survivors.Count));
                }
                catch (SmtSolverException ex)
                {
                    RestartSession();
                    Notes.Add($"{actor.Name}: clause learning abandoned ({ex.Message}).");
                    return;
                }
                catch (EncodingUnsupportedException ex)
                {
                    Notes.Add($"{actor.Name}: clause learning unsupported ({ex.Message}).");
                    return;
                }
            }
        }

        // Single-frame, PDR-style search. Each model is a predecessor of either a property violation
        // or a pending cube. Excluding it creates a new obligation, not an assumption we can trust.
        private List<Pred>? BlockPredecessors(ActorDecl actor, ActorInstanceState initial, List<Pred> survivors, Pred target, int budget)
        {
            List<Pred> trial = [.. survivors, target];
            int start = Queries;
            var enc = EncodeActor(actor, trial, [], allowOneShot: false);
            if (enc.Indicators.Count != trial.Count)
                throw new EncodingUnsupportedException("could not encode every frame predicate distinctly");
            var frame = trial.Select(p => enc.Indicators[p.Name]).ToList();
            var goals = enc.Handlers.Select(h => h.Goals[target.Name]).ToList();

            SmtSat Check(List<string> assumptions)
            {
                if (Queries - start >= budget)
                {
                    Notes.Add($"{actor.Name}.{target.Name}: clause learning query budget exhausted.");
                    return SmtSat.Unknown;
                }
                if (enc.Script.Flush() is { Length: > 0 } commands) Session.Send(commands);
                var result = Session.CheckSat(assumptions);
                if (result == SmtSat.Unknown)
                    Notes.Add($"{actor.Name}.{target.Name}: clause learning inconclusive (solver returned unknown).");
                return result;
            }

            (string Pre, string Goal) EncodeClause(Pred clause)
            {
                var pre = enc.Encoder.EncodeStatePredicate(clause.Expr, clause.QuantVar, enc.Pre);
                var violations = enc.Handlers.Select(h => PredicateGoal(enc.Encoder, h, clause));
                return (enc.Script.Define("block", "Bool", pre), enc.Script.Define("incoming", "Bool", Smt.Or(violations)));
            }

            for (int round = 0; ; round++)
            {
                var bad = enc.Script.Define("bad", "Bool", Smt.Or(goals));
                List<string> prefix = [.. frame, bad];
                var step = Check(prefix);
                if (step == SmtSat.Unknown) return null;
                if (step == SmtSat.Unsat) return trial;
                if (round == 16)
                {
                    Notes.Add($"{actor.Name}.{target.Name}: clause learning reached the 16-clause limit.");
                    return null;
                }

                // Choose the lexicographically first predecessor (declaration order, false first)
                // independently of solver model choices. Build its complement as a disjunction.
                var literals = new List<Expr>();
                foreach (var field in actor.StateFields)
                {
                    var bit = enc.Pre[field.Name].Term;
                    var zero = Check([.. prefix, Smt.Not(bit)]);
                    if (zero == SmtSat.Unknown) return null;
                    prefix.Add(zero == SmtSat.Sat ? Smt.Not(bit) : bit);
                    var member = new MemberExpr(new IdentExpr(target.QuantVar), field.Name);
                    literals.Add(zero == SmtSat.Sat ? member : new UnaryExpr("!", member));
                }

                Pred Clause(IEnumerable<Expr> terms) => new($"@block{trial.Count}", target.QuantVar,
                    terms.Aggregate((a, b) => new BinaryExpr("||", a, b)), false);
                var clause = Clause(literals);
                if (!HoldsInState(clause, initial)) return null;

                // Drop a literal only if the broader cube misses the initial state and has no incoming
                // transition from outside itself in the current frame. Keep exact cubes pending otherwise.
                (string Pre, string Goal)? generalized = null;
                for (int i = literals.Count - 1; i >= 0 && literals.Count > 1; i--)
                {
                    var stronger = Clause(literals.Where((_, j) => j != i));
                    if (!HoldsInState(stronger, initial)) continue;
                    var probe = EncodeClause(stronger);
                    var incoming = Check([.. frame, probe.Pre, probe.Goal]);
                    if (incoming == SmtSat.Unknown) return null;
                    if (incoming == SmtSat.Sat) continue;
                    literals.RemoveAt(i);
                    clause = stronger;
                    generalized = probe;
                }
                var block = generalized ?? EncodeClause(clause);
                frame.Add(block.Pre);
                goals.Add(block.Goal);
                trial.Add(clause);
            }
        }

        // ------------------------------------------------------------ candidate lemmas

        public static IEnumerable<Expr> BuiltInCandidates(ActorDecl actor, string v, IEnumerable<Expr> predicates)
        {
            var numbers = new SortedSet<double> { 0 };
            var strings = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var e in ActorExprs(actor).Concat(predicates))
            {
                CollectNumbers(e, numbers);
                CollectStrings(e, strings);
            }
            foreach (var h in actor.Handlers.Where(h => h.HandlerKind == "message"))
                foreach (var s in h.AllowedSources)
                    if (s != "*") strings.Add(s);
            var nums = numbers.Take(10).ToList();
            var strs = strings.Take(10).ToList();

            Expr F(string name) => new MemberExpr(new IdentExpr(v), name);
            static Expr Num(double d) => new LiteralExpr(d == Math.Floor(d) && Math.Abs(d) < int.MaxValue ? (object)(int)d : d);

            var boolLits = new List<(string Field, Expr Lit)>();
            var atoms = new List<(string Field, Expr Atom)>();
            var realFields = new List<string>();
            foreach (var f in actor.StateFields)
            {
                switch (SymbolicEncoder.SortOfType(f.TypeName))
                {
                    case SSort.Bool:
                        boolLits.Add((f.Name, F(f.Name)));
                        boolLits.Add((f.Name, new UnaryExpr("!", F(f.Name))));
                        break;
                    case SSort.Real or SSort.Int:
                        realFields.Add(f.Name);
                        foreach (var k in nums)
                            foreach (var op in new[] { "==", "<=", ">=", ">", "<" })
                                atoms.Add((f.Name, new BinaryExpr(op, F(f.Name), Num(k))));
                        break;
                    case SSort.Str:
                        atoms.Add((f.Name, new BinaryExpr("==", F(f.Name), new LiteralExpr(""))));
                        foreach (var s in strs) atoms.Add((f.Name, new BinaryExpr("==", F(f.Name), new LiteralExpr(s))));
                        break;
                    case SSort.Set:
                        atoms.Add((f.Name, new CallExpr("is_empty", [F(f.Name)])));
                        foreach (var s in strs) atoms.Add((f.Name, new BinaryExpr("in", new LiteralExpr(s), F(f.Name))));
                        break;
                }
            }
            for (int i = 0; i < realFields.Count; i++)
                for (int j = 0; j < realFields.Count; j++)
                {
                    if (i == j) continue;
                    if (i < j) atoms.Add((realFields[i], new BinaryExpr("==", F(realFields[i]), F(realFields[j]))));
                    atoms.Add((realFields[i], new BinaryExpr("<=", F(realFields[i]), F(realFields[j]))));
                }

            foreach (var b in boolLits) yield return b.Lit;
            foreach (var a in atoms) yield return a.Atom;
            foreach (var (bf, bl) in boolLits)
            {
                foreach (var (af, a) in atoms.Concat(boolLits.Select(b => (b.Field, b.Lit))))
                    if (af != bf) yield return new BinaryExpr("implies", bl, a);
            }
        }

        private List<Pred> GenerateCandidates(ActorDecl actor, string v, List<Pred> invariants, CtiReport? cti, ActorInstanceState initial)
        {
            var exprs = BuiltInCandidates(actor, v, invariants.Select(i => i.Expr));
            // Optional external (e.g. LLM) proposals: parsed, then solver-checked like every other candidate.
            var proposed = new List<Expr>();
            if (options.CandidateProposer is not null)
            {
                try
                {
                    var req = new StrengtheningRequest(actor.Name, v, actor.StateFields,
                        invariants.Select(i => AorgExprPrinter.Print(i.Expr)).ToList(), cti);
                    foreach (var text in options.CandidateProposer(req) ?? [])
                    {
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        try
                        {
                            var expr = AorgParser.ParseExpression(text.Trim());
                            var lemma = new NamedAssertion("proposal", v, actor.Name, expr);
                            if (ProofReferenceBinder.AnalyzeAssertion(spec, lemma, "lemma").FirstOrDefault() is { } error)
                                Notes.Add($"{actor.Name}: ignored proposed lemma `{text.Trim()}` ({error})");
                            else
                                proposed.Add(expr);
                        }
                        catch (FormatException ex) { Notes.Add($"{actor.Name}: ignored proposed lemma `{text.Trim()}` ({ex.Message})"); }
                    }
                }
                catch (Exception ex)
                {
                    Notes.Add($"{actor.Name}: lemma proposer failed ({ex.Message}); continuing with built-in candidates.");
                }
            }

            var result = new List<Pred>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int builtIn = 0;
            foreach (var (e, isProposal) in proposed.Select(e => (e, true)).Concat(exprs.Select(e => (e, false))))
            {
                if (!isProposal && builtIn++ >= options.MaxCandidates) break;
                var text = AorgExprPrinter.Print(e);
                if (!seen.Add(text)) continue;
                var p = new Pred($"@cand{result.Count}", v, e, false);
                if (HoldsInState(p, initial)) result.Add(p);
            }
            return result;
        }

        private static IEnumerable<Expr> ActorExprs(ActorDecl actor)
        {
            static IEnumerable<Expr> Stmt(ActorStmt s) => s switch
            {
                RequireStmt r => [r.Condition],
                StashUntilStmt su => [su.Condition],
                AssignStmt a => [a.Value],
                LetDecideStmt ld => ld.Args,
                LetExternStmt le => le.Args,
                LetCallStmt lc => lc.Args,
                EmitStmt em => em.Args,
                AssignRoleTaskStmt rt => rt.Args.Append(rt.RolesExpr).Concat(rt.PayloadHashExpr is null ? [] : [rt.PayloadHashExpr]),
                IfStmt i => i.ThenBranch.SelectMany(Stmt).Concat(i.ElseBranch.SelectMany(Stmt)).Prepend(i.Condition),
                _ => []
            };
            return actor.Handlers.SelectMany(h => h.Body.SelectMany(Stmt)).Concat(actor.StateFields.Select(f => f.DefaultValue));
        }

        private static void CollectNumbers(Expr e, SortedSet<double> acc)
        {
            switch (e)
            {
                case LiteralExpr l when ExprEvaluator.IsNumeric(l.Value): acc.Add(ExprEvaluator.ToDouble(l.Value)); break;
                case UnaryExpr u: CollectNumbers(u.Operand, acc); break;
                case BinaryExpr b: CollectNumbers(b.Left, acc); CollectNumbers(b.Right, acc); break;
                case CallExpr c: foreach (var a in c.Args) CollectNumbers(a, acc); break;
                case SetLiteralExpr s: foreach (var a in s.Elements) CollectNumbers(a, acc); break;
                case MemberExpr m: CollectNumbers(m.Target, acc); break;
            }
        }

        private static void CollectStrings(Expr e, SortedSet<string> acc)
        {
            switch (e)
            {
                case LiteralExpr { Value: string s }: acc.Add(s); break;
                case UnaryExpr u: CollectStrings(u.Operand, acc); break;
                case BinaryExpr b: CollectStrings(b.Left, acc); CollectStrings(b.Right, acc); break;
                case CallExpr c: foreach (var a in c.Args) CollectStrings(a, acc); break;
                case SetLiteralExpr s:
                    foreach (var a in s.Elements)
                    {
                        if (a is IdentExpr id) acc.Add(id.Name);
                        CollectStrings(a, acc);
                    }
                    break;
            }
        }

        // ------------------------------------------------------------ irreversible effects

        public InductionObligation ProveEffect(string subject, EffectAssertion effect, IReadOnlySet<LetCallStmt>? onlySites = null)
        {
            var actor = spec.Actors.Single(a => a.Name == effect.ActorName);
            var operation = $"{effect.ToolName}.{effect.OpName}";
            InductionObligation Result(InductionStatus status, string detail, CtiReport? cti = null)
                => new("effect", subject, status, detail, Cti: cti, Covers: [subject]);

            if (effect.KeyArgument is not null && (actor.IsReentrant || actor.Handlers.Any(h => h.IsReentrant)))
                return Result(InductionStatus.Unsupported, "at_most_once needs a non-reentrant writer; use bounded model checking.");
            // An ill-typed payload can take a branch that its declared sort makes unreachable.
            foreach (var handler in actor.Handlers)
                if (_illTyped.TryGetValue(handler.MsgType, out var why))
                    return Result(InductionStatus.Unsupported, $"Cannot trust {actor.Name}'s input: {why}.");
            try
            {
                var enc = EncodeActor(actor, _inductiveSets.GetValueOrDefault(actor.Name) ?? [], []);
                bool CanViolate(string site, string violation)
                {
                    var status = CheckSatOneShot(enc, enc.Indicators.Values.Append(violation));
                    if (status == SmtSat.Unknown)
                        throw new SmtSolverException($"Solver returned unknown for {operation}.");
                    // Only the successful witness is a proof obligation, not the rejected candidate fields.
                    if (status == SmtSat.Unsat)
                        options.Artifacts?.Add("effect", [subject], site, enc.Script, enc.Indicators.Values, violation);
                    return status == SmtSat.Sat;
                }

                var calls = new Dictionary<HandlerEnc, string>();
                int sites = 0;
                foreach (var h in enc.Handlers)
                {
                    var called = "false";
                    foreach (var site in h.Run.Effects.Where(s => s.Call.ToolName == effect.ToolName && s.Op.Name == effect.OpName))
                    {
                        if (onlySites is not null && !onlySites.Contains(site.Call)) continue;
                        sites++;
                        var fields = site.Op.Params;
                        if (!fields.Select(p => SymbolicEncoder.SortOfType(p.TypeName)).SequenceEqual(site.Arguments.Select(a => a.Sort)))
                            return Result(InductionStatus.Unsupported, $"{Describe(h.Handler)}: arguments do not match {operation}.");
                        var args = fields.Zip(site.Arguments).ToDictionary(p => p.First.Name, p => p.Second, StringComparer.Ordinal);
                        var ok = effect.KeyArgument is { } key
                            ? Smt.And($"(= {args[key].Term} {enc.Key.Term})", Smt.Not(called))
                            : enc.Encoder.EncodeEffectPredicate(effect.Predicate!, args, h.Run.Final);
                        if (CanViolate($"{actor.Name}.{operation}:call:{sites}",
                            Smt.And(h.Guard, Smt.Or(h.Run.Untrusted, Smt.And(site.PathCondition, Smt.Not(ok))))))
                        {
                            var universe = Universe(actor);
                            var cti = new CtiReport(Describe(h.Handler),
                                ReadValues(enc.Script, enc.Pre.Select(p => (p.Key, p.Value)), universe),
                                ReadValues(enc.Script, h.Payload.Fields!.Select(p => ($"{h.Handler.ParamName}.{p.Key}", p.Value)), universe),
                                ReadValues(enc.Script, args.Select(p => ($"{operation}.{p.Key}", p.Value)).Append(("actor key", enc.Key)), universe),
                                ReadValues(enc.Script, h.Run.Final.Fields.Select(p => (p.Key, p.Value)), universe));
                            cti = cti with { Actor = actor.Name, Key = cti.Effects.LastOrDefault(b => b.Name == "actor key")?.Value };
                            return Result(InductionStatus.NotInductive, effect.KeyArgument is null
                                ? $"Cannot establish the {operation} predicate against the committed state."
                                : $"Cannot establish that {operation} uses the actor key and occurs at most once per turn.", cti);
                        }
                        called = Smt.Or(called, site.PathCondition);
                    }
                    calls.Add(h, called);
                }
                if (sites == 0)
                    return Result(InductionStatus.Unsupported, $"No irreversible {operation} call sites in {actor.Name}.");
                if (effect.KeyArgument is null)
                    return Result(InductionStatus.Proved, $"Every committed {operation} intent satisfies the predicate ({sites} call site(s)).");

                // After the first call the witness stays true across every handler, and no call can start true.
                // This proves uniqueness without assuming that the runtime's own once-ledger rejects duplicates.
                foreach (var (name, pre) in enc.Pre.Where(f => f.Value.Sort == SSort.Bool))
                {
                    var badStep = Smt.Or(calls.Select(entry =>
                    {
                        var (h, called) = entry;
                        var post = h.Run.Final.Fields[name].Term;
                        return Smt.And(h.Guard, Smt.Or(h.Run.Untrusted,
                            Smt.And(pre.Term, Smt.Not(post)),
                            Smt.And(called, Smt.Or(pre.Term, Smt.Not(post)))));
                    }));
                    if (!CanViolate($"{actor.Name}.{operation}:witness:{name}", badStep))
                        return Result(InductionStatus.Proved,
                            $"{operation} occurs at most once per actor key; solver-checked monotone witness: {actor.Name}.{name}.");
                }
                return Result(InductionStatus.NotInductive,
                    $"No Boolean field permanently records the first {operation} intent. Use bounded model checking.");
            }
            catch (EncodingUnsupportedException ex)
            {
                return Result(InductionStatus.Unsupported, ex.Message);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                return Result(InductionStatus.Unknown, ex.Message);
            }
        }

        // ------------------------------------------------------------ assume / guarantee

        public InductionObligation ProveGuarantee(string domain, DomainContract g)
        {
            var subject = $"{domain}.{g.Name}";
            var dom = spec.Domains.First(d => d.Name == domain);
            if (!dom.ExportsMsgs.Contains(g.MsgType))
                Notes.Add($"{subject}: guarantee on {g.MsgType}, which {domain} does not list in `exports`.");

            // Membership is by name, whichever list names the principal: senders are matched to domains the same way
            // (DomainOf), so every actor and agent a domain lists must have its emits checked.
            var members = Members(dom);
            var agentEmitters = spec.Agents.Where(a => members.Contains(a.Name) && a.Emits.Any(e => e.MsgType == g.MsgType)).ToList();
            if (agentEmitters.Count > 0)
                return new InductionObligation("guarantee", subject, InductionStatus.Violated,
                    $"{g.MsgType} is emitted by agent(s) {string.Join(", ", agentEmitters.Select(a => a.Name))}; LLM-produced payloads are unconstrained, " +
                    "so the guarantee cannot hold. Route the message through a deterministic actor that validates it.");

            var actors = spec.Actors.Where(a => members.Contains(a.Name) && EmitsMessage(a, g.MsgType)).ToList();
            int sites = 0;
            var usedLemmas = new List<string>();
            try
            {
                foreach (var actor in actors)
                {
                    var proven = _inductiveSets.GetValueOrDefault(actor.Name) ?? [];
                    var r = CheckEmits(actor, subject, g, proven, out var cti, out var count, out _, out var ctiUsesState);
                    sites += count;
                    if (r == SmtSat.Sat && options.Strengthen && ctiUsesState)
                    {
                        var strong = StrengthenedSet(actor);
                        if (strong.Count > proven.Count)
                        {
                            try
                            {
                                var r2 = CheckEmits(actor, subject, g, strong, out var cti2, out _, out var lemmas, out _);
                                if (r2 == SmtSat.Unsat) { r = r2; usedLemmas.AddRange(lemmas); }
                                else cti = cti2 ?? cti;
                            }
                            catch (SmtSolverException)
                            {
                                // Best-effort: keep the counterexample from the unstrengthened check.
                                RestartSession();
                            }
                        }
                    }
                    if (r == SmtSat.Unknown)
                        return new InductionObligation("guarantee", subject, InductionStatus.Unknown, $"Solver returned unknown for emits in {actor.Name}.");
                    if (r == SmtSat.Sat)
                    {
                        // The counterexample starts from an arbitrary invariant-satisfying state: confirm it end-to-end.
                        var violation = $"{actor.Name} can emit {g.MsgType} violating `{AorgExprPrinter.Print(g.Predicate)}`";
                        return ClassifyGuaranteeFailure(actor, g) switch
                        {
                            { Result.Trace: { } full } c => new InductionObligation("guarantee", subject, InductionStatus.Violated,
                                $"{violation}. {c.Result.Detail}", Cti: cti, Trace: full),
                            { } c => new InductionObligation("guarantee", subject, InductionStatus.LocallyReachable,
                                $"{violation}. {c.Result.Detail}", Cti: cti, Trace: c.Local),
                            null => new InductionObligation("guarantee", subject, InductionStatus.NotInductive,
                                $"{violation} from a pre-state that satisfies its proven invariants, but no trace from its initial state " +
                                $"reaches such an emit within {Math.Max(1, options.BmcDepth)} step(s). Strengthen {actor.Name}'s invariants or the guarantee.", Cti: cti)
                        };
                    }
                }
            }
            catch (EncodingUnsupportedException ex)
            {
                return new InductionObligation("guarantee", subject, InductionStatus.Unsupported, ex.Message);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                return new InductionObligation("guarantee", subject, InductionStatus.Unknown, "Solver error: " + ex.Message);
            }

            if (usedLemmas.Count > 0)
                return new InductionObligation("guarantee", subject, InductionStatus.ProvedWithLemmas,
                    $"Every {g.MsgType} emitted by {domain} satisfies `{AorgExprPrinter.Print(g.Predicate)}` ({sites} emit site(s)), using solver-checked actor lemmas.",
                    SuggestedLemmas: usedLemmas.Distinct().ToList());
            return new InductionObligation("guarantee", subject, InductionStatus.Proved,
                sites == 0
                    ? $"{domain} never emits {g.MsgType} (vacuously true)."
                    : $"Every {g.MsgType} emitted by {domain} satisfies `{AorgExprPrinter.Print(g.Predicate)}` ({sites} emit site(s); all keys, payloads and interleavings).");
        }

        private List<Pred> StrengthenedSet(ActorDecl actor)
        {
            if (_strengthenedSets.TryGetValue(actor.Name, out var s)) return s;
            var initial = ActorInstanceState.CreateInitial(actor);
            var proven = _inductiveSets.GetValueOrDefault(actor.Name) ?? [];
            var quantVar = proven.FirstOrDefault()?.QuantVar ?? "x";
            var cands = GenerateCandidates(actor, quantVar, proven, null, initial);
            List<Pred> result;
            try
            {
                var h = Houdini(actor, proven.Concat(cands).ToList());
                result = h.Unknown || h.Error is not null ? proven : h.Survivors;
            }
            catch (SmtSolverException)
            {
                RestartSession();
                result = proven;
            }
            _strengthenedSets[actor.Name] = result;
            return result;
        }

        private static bool HandlerReadsState(ActorDecl actor, ActorHandler h)
        {
            if (actor.StateFields.Count == 0) return false;
            var stateFields = actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            static bool ExprReads(Expr e, HashSet<string> fields) => e switch
            {
                IdentExpr id => fields.Contains(id.Name),
                MemberExpr m => ExprReads(m.Target, fields),
                UnaryExpr u => ExprReads(u.Operand, fields),
                BinaryExpr b => ExprReads(b.Left, fields) || ExprReads(b.Right, fields),
                CallExpr c => c.Args.Any(a => ExprReads(a, fields)),
                SetLiteralExpr s => s.Elements.Any(x => ExprReads(x, fields)),
                _ => false
            };
            static bool StmtsRead(IEnumerable<ActorStmt> stmts, HashSet<string> fields) => stmts.Any(s => s switch
            {
                RequireStmt r => ExprReads(r.Condition, fields),
                StashUntilStmt su => ExprReads(su.Condition, fields),
                AssignStmt a => (a.SetAdd && fields.Contains(a.TargetField)) || ExprReads(a.Value, fields),
                LetDecideStmt ld => ld.Args.Any(a => ExprReads(a, fields)),
                LetJudgeStmt lj => lj.Args.Any(a => ExprReads(a, fields)),
                LetExternStmt le => le.Args.Any(a => ExprReads(a, fields)),
                LetCallStmt lc => lc.Args.Any(a => ExprReads(a, fields)),
                EmitStmt em => em.Args.Any(a => ExprReads(a, fields)),
                AssignRoleTaskStmt rt => rt.Args.Any(a => ExprReads(a, fields))
                    || ExprReads(rt.RolesExpr, fields)
                    || (rt.PayloadHashExpr is not null && ExprReads(rt.PayloadHashExpr, fields)),
                IfStmt i => ExprReads(i.Condition, fields) || StmtsRead(i.ThenBranch, fields) || StmtsRead(i.ElseBranch, fields),
                _ => false
            });
            return StmtsRead(h.Body, stateFields);
        }

        private SmtSat CheckEmits(ActorDecl actor, string subject, DomainContract g, List<Pred> hypotheses, out CtiReport? cti, out int sites, out List<string> lemmas, out bool ctiUsesState)
        {
            cti = null;
            sites = 0;
            lemmas = [];
            ctiUsesState = true;
            var enc = EncodeActor(actor, hypotheses, []);
            var all = hypotheses.Where(p => enc.Indicators.ContainsKey(p.Name)).ToList();
            var assumptions = all.Select(p => enc.Indicators[p.Name]).ToList();
            var deps = new HashSet<string>(StringComparer.Ordinal);
            bool hasCandidateLemmas = all.Any(p => !p.Original);
            foreach (var h in enc.Handlers)
            {
                foreach (var site in h.Run.Emits.Where(e => e.MsgType == g.MsgType))
                {
                    if (site.IllTyped is not null) throw new EncodingUnsupportedException(site.IllTyped);
                    sites++;
                    var payload = SVal.Record(site.Payload);
                    var ok = enc.Encoder.EncodeMessagePredicate(g.Predicate, g.QuantifierVar, payload);
                    var goal = enc.Script.Fresh($"emitgoal_h{h.Index}_{site.Ordinal}", "Bool");
                    DefineEmitGoal(enc.Script, goal, h, site, ok);
                    options.Artifacts?.Add("guarantee", [subject],
                        $"{actor.Name}/handler{h.Index}/emit{site.Ordinal}", enc.Script, assumptions, goal);
                    SmtSat r;
                    if (enc.OneShot || (enc.Script.UsesFp && solver.Kind != "cvc5"))
                    {
                        r = CheckSatOneShot(enc, assumptions.Append(goal));
                        if (r == SmtSat.Unsat)
                        {
                            if (hasCandidateLemmas)
                                foreach (var p in all.Where(p => !p.Original)) deps.Add(LemmaText(actor, p));
                            continue;
                        }
                    }
                    else
                    {
                        Session.Send(enc.Script.Flush());
                        r = Session.CheckSat(assumptions.Append(goal).ToList());
                        if (r == SmtSat.Unsat)
                        {
                            if (!hasCandidateLemmas) continue;
                            var byInd = all.ToDictionary(p => enc.Indicators[p.Name], p => p, StringComparer.Ordinal);
                            foreach (var lit in Session.GetUnsatCore())
                                if (byInd.TryGetValue(lit, out var p) && !p.Original) deps.Add(LemmaText(actor, p));
                            continue;
                        }
                    }
                    if (r == SmtSat.Sat)
                    {
                        ctiUsesState = HandlerReadsState(actor, h.Handler);
                        var universe = Universe(actor);
                        var pre = ReadValues(enc.Script, enc.Pre.Select(kv => (kv.Key, kv.Value)), universe);
                        var msg = ReadValues(enc.Script, h.Payload.Fields!.Select(kv => ($"{h.Handler.ParamName}.{kv.Key}", kv.Value)), universe);
                        var emitted = ReadValues(enc.Script, h.Run.Observables.Concat(site.Payload.Select(kv => ($"emit {g.MsgType}.{kv.Key}", kv.Value))), universe);
                        var post = ReadValues(enc.Script, h.Run.Final.Fields.Select(kv => (kv.Key, kv.Value)), universe);
                        cti = new CtiReport(Describe(h.Handler), pre, msg, emitted, post)
                        {
                            Actor = actor.Name, Key = ReadValues(enc.Script, [("key", enc.Key)], universe)[0].Value
                        };
                    }
                    return r;
                }
            }
            lemmas = deps.ToList();
            return SmtSat.Unsat;
        }

        public InductionObligation DischargeAssumption(Assumption a, List<Assumption> guarantees, Dictionary<(string, string), InductionObligation> status)
        {
            var subject = $"{a.Domain}.{a.Contract.Name}";
            var m = a.Contract.MsgType;
            var exporters = spec.Domains.Where(d => d.Name != a.Domain && d.ExportsMsgs.Contains(m)).ToList();
            if (exporters.Count == 0)
                return new InductionObligation("assumption", subject, InductionStatus.Undischarged,
                    $"No peer domain exports {m}, so nothing guarantees `{AorgExprPrinter.Print(a.Contract.Predicate)}`.");

            var by = new List<string>();
            try
            {
                foreach (var p in exporters)
                {
                    var gs = guarantees.Where(g => g.Domain == p.Name && g.Contract.MsgType == m).ToList();
                    if (gs.Count == 0)
                        return new InductionObligation("assumption", subject, InductionStatus.Undischarged,
                            $"{p.Name} exports {m} without a predicate guarantee, so `{AorgExprPrinter.Print(a.Contract.Predicate)}` is not established.");
                    var unproven = gs.FirstOrDefault(g => !status[(g.Domain, g.Contract.Name)].Holds);
                    if (unproven is not null)
                        return new InductionObligation("assumption", subject, InductionStatus.Undischarged,
                            $"Relies on {p.Name}.{unproven.Contract.Name}, which is not proven.");

                    Session.Reset(produceUnsatCores: false);
                    var script = new SmtScript();
                    var enc = new SymbolicEncoder(spec, script, UseArrayMaps);
                    // Contracts cover raw exports as well as delivered payloads; handlers see only the latter.
                    var msg = enc.FreshPayload(_messages.GetValueOrDefault(m), "m", _boxedEmits);
                    foreach (var g in gs) script.Assert(enc.EncodeMessagePredicate(g.Contract.Predicate, g.Contract.QuantifierVar, msg));
                    var violation = Smt.Not(enc.EncodeMessagePredicate(a.Contract.Predicate, a.Contract.QuantifierVar, msg));
                    options.Artifacts?.Add("assumption", [subject], p.Name, script, [], violation);
                    script.Assert(violation);
                    Session.Send(script.Flush());
                    var r = Session.CheckSat();
                    if (r == SmtSat.Sat)
                    {
                        var vals = ReadValues(script, msg.Fields!.Select(kv => ($"{a.Contract.QuantifierVar}.{kv.Key}", kv.Value)), []);
                        return new InductionObligation("assumption", subject, InductionStatus.Undischarged,
                            $"{p.Name}'s guarantee(s) {string.Join(", ", gs.Select(g => g.Contract.Name))} do not entail `{AorgExprPrinter.Print(a.Contract.Predicate)}`; " +
                            $"counterexample {m}({string.Join(", ", vals.Select(v => $"{v.Name}={v.Value}"))}).");
                    }
                    if (r == SmtSat.Unknown)
                        return new InductionObligation("assumption", subject, InductionStatus.Unknown, "Solver returned unknown for the entailment check.");
                    by.AddRange(gs.Select(g => $"{p.Name}.{g.Contract.Name}"));
                }
            }
            catch (EncodingUnsupportedException ex)
            {
                return new InductionObligation("assumption", subject, InductionStatus.Unsupported, ex.Message);
            }
            catch (SmtSolverException ex)
            {
                RestartSession();
                return new InductionObligation("assumption", subject, InductionStatus.Unknown, "Solver error: " + ex.Message);
            }
            return new InductionObligation("assumption", subject, InductionStatus.Proved,
                $"Discharged: entailed by {string.Join(", ", by)} (proven in the producing domain); used to constrain {m} payloads in {a.Domain}.");
        }
    }

    /// <summary>Human-readable rendering of a report (used by `aorg prove`).</summary>
    public static string FormatObligation(InductionObligation o)
    {
        var sb = new StringBuilder();
        if (o.InitialState is { Count: > 0 })
            sb.AppendLine("    initial state: " + string.Join(", ", o.InitialState.Select(b => $"{b.Name}={b.Value}")));
        if (o.Cti is { } cti)
        {
            sb.AppendLine($"    counterexample to induction — {cti.Handler}");
            sb.AppendLine("      pre-state : " + string.Join(", ", cti.PreState.Select(b => $"{b.Name}={b.Value}")));
            sb.AppendLine("      message   : " + string.Join(", ", cti.Message.Select(b => $"{b.Name}={b.Value}")));
            if (cti.Effects.Count > 0)
                sb.AppendLine("      effects   : " + string.Join(", ", cti.Effects.Select(b => $"{b.Name}={b.Value}")));
            sb.AppendLine("      post-state: " + string.Join(", ", cti.PostState.Select(b => $"{b.Name}={b.Value}")));
        }
        if (o.Trace is { Count: > 0 })
        {
            sb.AppendLine("    reachable trace from the initial state:");
            for (int i = 0; i < o.Trace.Count; i++)
            {
                var s = o.Trace[i];
                sb.AppendLine($"      step {i + 1}: {s.Handler}");
                sb.AppendLine("        message: " + string.Join(", ", s.Message.Select(b => $"{b.Name}={b.Value}")));
                if (s.Effects.Count > 0)
                    sb.AppendLine("        effects: " + string.Join(", ", s.Effects.Select(b => $"{b.Name}={b.Value}")));
                sb.AppendLine("        state  : " + string.Join(", ", s.StateAfter.Select(b => $"{b.Name}={b.Value}")));
            }
        }
        if (o.SuggestedLemmas is { Count: > 0 })
        {
            sb.AppendLine("    suggested lemmas (solver-checked):");
            int n = 1;
            foreach (var l in o.SuggestedLemmas)
                sb.AppendLine($"      invariant {o.Subject.Split('.').Last()}_Lemma{n++}: {l}");
        }
        return sb.ToString();
    }
}
