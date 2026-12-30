using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Cli;

/// <summary>Evidence gathered while `aorg verify` runs, so the assurance matrix can be built on every exit path.</summary>
internal sealed class AssuranceEvidence
{
    public OrgSpec? Spec { get; set; }
    public bool BoundedRan { get; set; }
    public bool MatrixPrinted { get; set; }
    public List<ProofPropertyResult> Bounded { get; } = [];
    public InductionReport? Induction { get; set; }
    public ProofCertificate? Certificate { get; set; }
    /// <summary>Fragment exclusions of one obligation's cone of influence, when the verifier can compute them.</summary>
    public Func<InductionObligation, IReadOnlyList<string>?>? ObligationReasons { get; set; }

    public void AddModel(VerifyDecl verify, VerificationReport report)
    {
        BoundedRan = true;
        if (report.Coverage is not null) Bounded.AddRange(ProofCertifier.BoundedResults(verify, report));
    }

    public IReadOnlyList<AssuranceRow> Rows()
    {
        if (Spec is null) return [];
        if (Certificate is not null) return AssuranceMatrix.FromCertificate(Spec, Certificate);
        var unbounded = Induction is null ? [] : AssuranceMatrix.InductionResults(Induction);
        return AssuranceMatrix.Build(Spec, Bounded.Concat(unbounded),
            new AssuranceRun(BoundedRan, Induction?.SolverAvailable == true, Induction?.OutsideFragmentReasons)
            {
                PropertyFragmentReasons = Induction is null ? null : AssuranceMatrix.PropertyReasons(Induction, ObligationReasons)
            });
    }
}

internal static class AssuranceReport
{
    public static void Model(TextWriter output, VerifyDecl verify, VerificationReport report, bool showDomains = false)
    {
        Bounds(output, ProofCertifier.DescribeBounds(verify, report), live: true);
        var properties = ProofCertifier.BoundedResults(verify, report).ToList();
        foreach (var property in properties)
            Property(output, property, exhaustive: report.ExploredAllStates && property.Result != ProofPropertyResults.Skipped);
        if (!showDomains && report.DerivedDomains?.Count > 0)
            output.WriteLine("  Use `aorg verify --show-domains` for the explored value domains.");
        if (verify.ConservationClaims.Count > 0)
            output.WriteLine($"  {verify.Name}: conservation is checked separately by induction, not BFS.");
        else if (properties.Count == 0)
            output.WriteLine($"  {verify.Name}: no properties checked; add a property to the verify block.");
        if (report.FailureKind == "StateLimitExceeded")
            output.WriteLine("  Exploration incomplete; raise MaxStates or reduce the model and rerun.");
        if (report.FailureKind == "MailboxLimitExceeded")
            output.WriteLine("  Check the mailbox overflow trace and MaxMailboxes; exploration stopped early.");
    }

    public static void Certificate(TextWriter output, OrgSpec spec, ProofCertificate cert, bool modelsReported = false)
    {
        if (spec.Assurance is { } policy)
        {
            output.WriteLine($"  [ASSURANCE] {policy.Name}: strict_formal plus declared requirements");
            if (policy.MutationScore is int minimum)
            {
                var m = cert.Mutation;
                string score = m?.Score is double percent ? $"{percent}%" : "N/A";
                output.WriteLine($"  [MUTATION] Test strength, not proof: {score} (required >= {minimum}%)" +
                    (m is null ? "; missing evidence" : $"; {m.Killed}/{m.Total} killed, {m.Survived} survived, {m.Inconclusive} inconclusive, {m.Unsupported} unsupported."));
            }
        }
        var coverage = cert.Coverage;
        var engines = cert.Engines ?? [];
        var properties = cert.Properties ?? [];
        var invariants = properties.Count(p => p.Kind == "invariant" && !p.IsUnbounded);
        var validated = properties.Count(p => p.Kind == "inductive_invariant" && p.IsValidatedUnboundedProof);
        if (cert.Tier == ProofTiers.StrictFormal && invariants > 0 && validated < invariants)
        {
            var scope = validated == 0 ? "FINITE ONLY" : "PARTIAL UNBOUNDED SAFETY";
            output.WriteLine($"  [SCOPE] {scope}: {validated}/{invariants} invariant(s) have fuzz-validated unbounded proofs. " +
                "Use `require unbounded safety` in assurance to require all of them.");
        }
        output.WriteLine($"  Coverage: {coverage.PropertiesProved}/{coverage.PropertiesChecked} bounded properties proved, " +
            $"{coverage.ExploredStates} states, {coverage.TransitionsExplored} transitions, " +
            $"{coverage.DecisionsProved}/{coverage.DecisionsTotal} decision table(s) universally proved, {coverage.DecisionsSkipped} skipped decision(s).");
        if (coverage.PropertiesChecked == 0 && !properties.Any(p => p.Kind == "conservation"))
            output.WriteLine("  No bounded properties checked; add a verify block with an invariant, temporal or effect property.");
        if (!modelsReported)
        {
            foreach (var handler in coverage.UnreachableHandlers ?? [])
                output.WriteLine($"  Unexercised: {handler}; check world inputs and bounds.");
            foreach (var bounds in cert.Bounds ?? []) Bounds(output, bounds, live: false);
        }
        DeclaredAssumptions(output, spec);
        foreach (var engine in engines)
        {
            if (engine.Name is "bfs" or "decision-interval") continue;
            var state = !engine.Completed ? "UNAVAILABLE / not completed" : engine.Passed ? "completed" : "failed";
            output.WriteLine($"  {engine.Name}: {state}. {engine.Detail}");
            if (engine.Name == "induction")
            {
                if (!engine.Completed) Unavailable(output, spec);
                else InductionAssumptions(output);
                foreach (var reason in engine.BoundedOnly ?? []) output.WriteLine($"  [BOUNDED] {reason}");
            }
        }
        if (!engines.Any(e => e.Name == "induction") && !properties.Any(p => p.IsUnbounded))
            output.WriteLine("  No unbounded results recorded. Run `aorg prove` for induction.");
        foreach (var property in properties.Where(p => !modelsReported || p.IsUnbounded || p.Kind == "decision"))
            Property(output, property, cert.Exhaustive && engines.Any(e =>
                e.Name == property.Engine && e.Completed && e.Passed && e.Exhaustive));
        if (cert.Tier == ProofTiers.StrictFormal)
        {
            var eligible = properties.Where(p => p.IsValidatedUnboundedProof).ToList();
            var rescued = eligible.Where(p => p.Kind == "inductive_invariant" && coverage.VacuousProperties?.Contains($"{p.Verify}.{p.Name}") == true);
            output.WriteLine("  strict_formal: exhaustive finite verification; not a claim that all properties hold unboundedly." +
                (properties.Any(p => p.IsUnbounded) ? $" Fuzz-validated unbounded results: {eligible.Count}." : ""));
            foreach (var p in rescued)
                output.WriteLine($"  {p.Verify}.{p.Name}: fuzz-validated induction discharges bounded vacuity for strict_formal.");
        }
    }

    private static void Bounds(TextWriter output, ProofBoundsRecord b, bool live)
    {
        var declared = b.Bounds.Where(kv => b.EffectiveLimits?.ContainsKey(kv.Key) != true && kv.Key != ValueDomains.AutoDomainsBound)
            .Select(kv => $"{kv.Key}={{{string.Join(",", kv.Value)}}}");
        output.WriteLine($"  [BOUNDS] {b.Verify}: AutoDomains={b.AutoDomains} {string.Join(" ", declared)}");
        if (b.RefinedBounds is { Count: > 0 } refined)
            output.WriteLine($"  [REFINE] {b.Verify}: {string.Join(" ", refined.Select(kv => $"{kv.Key}={{{string.Join(",", kv.Value)}}}"))} (added by --refine-domains)");
        if (b.EffectiveLimits is { } limits)
            output.WriteLine($"  [LIMITS] {string.Join(" ", limits.Select(kv => $"{kv.Key}={kv.Value}"))}");
        var inputs = b.Assumptions?.WorldInputs ?? b.ExternalEmits;
        output.WriteLine($"  [ASSUME] world inputs: {(inputs.Count == 0 ? "none" : string.Join(", ", inputs))}");
        if (b.Assumptions is { } model)
        {
            output.WriteLine($"  [ASSUME] delivery: {model.Delivery}");
            output.WriteLine($"  [ASSUME] scheduling: {model.Fairness}");
        }
        else output.WriteLine("  [ASSUME] delivery and fairness not recorded in this certificate.");
        if (live) return;
        foreach (var (name, count) in b.EffectTriggers ?? new Dictionary<string, int>())
            output.WriteLine($"  [EFFECT] {b.Verify}.{name}: bounded triggers={count}");
        foreach (var operation in b.UnprotectedOperations ?? [])
            output.WriteLine($"  [EFFECT] {b.Verify}: unprotected irreversible operation: {operation}");
        if (b.ActorKeyCounts is { Count: > 0 } keys)
            output.WriteLine($"  Actor keys: {string.Join(", ", keys.Select(kv => $"{kv.Key}={kv.Value}"))}");
        if (b.DerivedDomains is { } domains)
            foreach (var (name, values) in domains)
                output.WriteLine($"  [DOMAIN] {name} = {values}");
        foreach (var limit in b.LimitsHit ?? [])
            output.WriteLine($"  Limit reached: {limit}; increase the bound to explore beyond it.");
        foreach (var approx in b.DomainApproximations ?? [])
        {
            var text = approx.TrimEnd();
            var sep = text.EndsWith('.') ? " " : ". ";
            var reminder = text.Contains("--refine-domains", StringComparison.Ordinal)
                ? (text.Contains("aorg prove", StringComparison.Ordinal) ? "" : $"{sep}Run `aorg prove` for unbounded verification.")
                : $"{sep}Use explicit `bounds`, `--refine-domains`, or `aorg prove`.";
            output.WriteLine($"  Domain approximation: {text}{reminder}");
        }
        foreach (var reduction in b.Reductions ?? []) output.WriteLine($"  [REDUCE] {reduction}");
    }

    internal static void Property(TextWriter output, ProofPropertyResult p, bool exhaustive)
    {
        var name = string.IsNullOrEmpty(p.Verify) ? p.Name : $"{p.Verify}.{p.Name}";
        var scope = p switch
        {
            { Kind: "ranked_response", Ranking: { } rank } =>
                $"conditional on reliable per-key fair_delivery {rank.FairDelivery}, decreases {rank.Field}",
            { Kind: "conservation" } => "conditional on fresh state, enforced ingress and reliable logical delivery",
            _ => p.IsUnbounded ? "unbounded" : exhaustive ? "exhaustive finite" : "bounded"
        };
        var outcome = p.Result.ToUpperInvariant();
        if (p.IsUnbounded && p.Result == ProofPropertyResults.Proved)
            outcome += Fragment(p.FuzzValidated);
        else if (p.Result == ProofPropertyResults.Vacuous && p.Detail is null)
            outcome += " (not exercised; check the trigger, inputs and bounds)";
        else if (p.Result == ProofPropertyResults.Skipped && p.Kind == "decision")
            outcome = "SKIPPED (bounded only)";
        else if (p.Result == ProofPropertyResults.Skipped && !p.IsUnbounded)
            outcome = "INCONCLUSIVE (run stopped before a verdict)";
        else if (p.Result == ProofPropertyResults.Violated)
            outcome += " (inspect the counterexample)";
        InductionStatus? status = Enum.TryParse<InductionStatus>(p.InductionStatus, out var parsed) ? parsed : null;
        if (status.HasValue && p.Result == ProofPropertyResults.Skipped)
            outcome += $" ({Label(status.Value)})";
        var method = p.Kind == "decision" ? p.Engine : $"{p.Kind}, {p.Engine}, {scope}";
        output.WriteLine($"  [PROPERTY] {name} ({method}): {outcome}" +
            (p.Detail is null ? "" : $" — {p.Detail}"));
        if (p.TriggerCount is int count)
            output.WriteLine($"  [TRIGGER] {name}: {count} distinct {(p.Kind == "response" ? "actor keys" : "matching tuples")}");
        if (p.Result == ProofPropertyResults.Skipped && p.IsUnbounded)
            output.WriteLine($"    {NextAction(status, p.Kind)}");
    }

    public static string Fragment(bool? validated) => validated switch
    {
        true => " (fuzz-validated fragment)",
        false => " (outside the fuzz-validated fragment; does not count toward strict_formal)",
        null => " (fragment coverage not recorded; does not count toward strict_formal)"
    };

    public static string Label(InductionStatus status) => status switch
    {
        InductionStatus.NotInductive => "NOT INDUCTIVE",
        InductionStatus.LocallyReachable => "LOCALLY REACHABLE",
        InductionStatus.ProvedWithLemmas => "PROVED (with lemmas)",
        _ => status.ToString().ToUpperInvariant()
    };

    public static string NextAction(InductionStatus? status, string kind) =>
        status is InductionStatus.Unavailable or null ? AssuranceAdvice.ForStatus(null, kind) : AssuranceAdvice.ForStatus(status.ToString(), kind);

    private const int LevelWidth = 23;

    /// <summary>Prints the assurance matrix: one line per declared property, plus the main reason and fix when it is not the strongest level.</summary>
    public static void Matrix(TextWriter output, IReadOnlyList<AssuranceRow> rows, CliTheme t)
    {
        if (rows.Count == 0) return;
        output.WriteLine($"{t.Cyan("[MATRIX]")}   Assurance by declared property:");
        foreach (var row in rows)
        {
            var label = AssuranceLevels.Label(row.Level).PadRight(LevelWidth);
            var level = row.Level switch
            {
                AssuranceLevels.UnboundedValidated => t.Pass(label),
                AssuranceLevels.UnboundedNotCounted or AssuranceLevels.BoundedExhaustive => t.Cyan(label),
                AssuranceLevels.Violated => t.Fail(label),
                _ => t.Warn(label)
            };
            var conditional = row.Assumptions.FirstOrDefault(a => a.StartsWith("reliable", StringComparison.Ordinal) || a.StartsWith("fresh", StringComparison.Ordinal));
            output.WriteLine($"  {level} {row.Property}{(conditional is null ? "" : t.Dim($" (assumes {conditional})"))}");
            var pad = new string(' ', LevelWidth + 3);
            if (row.Reason is not null && row.ReasonKind != "not-run")
                output.WriteLine($"{pad}{t.Dim($"↳ {row.Reason}{(row.OtherReasons > 0 ? $" (+{row.OtherReasons} more)" : "")}. Fix: {row.Fix}")}");
            if (row.Hint is not null)
                output.WriteLine($"{pad}{t.Dim($"↳ {row.Hint}")}");
        }
        foreach (var group in rows.Where(r => r.ReasonKind == "not-run").GroupBy(r => (r.Reason, r.Fix)))
            output.WriteLine(t.Dim($"  {group.Count()} propert{(group.Count() == 1 ? "y" : "ies")}: {group.Key.Reason}. Fix: {group.Key.Fix}"));
    }

    public static string MatrixJson(object payload) => System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    });

    public static void Unavailable(TextWriter output, OrgSpec spec)
    {
        foreach (var v in spec.Verifications)
        {
            foreach (var name in v.Invariants.Select(i => i.Name).Concat(v.EffectList.Select(e => e.Name))
                         .Concat(v.ConservationClaims.Select(c => c.Name)))
                output.WriteLine($"  {v.Name}.{name}: no unbounded result (solver unavailable).");
            foreach (var r in v.Responses ?? [])
                if (r.Ranking is not null)
                    output.WriteLine($"  {v.Name}.{r.Name}: no unbounded result (solver unavailable).");
        }
        foreach (var d in spec.Domains)
            foreach (var c in d.ContractList)
                output.WriteLine($"  {d.Name}.{c.Name}: no unbounded result (solver unavailable).");
        output.WriteLine("  Configure AORG_SMT_SOLVER with Z3 or cvc5, then rerun `aorg prove`.");
    }

    public static void InductionAssumptions(TextWriter output)
    {
        output.WriteLine("  [ASSUME] Per-actor induction over all keys, typed payloads and interleavings; judge answers are present, extern results respect ensures.");
    }

    public static void DeclaredAssumptions(TextWriter output, OrgSpec spec)
    {
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            output.WriteLine("  [ASSUME] Conservation: fresh keys, empty initial transit, enforced ingress, no logical transport loss, fabrication or duplicate delivery.");
        foreach (var v in spec.Verifications)
            foreach (var r in v.Responses ?? [])
                if (r.Ranking is { } rank)
                    output.WriteLine($"  [ASSUME] {v.Name}.{r.Name} ranking only: reliable, weakly fair delivery of fresh {rank.FairDelivery} self-messages per key.");
        foreach (var fn in spec.ExternFunctions)
            if (fn.Ensures is { } ensures)
                output.WriteLine($"  [ASSUME] {fn.Name} ensures {AorgSyntax.Print(ensures)}");
        foreach (var domain in spec.Domains)
        {
            foreach (var assumption in domain.Assumes.Where(a => !domain.ContractList.Any(c => c.Kind == DomainContract.AssumeKind && c.Name == a)))
                output.WriteLine($"  [ASSUME] {domain.Name} declares {assumption}");
            foreach (var c in domain.ContractList.Where(c => c.Kind == DomainContract.AssumeKind))
                output.WriteLine($"  [ASSUME] {domain.Name}.{c.Name} declares {c.QuantifierVar}: {c.MsgType} where {AorgSyntax.Print(c.Predicate)}");
        }
    }
}
