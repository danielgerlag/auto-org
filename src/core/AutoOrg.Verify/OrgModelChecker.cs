using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed partial record VerificationStep(string Principal, string Action, string StateSummary);

/// <summary>
/// What the explored state space actually exercised. Vacuous invariants never exercised an antecedent or domain;
/// legacy vacuous temporals were satisfied before any transition. TriggerCounts counts distinct keys or matching
/// tuples; EffectTriggers counts matching committed calls for which the implication antecedent held.
/// </summary>
public sealed record VerificationCoverage(
    int HandlersTotal,
    int HandlersCompleted,
    int BranchesTotal,
    int BranchesTaken,
    int DecisionRowsTotal,
    int DecisionRowsHit,
    IReadOnlyList<string> Findings,
    IReadOnlyList<string> VacuousInvariants,
    IReadOnlyDictionary<string, int>? ActorKeyCounts = null)
{
    public IReadOnlySet<int> VacuousInvariantIndices { get; init; } = new HashSet<int>();
    public IReadOnlyList<TemporalVacuity> VacuousTemporals { get; init; } = [];
    public IReadOnlyDictionary<string, int>? EffectTriggers { get; init; }
    public IReadOnlyList<string> UnprotectedOperations { get; init; } = [];
    public IReadOnlyDictionary<string, int> TriggerCounts { get; init; } = new Dictionary<string, int>();
}

public sealed record TemporalVacuity(int Index, string Name, string? EmptyDomain)
{
    public string Description => EmptyDomain is null
        ? $"{Name} (vacuous: `eventually` already holds in the initial state; use a goal that starts false to check progress)"
        : $"{Name} (vacuous: `forall` over {EmptyDomain} is empty in the initial state; check the actor key bounds)";
}

public sealed record VerificationReport(
    string VerifyName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty,
    string? FailureKind,
    IReadOnlyList<VerificationStep>? CounterexampleTrace,
    double MaxObservedCostUsd = 0.0,
    int MaxObservedTokens = 0,
    int MaxObservedAgentSteps = 0,
    VerificationCoverage? Coverage = null,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyDictionary<string, string>? DerivedDomains = null,
    int? LoopStartIndex = null,
    IReadOnlyList<string>? Reductions = null,
    IReadOnlyDictionary<string, double>? CounterexampleTunables = null)
{
    public ViolationExplanation? MonitorViolation { get; init; }
    /// <summary>Zero-based index for invariant, eventually or effect failures. Monitor names must be unique.</summary>
    public int? ViolatedPropertyIndex { get; init; }
    public IReadOnlyDictionary<string, string>? EffectiveLimits { get; init; }
    public ProofModelAssumptions? Assumptions { get; init; }
    public IReadOnlyList<string>? DomainApproximations { get; init; }
    public bool ExploredAllStates => Passed || FailureKind == "Vacuity"
        || (FailureKind == "TemporalLiveness" && (MonitorViolation is null || LoopStartIndex is not null));
}
// LoopStartIndex: for a `TemporalLiveness` lasso, the index into CounterexampleTrace of the first step of the loop; the
// trace's last step returns to the state reached just before that step. Null for terminal (deadlock) witnesses.
// Reductions: state-space reductions applied in this run (each still exhaustive for the reported verdict).

public static partial class OrgModelChecker
{
    /// <summary>Bound key that turns vacuous properties into a verification failure.</summary>
    public const string FailOnVacuityBound = "FailOnVacuity";
    /// <summary>Bound key that models agent emits with unpinned correlation `Id` fields (runtime opt-out of key pinning).</summary>
    public const string AgentKeyPinningBound = "AgentKeyPinning";
    /// <summary>Bound key: how many messages one correlation key can receive per `input` declaration.</summary>
    public const string MaxWorldInputsPerKeyBound = "MaxWorldInputsPerKey";
    /// <summary>Bound key: how many messages one agent activation may emit before it must finish.</summary>
    public const string MaxAgentEmitsPerActivationBound = "MaxAgentEmitsPerActivation";
    internal const int DefaultMaxWorldInputsPerKey = 2;
    internal const int DefaultMaxAgentEmitsPerActivation = 2;

    private static ProofModelAssumptions DescribeAssumptions(VerifyDecl verify)
    {
        var inputs = verify.ExternalEmits.Select(e =>
            $"{e.ExternalName}:{e.MsgType}->{e.TargetActor} ({(e.Optional ? "optional" : "fair")})").ToList();
        var handlers = verify.FairDeliveryPerKey ? "per message handler and key" : "per message handler across keys";
        var fairness = verify.ChecksFairCycles
            ? $"weak fairness {handlers} (including resumes), per timer/reminder handler, actor drop, agent, role and fair world declaration; not per payload or envelope"
            : verify.Responses is { Count: > 0 }
                ? "no delay bound assumed; pending responses fail at stops even if optional steps remain"
                : "not used for safety";
        return new("reliable unordered mailbox; fresh inputs, no transport loss or duplication; ephemeral timers may be lost",
            fairness, inputs);
    }

    internal static int IntBound(VerifyDecl verify, string key, int fallback) =>
        verify.Bounds.TryGetValue(key, out var v) && v.Count > 0
            ? Convert.ToInt32(v[0], System.Globalization.CultureInfo.InvariantCulture)
            : fallback;

    /// <param name="maxStates">Default state budget; the verify block's `MaxStates` bound overrides it.</param>
    /// <param name="maxStatesCap">Hard cap on the budget, applied after `MaxStates` (e.g. an editor that must stay responsive).</param>
    public static VerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStates = 200_000, bool failOnVacuity = false, int? maxStatesCap = null)
        => Verify(spec, verify, maxStates, failOnVacuity, maxStatesCap, null);

    internal static VerificationReport ObserveForDiscovery(OrgSpec spec, VerifyDecl verify, int maxStates,
        Action<string, IReadOnlyDictionary<string, object?>> observe)
    {
        // Committed instances are immutable and shared across world states.
        var seen = new HashSet<Instance>();
        return Verify(spec, verify, maxStates, false, maxStates, state =>
        {
            foreach (var (actor, instances) in state.ActorStates)
                foreach (var instance in instances.Values)
                    if (seen.Add(instance)) observe(actor, instance.Fields);
        });
    }

    /// <summary>A full verification run that also reports every committed actor instance (actor name, fields).</summary>
    internal static VerificationReport VerifyObservingInstances(OrgSpec spec, VerifyDecl verify, bool failOnVacuity,
        Action<string, IReadOnlyDictionary<string, object?>> observe, int maxStates = 200_000)
    {
        var seen = new HashSet<Instance>();
        return Verify(spec, verify, maxStates, failOnVacuity, null, state =>
        {
            foreach (var (actor, instances) in state.ActorStates)
                foreach (var instance in instances.Values)
                    if (seen.Add(instance)) observe(actor, instance.Fields);
        });
    }

    private static VerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStates, bool failOnVacuity,
        int? maxStatesCap, Action<WorldState>? observe)
    {
        if (ProofReferenceBinder.Analyze(spec, verify).FirstOrDefault() is { } error)
            return new(verify.Name, false, 0, 0, 0, error.ToString(), "InvalidProofReference", null);
        if (verify.ConservationClaims.Count > 0)
            return new(verify.Name, false, 0, 0, 0, ConservationDecl.RequiresInduction, "Unsupported", null);
        if (verify.KeyRelationClaims.Count > 0)
            return new(verify.Name, false, 0, 0, 0, KeyRelationDecl.RequiresInduction, "Unsupported", null);

        var cov = new CoverageTracker(spec, verify);
        var rep = VerifyCore(spec, verify, maxStates, maxStatesCap, cov, observe);

        var domains = ValueDomains.For(spec, verify);
        var coverage = cov.Build();
        var warnings = new List<string>(domains.Notes);
        warnings.AddRange(cov.Limits.Select(l => $"Bound: {l}"));
        warnings.AddRange(rep.Warnings ?? []);
        // Coverage only means something when the whole bounded state space was explored.
        if (rep.ExploredAllStates)
            warnings.AddRange(coverage.Findings);
        else
            coverage = coverage with { Findings = [], VacuousInvariants = [], VacuousInvariantIndices = new HashSet<int>(), VacuousTemporals = [], TriggerCounts = new Dictionary<string, int>(), EffectTriggers = null };
        var approximations = domains.ApproximationNotes;
        rep = rep with
        {
            Coverage = coverage,
            Warnings = warnings,
            DerivedDomains = domains.DerivedDomains,
            DomainApproximations = approximations.Count > 0 ? approximations : null
        };

        bool strictVacuity = failOnVacuity
            || (verify.Bounds.TryGetValue(FailOnVacuityBound, out var fv) && fv.Count > 0 && ExprEvaluator.ToBool(fv[0]));
        var vacuity = coverage.VacuousInvariants.FirstOrDefault() ?? coverage.VacuousTemporals.FirstOrDefault()?.Description;
        vacuity ??= coverage.TriggerCounts.Where(kv => kv.Value == 0).Select(kv => $"{kv.Key} (vacuous: trigger never occurred)").FirstOrDefault();
        vacuity ??= coverage.EffectTriggers?.FirstOrDefault(e => e.Value == 0).Key;
        if (strictVacuity && rep.Passed && vacuity is not null)
        {
            rep = rep with
            {
                Passed = false,
                FailureKind = "Vacuity",
                ViolatedProperty = vacuity
            };
        }
        return rep;
    }

}
