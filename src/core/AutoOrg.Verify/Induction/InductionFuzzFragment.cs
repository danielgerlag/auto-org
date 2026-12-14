using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// The fragment of `.aorg` that the differential soundness fuzzer for <see cref="InductiveInvariantProver"/>
/// (tests/AutoOrg.Tests/Fuzz/InductionFuzzer.cs) exercises: one keyed actor (optionally reentrant) whose handlers take
/// world and role-approval messages, with judges, tools, externs, table/utility decisions, `stash_until`,
/// `request_approval` and External emits, per-actor invariants, and at most one domain declaring only guarantees.
/// <para>
/// Proof certificates only let an unbounded (induction) proof count toward `strict_formal` when its obligation lies in
/// this fragment: outside it the prover's claims have no independent soundness check. The rule is structural and
/// spec-level; it never looks at example names or domain-specific content.
/// </para>
/// </summary>
public static class InductionFuzzFragment
{
    /// <summary>Why <paramref name="spec"/> lies outside the fuzz-validated fragment (empty when it is inside).</summary>
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec)
    {
        var reasons = new List<string>();
        if (spec.Actors.Count != 1)
            reasons.Add($"{spec.Actors.Count} actors (the fuzzer covers single-actor specs)");
        foreach (var actor in spec.Actors)
        {
            if (actor.KeyBy is null)
                reasons.Add($"actor {actor.Name} is a singleton (the fuzzer covers keyed actors)");
            if (actor.Handlers.Any(h => h.HandlerKind is "timer" or "reminder") || actor.Handlers.Any(h => UsesTicks(h.Body)))
                reasons.Add($"actor {actor.Name} uses timers or reminders");
            var agentSources = actor.Handlers
                .SelectMany(h => h.AllowedSources)
                .Where(src => src == "*" ? spec.Agents.Count > 0 : spec.Agents.Any(a => a.Name == src))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (agentSources.Count > 0)
                reasons.Add($"actor {actor.Name} accepts agent-emitted payloads (from {string.Join(", ", agentSources)})");
        }
        foreach (var d in spec.Decisions.Where(d => d.HitPolicy is "collect" or "protocol"))
            reasons.Add($"decision {d.Name} uses `{d.HitPolicy}`");
        if (spec.Domains.Count > 1)
            reasons.Add($"{spec.Domains.Count} domains (the fuzzer covers at most one)");
        foreach (var d in spec.Domains.Where(d => d.ContractList.Any(c => c.Kind == DomainContract.AssumeKind)))
            reasons.Add($"domain {d.Name} declares assumptions");
        return reasons;
    }

    /// <summary>Whether a proved obligation of <paramref name="spec"/> is covered by the differential fuzzer.</summary>
    public static bool Covers(OrgSpec spec, InductionObligation obligation, IReadOnlyList<string>? outsideReasons = null) =>
        obligation.Kind is "invariant" or "guarantee" && (outsideReasons ?? OutsideReasons(spec)).Count == 0;

    private static bool UsesTicks(IReadOnlyList<ActorStmt> stmts) => stmts.Any(s => s switch
    {
        ScheduleTimerStmt or CancelTimerStmt or ScheduleReminderStmt or CancelReminderStmt => true,
        IfStmt i => UsesTicks(i.ThenBranch) || UsesTicks(i.ElseBranch),
        _ => false
    });
}
