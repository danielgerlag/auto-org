namespace AutoOrg.Core;

/// <summary>Additional requirements on one strict certificate. Derive obligations from the executing IR.</summary>
public static class AssurancePolicy
{
    public const string ConservationUnsupported = "Assurance requires strict_formal. Conservation is outside the fuzz-validated fragment; use `aorg prove` for separate conditional evidence.";
    public const string KeyRelationsUnsupported = "Assurance requires strict_formal. Same-key relational invariants have no bounded evidence and are outside the fuzz-validated fragment; use `aorg prove` for separate evidence.";

    public static IReadOnlyList<string> Blockers(OrgSpec spec, ProofCertificate cert)
    {
        if (spec.Assurance is not { } policy) return [];
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0)) return [ConservationUnsupported];
        if (spec.Verifications.Any(v => v.KeyRelationClaims.Count > 0)) return [KeyRelationsUnsupported];
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(policy.Name) || policy.MutationScore is < 0 or > 100 ||
            !(policy.UnboundedSafety || policy.VerifiedLiveness || policy.ProtectedIrreversibleEffects ||
              policy.NoVacuity || policy.MutationScore.HasValue))
            errors.Add("invalid assurance declaration; specify at least one requirement and a percentage in 0..100");

        if (cert.Coverage is not { VacuousProperties: not null } coverage ||
            cert.Properties is null || cert.Engines is null || cert.Bounds is null ||
            cert.Properties.Any(p => p is null) || cert.Bounds.Any(b => b is null) || cert.Engines.Any(e => e is null))
            return ["missing assurance evidence; rebuild the certificate"];

        var blocks = spec.Verifications;
        var bounds = cert.Bounds.ToLookup(b => b.Verify);
        var bounded = cert.Properties.Where(p => !p.IsUnbounded && p.Kind != "decision").ToList();
        var results = bounded.ToLookup(p => (p.Verify, p.Kind, p.Name));
        var induction = cert.Properties.Where(p => p.Kind == "inductive_invariant").ToLookup(p => (p.Verify, p.Name));
        IReadOnlyList<string> OutsideFragment(string kind, string verify, string name) =>
            InductionFragment.Roots(spec, kind, verify, name) is { } roots
                ? InductionFragment.OutsideReasons(spec, roots)
                : [$"{kind} {verify}.{name} names no declaration"];
        bool ranInduction = cert.Engines.Any(e => e is { Name: "induction", Completed: true, Passed: true });
        var unbounded = new HashSet<(string Verify, string Kind, string Name)>();
        if (cert.Engines.Select(e => e.Name).Distinct().Count() != cert.Engines.Count)
            errors.Add("duplicate verification engine results");
        foreach (var p in cert.Properties.Where(p => p.IsUnbounded))
        {
            var subject = $"{p.Verify}.{p.Name}";
            if (!unbounded.Add((p.Verify, p.Kind, p.Name)) || p.Kind != "ranked_response" && p.Ranking is not null)
                errors.Add($"{subject}: duplicate or inconsistent unbounded {p.Kind} evidence");
            if (!ranInduction || p.Engine != "induction" || p.Result != ProofPropertyResults.Proved ||
                p.InductionStatus is not ("Proved" or "ProvedWithLemmas"))
                errors.Add($"{subject}: {p.Kind} {p.Result}; resolve the incomplete induction obligation before certification");
            if (p.FuzzValidated == true && OutsideFragment(p.Kind, p.Verify, p.Name) is { Count: > 0 } outsideFragment)
                errors.Add($"{subject}: outside fuzz-validated induction: {string.Join("; ", outsideFragment)}");
            bool supported = p.Kind switch
            {
                "inductive_invariant" => results[(p.Verify, "invariant", p.Name)].Any() && induction[(p.Verify, p.Name)].Count() == 1,
                "ranked_response" => p.FuzzValidated == false && p.InductionStatus == "Proved" &&
                    p.Ranking is not null && blocks.Any(v => v.Name == p.Verify &&
                        (v.Responses ?? []).Any(r => r.Name == p.Name && r.WithinSteps is null && r.Ranking == p.Ranking &&
                            RankedResponseFragment.UnsupportedReason(spec, r, p.Ranking) is null)),
                "effect" => p.FuzzValidated is true or false && blocks.Any(v => v.Name == p.Verify &&
                    v.EffectList.Any(e => e.Name == p.Name && !AorgSyntax.ContainsApproval(e.Predicate))),
                "assumption" or "guarantee" => p.Verify == "" && DeclaresContract(spec, p),
                _ => false
            };
            if (!supported) errors.Add($"{subject}: unsupported unbounded {p.Kind} claim" +
                (p.Kind == "effect" ? "; approval history is bounded only" : ""));
        }
        if (!cert.Engines.Any(e => e is { Name: "bfs", Completed: true, Passed: true, Exhaustive: true }))
            errors.Add("missing exhaustive BFS run; rerun verification");
        if (blocks.Select(v => v.Name).Distinct().Count() != blocks.Count)
            errors.Add("ambiguous verify names; give each verify block a unique name");
        if (policy.UnboundedSafety && !blocks.Any(v => v.Invariants.Count > 0))
            errors.Add("unbounded safety requires at least one invariant");
        if (policy.VerifiedLiveness && !blocks.Any(v => v.Temporals.Count > 0 || v.Responses is { Count: > 0 }))
            errors.Add("verified liveness requires an eventually goal or a recurring response; precedence checks ordering only");
        if (policy.NoVacuity && coverage.VacuousProperties.Count > 0)
            errors.Add($"no_vacuity: exercise {string.Join(", ", coverage.VacuousProperties)}; check world inputs and bounds");

        int expected = 0;
        foreach (var v in blocks)
        {
            if (bounds[v.Name].ToArray() is not [var block])
            {
                errors.Add($"{v.Name}: missing or duplicate bounds evidence");
                continue;
            }
            foreach (var invariant in v.Invariants.Where(i => i.TargetCollection == "__global__"))
                if (policy.UnboundedSafety || induction.Contains((v.Name, invariant.Name)))
                    errors.Add($"{v.Name}.{invariant.Name}: global invariants are bounded only; induction requires an actor target");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (kind, name) in v.BoundedClaims())
            {
                expected++;
                var subject = $"{v.Name}.{name}";
                if (!names.Add(name)) errors.Add($"{subject}: ambiguous property name; give each property a unique name");
                bool validated = kind == "invariant" && ranInduction && OutsideFragment(kind, v.Name, name).Count == 0 &&
                    induction[(v.Name, name)].ToArray() is [{ Engine: "induction", IsValidatedUnboundedProof: true,
                        InductionStatus: "Proved" or "ProvedWithLemmas" }];
                if (kind == "invariant" && policy.UnboundedSafety && !validated)
                    errors.Add($"{subject}: unbounded safety needs fuzz-validated induction; run `aorg prove` and check solver and fragment diagnostics");
                if (results[(v.Name, kind, name)].ToArray() is not [{ Engine: "bfs", Scope: null or ProofScopes.Bounded } p])
                {
                    errors.Add($"{subject}: missing or ambiguous bounded {kind} evidence; rebuild the certificate");
                    continue;
                }
                bool vacuous = p.Result == ProofPropertyResults.Vacuous;
                if (vacuous != coverage.VacuousProperties.Contains(subject))
                    errors.Add($"{subject}: inconsistent vacuity evidence");
                if (p.Result != ProofPropertyResults.Proved && !(vacuous && validated && !policy.NoVacuity))
                    errors.Add($"{subject}: {kind} {p.Result}; exercise the property and complete verification");
                if (kind == "temporal" && p.HoldsInitially != false)
                    errors.Add($"{subject}: need evidence that the eventually goal starts false");
                if (kind == "effect" && (p.Scope != ProofScopes.Bounded || !(block.EffectTriggers?.GetValueOrDefault(name) > 0)))
                    errors.Add($"{subject}: missing bounded effect triggers; exercise the committed call and its antecedent");
            }
            if (policy.ProtectedIrreversibleEffects)
            {
                var uncovered = Operations(spec).Where(op => !v.EffectList.Any(e => (e.ToolName, e.OpName) == op))
                    .Select(op => $"{op.Tool}.{op.Op}");
                if (block.UnprotectedOperations is null || !uncovered.ToHashSet().SetEquals(block.UnprotectedOperations))
                    errors.Add($"{v.Name}: missing or inconsistent unprotected operation evidence; rebuild the certificate");
            }
        }
        if (coverage.VerifyBlocks != blocks.Count || cert.Bounds.Count != blocks.Count || expected == 0 ||
            coverage.PropertiesChecked != expected || bounded.Count != expected ||
            coverage.PropertiesProved != bounded.Count(p => p.Result == ProofPropertyResults.Proved) ||
            !coverage.VacuousProperties.ToHashSet().SetEquals(bounded.Where(p => p.Result == ProofPropertyResults.Vacuous)
                .Select(p => $"{p.Verify}.{p.Name}")))
            errors.Add("incomplete or inconsistent property coverage; check all verify blocks and rebuild");
        if (policy.ProtectedIrreversibleEffects) CheckOperations(spec, errors);
        if (policy.MutationScore is int minimum)
        {
            var m = cert.Mutation;
            if (m is not { Complete: true, FullScope: true, Total: > 0, Killed: >= 0, Survived: >= 0,
                    Inconclusive: 0, Unsupported: 0, Score: not null } ||
                (long)m.Killed + m.Survived != m.Total || m.Score != Math.Round(100.0 * m.Killed / m.Total, 1))
                errors.Add("mutation_score requires a complete, unfiltered, nonempty run; inspect `aorg mutate` for unsupported or inconclusive mutations");
            else if (100L * m.Killed < (long)minimum * m.Total)
                errors.Add($"mutation_score {m.Score}% ({m.Killed}/{m.Total} killed) below {minimum}% by exact counts; inspect survivors with `aorg mutate`");
        }
        return errors;
    }

    private static bool DeclaresContract(OrgSpec spec, ProofPropertyResult proof)
    {
        var kind = proof.Kind == "assumption" ? DomainContract.AssumeKind : DomainContract.GuaranteeKind;
        return spec.Domains.Any(d => d.ContractList.Any(c => c.Kind == kind && $"{d.Name}.{c.Name}" == proof.Name) ||
            kind == DomainContract.AssumeKind && d.Assumes.Any(tag => $"{d.Name}.{tag}" == proof.Name &&
                spec.Domains.Any(peer => peer.Name != d.Name && peer.ContractList.Any(c =>
                    c.Kind == DomainContract.GuaranteeKind && c.Name == tag))));
    }

    private static IEnumerable<(string Tool, string Op)> Operations(OrgSpec spec) =>
        from tool in spec.Tools where tool.Effect == EffectKind.ExternalIrreversible
        from op in tool.OpDecls select (tool.Name, op.Name);

    private static void CheckOperations(OrgSpec spec, List<string> errors)
    {
        var operations = Operations(spec).ToHashSet();
        if (operations.Count == 0) errors.Add("protected irreversible_effects requires an external_irreversible operation");
        var effects = spec.Verifications.SelectMany(v => v.EffectList).ToList();
        foreach (var (tool, op) in operations)
        {
            if (!effects.Any(e => e.ToolName == tool && e.OpName == op))
                errors.Add($"unprotected irreversible operation {tool}.{op}; add and exercise a matching effect contract");
            foreach (var agent in spec.Agents.Where(a => a.Tools.Any(t => t.ToolName == tool &&
                         (t.AllowedOps is not { Count: > 0 } || t.AllowedOps.Contains(op)))))
                errors.Add($"{agent.Name}: interpose an actor before granting irreversible {tool}.{op}");
        }
        foreach (var actor in spec.Actors)
        foreach (var call in actor.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<LetCallStmt>())
            if (operations.Contains((call.ToolName, call.OpName)) &&
                !effects.Any(e => e.ActorName == actor.Name && e.ToolName == call.ToolName && e.OpName == call.OpName))
                errors.Add($"{actor.Name}: unprotected call to {call.ToolName}.{call.OpName}; add an effect from this actor");
    }
}
