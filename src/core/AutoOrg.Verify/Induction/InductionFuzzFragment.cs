using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// The fragment of `.aorg` that the differential soundness fuzzer for <see cref="InductiveInvariantProver"/>
/// (tests/AutoOrg.Tests/Fuzz/InductionFuzzer.cs) exercises, as an allow-list mirroring its generator: one keyed actor
/// (optionally reentrant), no agents or enums, at most one `verify` block and one domain (guarantees only), message
/// handlers that each accept one message type from one world sender or role, state of type Int/Float/Double/Bool/Str/Set&lt;Str&gt;,
/// scalar message fields (including Double/Decimal/Int64), table/utility decisions, and only these statements: `require`,
/// assignment (and `+=`), `if`, `decide`, `judge`, `extern`, `call`, `emit ... -&gt; External`, `stash_until` and `request_approval`.
/// <para>
/// Proof certificates only let an unbounded (induction) proof count toward `strict_formal` when the spec lies in this
/// fragment: outside it the prover's claims have no independent soundness check. The rule is structural and spec-level;
/// it never looks at example names or domain-specific content. A test asserts every generated fuzz spec is inside it,
/// so widening the generator is the way to widen the fragment.
/// </para>
/// </summary>
public static class InductionFuzzFragment
{
    private static readonly HashSet<string> StateTypes = new(StringComparer.Ordinal) { "Int", "Float", "Double", "Bool", "Str", "Set<Str>" };
    private static readonly HashSet<string> MessageFieldTypes = new(StringComparer.Ordinal) { "Id", "Int", "Float", "Double", "Decimal", "Int64", "Bool", "Str", "Hash" };

    /// <summary>Why <paramref name="spec"/> lies outside the fuzz-validated fragment (empty when it is inside).</summary>
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec)
    {
        var reasons = new List<string>();
        if (spec.Actors.Count != 1)
            reasons.Add($"{spec.Actors.Count} actors (the fuzzer covers single-actor specs)");
        if (spec.Agents.Count > 0)
            reasons.Add("agents (agent-emitted payloads are not fuzzed)");
        if (spec.Enums.Count > 0)
            reasons.Add("enums");
        if (spec.Verifications.Count > 1)
            reasons.Add($"{spec.Verifications.Count} verify blocks (the fuzzer covers one)");
        if (spec.Domains.Count > 1)
            reasons.Add($"{spec.Domains.Count} domains (the fuzzer covers at most one)");
        foreach (var d in spec.Domains.Where(d => d.ContractList.Any(c => c.Kind == DomainContract.AssumeKind)))
            reasons.Add($"domain {d.Name} declares assumptions");
        foreach (var d in spec.Decisions.Where(d => d.HitPolicy is not ("first" or "unique" or "utility")))
            reasons.Add($"decision {d.Name} uses `{d.HitPolicy}`");
        foreach (var m in spec.Messages)
            foreach (var f in m.Fields.Where(f => !MessageFieldTypes.Contains(f.TypeName)))
                reasons.Add($"message field {m.Name}.{f.Name} has type {f.TypeName}");

        var internalNames = spec.Actors.Select(a => a.Name).Concat(spec.Agents.Select(a => a.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var actor in spec.Actors)
        {
            if (actor.KeyBy is null)
                reasons.Add($"actor {actor.Name} is a singleton (the fuzzer covers keyed actors)");
            foreach (var f in actor.StateFields.Where(f => !StateTypes.Contains(f.TypeName)))
                reasons.Add($"state field {actor.Name}.{f.Name} has type {f.TypeName}");
            foreach (var group in actor.Handlers.GroupBy(h => h.MsgType).Where(g => g.Count() > 1))
                reasons.Add($"actor {actor.Name} has {group.Count()} handlers for {group.Key}");
            foreach (var h in actor.Handlers)
            {
                if (h.HandlerKind is "timer" or "reminder")
                    reasons.Add($"actor {actor.Name} has a {h.HandlerKind} handler");
                if (h.AllowedSources.Count != 1 || h.AllowedSources[0] == "*" || internalNames.Contains(h.AllowedSources[0]))
                    reasons.Add($"{actor.Name}.on {h.MsgType} accepts messages from {string.Join("|", h.AllowedSources)} (the fuzzer covers one world sender or role)");
                foreach (var stmt in UnsupportedStatements(h.Body))
                    reasons.Add($"{actor.Name}.on {h.MsgType} uses {stmt}");
            }
        }
        return reasons.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Whether a proved obligation of <paramref name="spec"/> is covered by the differential fuzzer.</summary>
    public static bool Covers(OrgSpec spec, InductionObligation obligation, IReadOnlyList<string>? outsideReasons = null) =>
        obligation.Kind is "invariant" or "guarantee" && (outsideReasons ?? OutsideReasons(spec)).Count == 0;

    private static IEnumerable<string> UnsupportedStatements(IReadOnlyList<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt or AssignStmt or LetDecideStmt or LetJudgeStmt or LetExternStmt or LetCallStmt
                    or StashUntilStmt or RequestApprovalStmt:
                    break;
                case EmitStmt em when em.Targets.All(t => t == "External"):
                    break;
                case EmitStmt em:
                    yield return $"emit {em.MsgType} -> {string.Join(", ", em.Targets)} (the fuzzer only emits to External)";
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
