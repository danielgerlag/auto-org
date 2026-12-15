using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed partial record VerificationStep(string Principal, string Action, string StateSummary);

/// <summary>
/// What the explored state space actually exercised. Anything listed in <see cref="Findings"/> was never reached under
/// the verified bounds, so properties depending on it hold vacuously; <see cref="VacuousInvariants"/> lists invariant
/// implications whose antecedent never held in any reachable state.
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
    IReadOnlyDictionary<string, int>? ActorKeyCounts = null);

public sealed record VerificationReport(
    string VerifyName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty,
    string? FailureKind, // "SafetyInvariant" | "TemporalLiveness" | "StateLimitExceeded" | "MailboxLimitExceeded" | "Vacuity" | "InvalidProofReference"
    IReadOnlyList<VerificationStep>? CounterexampleTrace,
    double MaxObservedCostUsd = 0.0,
    int MaxObservedTokens = 0,
    int MaxObservedAgentSteps = 0,
    VerificationCoverage? Coverage = null,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyDictionary<string, string>? DerivedDomains = null,
    int? LoopStartIndex = null,
    IReadOnlyList<string>? Reductions = null,
    IReadOnlyDictionary<string, double>? CounterexampleTunables = null);
// LoopStartIndex: for a `TemporalLiveness` lasso, the index into CounterexampleTrace of the first step of the loop; the
// trace's last step returns to the state reached just before that step. Null for terminal (deadlock) witnesses.
// Reductions: state-space reductions applied in this run (each still exhaustive for the reported verdict).

public static partial class OrgModelChecker
{
    /// <summary>Bound key that turns vacuous invariant implications into a verification failure.</summary>
    public const string FailOnVacuityBound = "FailOnVacuity";
    /// <summary>Bound key that models agent emits with unpinned correlation `Id` fields (runtime opt-out of key pinning).</summary>
    public const string AgentKeyPinningBound = "AgentKeyPinning";
    /// <summary>Bound key: how many `world_emit` inputs one correlation key can receive per `world_emit` declaration.</summary>
    public const string MaxWorldInputsPerKeyBound = "MaxWorldInputsPerKey";
    /// <summary>Bound key: how many messages one agent activation may emit before it must finish.</summary>
    public const string MaxAgentEmitsPerActivationBound = "MaxAgentEmitsPerActivation";
    internal const int DefaultMaxWorldInputsPerKey = 2;
    internal const int DefaultMaxAgentEmitsPerActivation = 2;

    internal static int IntBound(VerifyDecl verify, string key, int fallback) =>
        verify.Bounds.TryGetValue(key, out var v) && v.Count > 0
            ? Convert.ToInt32(v[0], System.Globalization.CultureInfo.InvariantCulture)
            : fallback;

    /// <param name="maxStates">Default state budget; the verify block's `MaxStates` bound overrides it.</param>
    /// <param name="maxStatesCap">Hard cap on the budget, applied after `MaxStates` (e.g. an editor that must stay responsive).</param>
    public static VerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStates = 200_000, bool failOnVacuity = false, int? maxStatesCap = null)
    {
        if (ProofReferenceBinder.Analyze(spec, verify).FirstOrDefault() is { } error)
            return new(verify.Name, false, 0, 0, 0, error.ToString(), "InvalidProofReference", null);

        var previous = s_cov;
        var cov = new CoverageTracker(spec, verify);
        s_cov = cov;
        VerificationReport rep;
        try
        {
            rep = VerifyCore(spec, verify, maxStates, maxStatesCap);
        }
        finally
        {
            s_cov = previous;
        }

        var domains = ValueDomains.For(spec, verify);
        var coverage = cov.Build();
        var warnings = new List<string>(domains.Notes);
        warnings.AddRange(cov.Limits.Select(l => $"Bound: {l}"));
        warnings.AddRange(rep.Warnings ?? []);
        // Coverage only means something when the whole bounded state space was explored.
        bool exhaustive = rep.Passed || rep.FailureKind == "TemporalLiveness";
        if (exhaustive)
            warnings.AddRange(coverage.Findings);
        else
            coverage = coverage with { Findings = [], VacuousInvariants = [] };
        rep = rep with { Coverage = coverage, Warnings = warnings, DerivedDomains = domains.DerivedDomains };

        bool strictVacuity = failOnVacuity
            || (verify.Bounds.TryGetValue(FailOnVacuityBound, out var fv) && fv.Count > 0 && ExprEvaluator.ToBool(fv[0]));
        if (strictVacuity && rep.Passed && coverage.VacuousInvariants.Count > 0)
        {
            rep = rep with
            {
                Passed = false,
                FailureKind = "Vacuity",
                ViolatedProperty = coverage.VacuousInvariants[0]
            };
        }
        return rep;
    }

}
