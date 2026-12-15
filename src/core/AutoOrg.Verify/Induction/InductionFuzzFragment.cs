using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// The fragment of `.aorg` that the differential soundness fuzzer for <see cref="InductiveInvariantProver"/>
/// (tests/AutoOrg.Tests/Fuzz/InductionFuzzer.cs) exercises, as an allow-list mirroring its generator: one or more
/// keyed or singleton actors (optionally reentrant), optional agents as senders, no enums, any number of `verify`
/// blocks and domains (including multi-domain assume/guarantee contracts), message handlers with non-overlapping
/// explicit senders (world senders, roles, actors, or agents) plus `timer` and `reminder` handlers, state of type
/// Int/Float/Double/Bool/Str/Set&lt;Str&gt;/Set&lt;Role&gt;, scalar message fields (including Double/Decimal/Int64),
/// first/unique/utility/collect/protocol decisions, and only these statements: `require`, assignment (and `+=`), `if`,
/// `decide`, `judge`, `extern`, `call`, `emit`, `stash_until`, `request_approval`, `schedule_timer`, `cancel_timer`,
/// `schedule_reminder`, `cancel_reminder`, `append`, `curate` and `escalate`.
/// <para>
/// Proof certificates only let an unbounded (induction) proof count toward `strict_formal` when the spec lies in this
/// fragment. This is a structural, spec-level coverage check, not evidence that a particular program was fuzzed.
/// Widen the generator and exercise proved claims on the runtime kernel before widening this list. Outbox-only
/// statements are covered for actor-state preservation, not the behavior of downstream services.
/// </para>
/// </summary>
public static class InductionFuzzFragment
{
    private static readonly HashSet<string> StateTypes = new(StringComparer.Ordinal) { "Int", "Float", "Double", "Bool", "Str", "Set<Str>", "Set<Role>" };
    private static readonly HashSet<string> MessageFieldTypes = new(StringComparer.Ordinal) { "Id", "Int", "Float", "Double", "Decimal", "Int64", "Bool", "Str", "Hash" };

    /// <summary>Why <paramref name="spec"/> lies outside the fuzz-validated fragment (empty when it is inside).</summary>
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec)
    {
        var reasons = new List<string>();
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            reasons.Add("conservation claims");
        if (spec.Actors.Count == 0)
            reasons.Add("0 actors (the fuzzer covers specs with at least one actor)");
        if (spec.Enums.Count > 0)
            reasons.Add("enums");
        if (spec.Verifications.Any(v => v.EffectList.Count > 0))
            reasons.Add("irreversible effect contracts");
        if (OrgModelChecker.CallsRuntimeFunction(spec, "effect_hash"))
            reasons.Add("effect_hash");
        foreach (var d in spec.Decisions.Where(d => d.HitPolicy is not ("first" or "unique" or "utility" or "collect" or "protocol")))
            reasons.Add($"decision {d.Name} uses `{d.HitPolicy}`");
        foreach (var m in spec.Messages)
            foreach (var f in m.Fields.Where(f => !MessageFieldTypes.Contains(f.TypeName)))
                reasons.Add($"message field {m.Name}.{f.Name} has type {f.TypeName}");

        foreach (var actor in spec.Actors)
        {
            foreach (var f in actor.StateFields.Where(f => !StateTypes.Contains(f.TypeName)))
                reasons.Add($"state field {actor.Name}.{f.Name} has type {f.TypeName}");
            foreach (var group in actor.Handlers.Where(h => h.HandlerKind == "message").GroupBy(h => h.MsgType))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var src in group.SelectMany(h => h.AllowedSources))
                    if (!seen.Add(src))
                        reasons.Add($"actor {actor.Name} has overlapping handlers for {group.Key} from {src}");
            }
            foreach (var h in actor.Handlers)
            {
                if (h.HandlerKind is not ("message" or "timer" or "reminder"))
                    reasons.Add($"actor {actor.Name} has a `{h.HandlerKind}` handler");
                if (h.HandlerKind == "message" && (h.AllowedSources.Count == 0 || h.AllowedSources.Contains("*")))
                    reasons.Add($"{actor.Name}.on {h.MsgType} accepts messages from {string.Join("|", h.AllowedSources)} (wildcard/empty sources are not fuzzed)");
                foreach (var stmt in UnsupportedStatements(h.Body))
                    reasons.Add($"{actor.Name}.on {h.MsgType} uses {stmt}");
            }
        }
        return reasons.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Whether a proved obligation of <paramref name="spec"/> is covered by the differential fuzzer.</summary>
    public static bool Covers(OrgSpec spec, InductionObligation obligation, IReadOnlyList<string>? outsideReasons = null) =>
        obligation.Kind is "invariant" or "guarantee" or "assumption" && (outsideReasons ?? OutsideReasons(spec)).Count == 0;

    private static IEnumerable<string> UnsupportedStatements(IReadOnlyList<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt or AssignStmt or LetDecideStmt or LetJudgeStmt or LetExternStmt or LetCallStmt
                    or EmitStmt or StashUntilStmt or RequestApprovalStmt or AppendMemoryStmt or CurateMemoryStmt or EscalateStmt
                    or ScheduleTimerStmt or CancelTimerStmt or ScheduleReminderStmt or CancelReminderStmt:
                    break;
                case IfStmt i:
                    foreach (var inner in UnsupportedStatements(i.ThenBranch).Concat(UnsupportedStatements(i.ElseBranch)))
                        yield return inner;
                    break;
                default:
                    yield return $"`{s.GetType().Name.Replace("Stmt", "", StringComparison.Ordinal)}` statements";
                    break;
            }
        }
    }
}
