using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Verify;

public sealed record ProofCertificationResult(ProofCertificate? Certificate, IReadOnlyList<string> Failures)
{
    public bool Passed => Certificate is not null && Failures.Count == 0;
    public (VerifyDecl Verify, VerificationReport Report)? FailedModel { get; init; }
    public InductionReport? FailedInduction { get; init; }
    public ProofCertificate? RejectedEvidence { get; init; }
    public MutationReport? Mutations { get; init; }
    /// <summary>Domain refinements the BFS evidence actually used, by verify block (see <see cref="DomainRefiner"/>).</summary>
    public IReadOnlyDictionary<string, DomainRefinement> AppliedRefinements { get; init; } = new Dictionary<string, DomainRefinement>();
}

/// <summary>
/// Runs the verification pipeline (static checks, decision interval proofs, compositional checks, exhaustive BFS model
/// checking, and an optional extra backend) and mints a <see cref="ProofCertificate"/>. The tier is derived only from
/// <see cref="ProofCertificate.StrictFormalBlockers"/>: `strict_formal` requires every verify block to be explored
/// exhaustively, at least one property, no vacuous property, zero skipped decisions, and every requested engine to have
/// actually run. The BFS coverage report feeds the certificate: vacuous properties (per-property result `vacuous`),
/// handlers never exercised, scope limits hit, reductions applied, and the derived value domains.
/// The `induction` backend (`aorg prove`) adds unbounded per-obligation results; see <see cref="InductionFuzzFragment"/>
/// for when they count toward `strict_formal`.
/// </summary>
public static class ProofCertifier
{
    public static IReadOnlyList<string> Backends { get; } = ["bfs", "tlc", "apalache", "z3", "induction"];

    public static ProofVerifierBuild VerifierBuild { get; } = ComputeVerifierBuild();

    public static ProofCertificationResult Certify(OrgSpec spec, string backend = "bfs", string? emitDir = null,
        Action<string>? progress = null, InductionOptions? inductionOptions = null, bool failOnVacuity = false,
        Action<VerifyDecl, VerificationReport>? onModel = null, bool aletheEvidence = false,
        Func<VerifyDecl, DomainRefinement>? refineDomains = null)
    {
        var applied = new Dictionary<string, DomainRefinement>(StringComparer.Ordinal);
        return CertifyCore(spec, backend, emitDir, progress, inductionOptions, failOnVacuity, onModel, aletheEvidence, refineDomains, applied)
            with { AppliedRefinements = applied };
    }

    private static ProofCertificationResult CertifyCore(OrgSpec spec, string backend, string? emitDir, Action<string>? progress,
        InductionOptions? inductionOptions, bool failOnVacuity, Action<VerifyDecl, VerificationReport>? onModel, bool aletheEvidence,
        Func<VerifyDecl, DomainRefinement>? refineDomains, Dictionary<string, DomainRefinement> applied)
    {
        backend = backend.ToLowerInvariant();
        if (!Backends.Contains(backend))
            throw new ArgumentException($"Unsupported backend '{backend}'. Expected {string.Join(", ", Backends)}.", nameof(backend));

        var failures = new List<string>();
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
        {
            if (spec.Assurance is { } policy)
                failures.Add($"[ASSURANCE {policy.Name}] {AssurancePolicy.ConservationUnsupported}");
            else if (backend != "induction")
                failures.Add(ConservationDecl.RequiresInduction);
        }
        if (spec.Verifications.Any(v => v.KeyRelationClaims.Count > 0) && backend != "induction")
            failures.Add(KeyRelationDecl.RequiresInduction);
        foreach (var d in StaticAnalyzer.Analyze(spec).Where(d => d.Severity == "ERROR"))
            failures.Add($"[{d.Severity}] {d.Code}: {d.Message}");
        if (failures.Count > 0) return new(null, failures);

        var decProofs = DecisionIntervalProver.VerifyAll(spec);
        foreach (var p in decProofs.Where(x => x.Failed))
            failures.Add($"[SMT FAIL] {p.DecisionName}.{p.PropertyName}: {p.Counterexample}");
        if (failures.Count > 0) return new(null, failures);

        var properties = new List<ProofPropertyResult>();
        var decisions = spec.Decisions.Where(d => d.HitPolicy is "unique" or "first").ToList();
        var verdicts = decProofs.ToLookup(p => (p.DecisionName, p.PropertyName));
        int decisionsProved = 0;
        foreach (var decision in decisions)
        {
            bool complete = true;
            foreach (var obligation in decision.UniversalObligations())
            {
                var matches = verdicts[(decision.Name, obligation)].ToArray();
                bool proved = matches is [{ Proved: true }];
                complete &= proved;
                properties.Add(new("", $"{decision.Name}.{obligation}", "decision",
                    proved ? ProofPropertyResults.Proved : ProofPropertyResults.Skipped, "decision-interval")
                {
                    Detail = matches is [var verdict] ? verdict.SkipReason ?? verdict.ProofDetail : "Missing or ambiguous universal decision evidence."
                });
            }
            if (complete) decisionsProved++;
        }
        int decisionsSkipped = decisions.Count - decisionsProved;

        var bounds = new List<ProofBoundsRecord>();
        var vacuous = new List<string>();
        var unreachable = new List<string>();
        bool truncated = false;
        int bfsStates = 0, bfsTrans = 0, tlcStates = 0, tlcTrans = 0, compStates = 0, propsChecked = 0, propsProved = 0;
        var compInconclusive = new List<string>();
        bool tlcRan = false, apalacheRan = false, z3Ran = false, z3UsedSolver = false;
        int z3Checked = 0, z3Skipped = 0;
        string z3Detail = "not run", apalacheDetail = "not run";

        foreach (var v in spec.Verifications)
        {
            // Refined domains only add representatives; the certificate records them next to the derived domains.
            var refinement = refineDomains?.Invoke(v) is { IsEmpty: false } r ? r : null;
            var bounded = refinement?.Apply(v.BoundedPart()) ?? v.BoundedPart();
            if (spec.Domains.Count > 0)
            {
                var comp = CompositionalVerifier.Verify(spec, bounded);
                if (!comp.Passed && !comp.Inconclusive)
                {
                    failures.Add($"[COMP FAIL] {v.Name}: {comp.FailureSummary}");
                    return new(null, failures);
                }
                // Domain projections over-approximate the org; the whole-org BFS below decides inconclusive results.
                if (comp.Inconclusive) compInconclusive.AddRange(comp.InconclusiveReasons.Select(r => $"{v.Name}: {r}"));
                compStates += comp.TotalExploredStates;
            }

            progress?.Invoke($"Model checking {v.Name} (BFS)...");
            var rep = OrgModelChecker.Verify(spec, bounded, failOnVacuity: failOnVacuity);
            if (refinement is not null && rep.FailureKind == "StateLimitExceeded")
            {
                // Refinement only adds representatives; when they no longer fit MaxStates, certify the derived domains.
                refinement = null;
                rep = OrgModelChecker.Verify(spec, v.BoundedPart(), failOnVacuity: failOnVacuity);
            }
            if (refinement is not null) applied[v.Name] = refinement;
            onModel?.Invoke(v, rep);
            truncated |= rep.FailureKind == "StateLimitExceeded";
            if (!rep.Passed)
            {
                failures.Add($"[MODEL FAIL] {v.Name}: [{rep.FailureKind}] {rep.ViolatedProperty}");
                return new(null, failures) { FailedModel = (v, rep) };
            }
            bfsStates += rep.ExploredStates;
            bfsTrans += rep.TransitionsExplored;
            bounds.Add(DescribeBounds(v, rep) with { RefinedBounds = refinement?.AsBounds() });
            foreach (var property in BoundedResults(v, rep))
            {
                properties.Add(property);
                propsChecked++;
                if (property.Result == ProofPropertyResults.Proved) propsProved++;
                if (property.Result == ProofPropertyResults.Vacuous) vacuous.Add($"{property.Verify}.{property.Name}");
            }
            unreachable.AddRange((rep.Coverage?.Findings ?? [])
                .Where(f => f.StartsWith(HandlerNeverExercised, StringComparison.Ordinal))
                .Select(f => $"{v.Name}: {f[HandlerNeverExercised.Length..]}"));

            switch (backend)
            {
                case "tlc":
                {
                    progress?.Invoke($"Verifying {v.Name} with TLA+ TLC...");
                    var tlc = TlcRunner.VerifyOrgSpec(spec, refinement?.Apply(v) ?? v, emitDir);
                    if (!tlc.Passed)
                    {
                        failures.Add(tlc.BackendError is { } err ? $"[TLC ERROR] {v.Name}: {err}" : $"[TLC FAIL] {v.Name}: {tlc.ViolatedProperty}");
                        return new(null, failures);
                    }
                    tlcRan = true;
                    tlcStates += tlc.DistinctStates;
                    tlcTrans += tlc.StatesGenerated;
                    break;
                }
                case "apalache":
                {
                    progress?.Invoke($"Verifying {v.Name} with Apalache...");
                    var apa = SymbolicBackends.RunApalache(spec, refinement?.Apply(v) ?? v, emitDir);
                    if (!apa.Passed)
                    {
                        failures.Add($"[APALACHE FAIL] {v.Name}: {apa.Summary}");
                        return new(null, failures);
                    }
                    apalacheRan = apa.UsedExternalSolver;
                    apalacheDetail = "bounded symbolic model checking (apalache-mc check default --length); not exhaustive";
                    break;
                }
                case "z3":
                {
                    progress?.Invoke($"Verifying {v.Name} with Z3...");
                    var z3 = SymbolicBackends.RunZ3Symbolic(spec, v);
                    if (!z3.Passed)
                    {
                        failures.Add($"[Z3 FAIL] {v.Name}: {z3.Summary}");
                        return new(null, failures);
                    }
                    z3Ran = true;
                    z3UsedSolver = z3.UsedExternalSolver;
                    z3Checked = z3.DecisionsChecked;
                    z3Skipped = z3.DecisionsSkipped;
                    z3Detail = z3.Summary;
                    break;
                }
            }
        }

        ProofEngineRun? inductionRun = null;
        ProofEvidence? evidence = null;
        if (backend == "induction" || spec.Assurance?.UnboundedSafety == true)
        {
            progress?.Invoke("Running unbounded inductive proofs...");
            var report = InductiveInvariantProver.Prove(spec, inductionOptions);
            if (report.Obligations.FirstOrDefault(o => o.Status == InductionStatus.Violated) is { } violated)
            {
                failures.Add($"[INDUCTION FAIL] {violated.Subject}: {violated.Detail}");
                return new(null, failures) { FailedInduction = report };
            }
            foreach (var block in spec.Verifications)
            {
                foreach (var claim in block.ConservationClaims)
                {
                    var subject = $"{block.Name}.{claim.Name}";
                    var proof = report.Obligations.FirstOrDefault(o => o.Kind == "conservation" && o.Subject == subject);
                    if (proof?.Holds != true)
                        failures.Add($"[CONSERVATION FAIL] {subject}: {proof?.Detail ?? "no proof (SMT unavailable)"}");
                }
                foreach (var relation in block.KeyRelationClaims)
                {
                    var subject = $"{block.Name}.{relation.Name}";
                    var proof = report.Obligations.FirstOrDefault(o => o.Kind == "key_invariant" && o.Subject == subject);
                    if (proof?.Holds != true)
                        failures.Add($"[KEY RELATION FAIL] {subject}: {proof?.Detail ?? "no proof (SMT unavailable)"}");
                }
                foreach (var effect in block.EffectList)
                {
                    var subject = $"{block.Name}.{effect.Name}";
                    var obligation = report.Obligations.FirstOrDefault(o => o.Kind == "effect" && o.Subject == subject);
                    if (obligation?.Holds == true) continue;
                    failures.Add($"[INDUCTION FAIL] {subject}: {obligation?.Detail ?? "missing effect obligation"}");
                }
            }
            if (failures.Count > 0) return new(null, failures) { FailedInduction = report };
            inductionRun = RecordInduction(report, properties);
            if (report.SolverAvailable && (inductionOptions?.Solver ?? SmtSolverLocator.Locate(out _)) is { } solver)
            {
                progress?.Invoke("Recording checkable evidence for unbounded proofs...");
                var notes = new List<string>();
                evidence = InductionEvidence.Build(spec, report, solver, inductionOptions?.TimeoutMs ?? 30_000, aletheEvidence, notes);
                inductionRun = inductionRun with
                {
                    Detail = inductionRun.Detail + $"; checkable evidence for {evidence?.Obligations.Count ?? 0} actor(s)" +
                        (notes.Count > 0 ? $" ({string.Join("; ", notes)})" : "")
                };
            }
        }

        var engines = new List<ProofEngineRun>
        {
            new("bfs", backend == "bfs", true, true, true, bfsStates, bfsTrans, 0, 0,
                "Exhaustive breadth-first exploration of the declared bounded abstraction (fails closed on state-limit truncation)."),
            new("decision-interval", false, true, true, false, 0, 0, decisionsProved, decisionsSkipped,
                "Universal completeness and mutual exclusion by threshold intervals or structural proof.")
        };
        if (spec.Domains.Count > 0)
            engines.Add(compInconclusive.Count == 0
                ? new("compositional", false, true, true, false, compStates, 0, 0, 0, "Assume-guarantee domain composition.")
                : new("compositional", false, false, false, false, compStates, 0, 0, 0,
                    $"Assume-guarantee domain composition was inconclusive ({string.Join("; ", compInconclusive)}); the whole-org BFS decided the verdict."));
        if (backend == "tlc")
            engines.Add(new("tlc", true, tlcRan, tlcRan, tlcRan, tlcStates, tlcTrans, 0, 0, tlcRan ? "TLA+ TLC exhaustive model checking." : "no verify block to check"));
        if (backend == "apalache")
            engines.Add(new("apalache", true, apalacheRan, apalacheRan, false, 0, 0, 0, 0, apalacheDetail));
        if (backend == "z3")
        {
            bool completed = z3Ran && (z3UsedSolver || (decisions.Count == 0 && z3Skipped == 0));
            engines.Add(new("z3", true, completed, completed, false, 0, 0, z3Checked, z3Skipped,
                completed ? z3Detail : z3Ran ? $"no external Z3 solver ran: {z3Detail}" : "no verify block to check"));
        }
        if (inductionRun is not null)
            engines.Add(inductionRun);

        var coverage = new ProofCoverage(
            VerifyBlocks: spec.Verifications.Count,
            PropertiesChecked: propsChecked,
            PropertiesProved: propsProved,
            ExploredStates: bfsStates,
            TransitionsExplored: bfsTrans,
            DecisionsTotal: decisions.Count,
            DecisionsProved: decisionsProved,
            DecisionsSkipped: decisionsSkipped,
            Truncated: truncated,
            VacuousProperties: vacuous,
            UnreachableHandlers: unreachable);

        var (contract, law) = OrgBundle.ComputeHashes(spec);
        var engineName = string.Join("+", engines.Where(e => e.Completed && e.Name is "bfs" or "tlc" or "apalache" or "z3" or "induction").Select(e => e.Name));
        var cert = new ProofCertificate(
            Schema: ProofCertificate.SchemaV1,
            OrgName: spec.Name,
            OrgVersion: spec.Version,
            ContractSha256: contract,
            LawSha256: law,
            IrSha256: OrgBundle.ComputeIrSha256(spec),
            AbstractionSha256: OrgBundle.ComputeAbstractionSha256(spec),
            Tier: ProofTiers.DevBfs,
            Engine: engineName,
            Exhaustive: spec.Verifications.Count > 0,
            Passed: true,
            Verifier: VerifierBuild,
            Bounds: bounds,
            Coverage: coverage,
            Properties: properties,
            Engines: engines,
            IssuedAt: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture))
        {
            Evidence = evidence,
            Runtime = RuntimeBinding(spec)
        };
        cert = cert with { Tier = ProofCertificate.ClassifyTier(cert.StrictFormalBlockers()) };
        MutationReport? mutations = null;
        if (spec.Assurance is { } assurance)
        {
            if (assurance.MutationScore.HasValue)
            {
                progress?.Invoke("Testing all implementation mutations...");
                mutations = MutationTester.Run(spec);
                cert = cert with
                {
                    Mutation = new MutationEvidence(mutations.Complete, true, mutations.TotalMutants, mutations.Killed, mutations.Survived,
                        mutations.Inconclusive, mutations.Unsupported.Count, mutations.Score)
                };
            }
            var blockers = cert.StrictFormalBlockers().Concat(AssurancePolicy.Blockers(spec, cert));
            failures.AddRange(blockers.Select(b => $"[ASSURANCE {assurance.Name}] {b}"));
            if (failures.Count > 0) return new(null, failures) { RejectedEvidence = cert, Mutations = mutations };
        }
        return new(cert, failures) { Mutations = mutations };
    }

    private const string HandlerNeverExercised = "Coverage: handler never exercised: ";

    public static ProofBoundsRecord DescribeBounds(VerifyDecl v, VerificationReport rep)
    {
        var approx = rep.DomainApproximations is { Count: > 0 } da
            ? da
            : (rep.Warnings ?? []).Where(ValueDomains.IsApproximationNote).ToList();
        return new(
            v.Name,
            v.Bounds.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.Select(BoundValue).ToList(), StringComparer.Ordinal),
            v.ExternalEmits.Select(e => $"{e.ExternalName}:{e.MsgType}->{e.TargetActor}").ToList(),
            v.Invariants.Select(i => i.Name).ToList(),
            v.Temporals.Select(t => t.Name).ToList(),
            AutoDomains: ValueDomains.UsesAutoDomains(v),
            DerivedDomains: rep.DerivedDomains is { } dd ? new SortedDictionary<string, string>(dd.ToDictionary(), StringComparer.Ordinal) : null,
            Reductions: rep.Reductions ?? [],
            LimitsHit: (rep.Warnings ?? []).Where(w => w.StartsWith("Bound: ", StringComparison.Ordinal)).Select(w => w["Bound: ".Length..]).ToList(),
            ActorKeyCounts: rep.Coverage?.ActorKeyCounts is { Count: > 0 } ak ? new SortedDictionary<string, int>(ak.ToDictionary(), StringComparer.Ordinal) : null)
        {
            Responses = v.Responses?.Select(r => r.Name).ToList(),
            Precedences = v.Precedences?.Select(p => p.Name).ToList(),
            EffectTriggers = rep.Coverage?.EffectTriggers,
            UnprotectedOperations = rep.Coverage?.UnprotectedOperations,
            EffectiveLimits = rep.EffectiveLimits,
            Assumptions = rep.Assumptions,
            DomainApproximations = approx.Count > 0 ? approx : null
        };
    }

    public static IEnumerable<ProofPropertyResult> BoundedResults(VerifyDecl v, VerificationReport rep)
    {
        var coverage = rep.Coverage ?? throw new InvalidOperationException($"Missing BFS coverage for {v.Name}.");
        for (int index = 0; index < v.Invariants.Count; index++)
        {
            var i = v.Invariants[index];
            var result = coverage.VacuousInvariantIndices.Contains(index) ? ProofPropertyResults.Vacuous
                : rep.FailureKind == "SafetyInvariant" && rep.ViolatedPropertyIndex == index ? ProofPropertyResults.Violated
                : rep.ExploredAllStates ? ProofPropertyResults.Proved
                : ProofPropertyResults.Skipped;
            yield return new(v.Name, i.Name, "invariant", result, "bfs");
        }
        // Liveness checks run in declaration order after BFS and stop at the first witness.
        bool checking = rep.ExploredAllStates && (rep.FailureKind != "TemporalLiveness"
            || rep.ViolatedPropertyIndex.HasValue || rep.MonitorViolation is not null);
        for (int index = 0; index < v.Temporals.Count; index++)
        {
            var t = v.Temporals[index];
            var initial = coverage.VacuousTemporals.FirstOrDefault(x => x.Index == index);
            var result = initial is not null ? ProofPropertyResults.Vacuous
                : !checking ? ProofPropertyResults.Skipped
                : rep.FailureKind == "TemporalLiveness" && rep.ViolatedPropertyIndex == index ? ProofPropertyResults.Violated
                : ProofPropertyResults.Proved;
            yield return new(v.Name, t.Name, "temporal", result, "bfs")
            {
                HoldsInitially = rep.ExploredAllStates ? initial is not null : null,
                Detail = initial?.Description
            };
            if (result == ProofPropertyResults.Violated) checking = false;
        }
        for (int index = 0; index < v.EffectList.Count; index++)
        {
            var effect = v.EffectList[index];
            var result = rep.FailureKind == "EffectViolation" && rep.ViolatedPropertyIndex == index ? ProofPropertyResults.Violated
                : !rep.ExploredAllStates ? ProofPropertyResults.Skipped
                : coverage.EffectTriggers?.GetValueOrDefault(effect.Name) > 0 ? ProofPropertyResults.Proved
                : ProofPropertyResults.Vacuous;
            yield return new(v.Name, effect.Name, "effect", result, "bfs", ProofScopes.Bounded);
        }
        foreach (var (name, kind, needsCycleCheck) in (v.Responses ?? []).Select(r => (r.Name, "response", r.WithinSteps is null))
                     .Concat((v.Precedences ?? []).Select(p => (p.Name, "precedence", false))))
        {
            int? triggers = coverage.TriggerCounts.TryGetValue(name, out var count) ? count : null;
            // Deadlines and precedence are checked inline. A legacy liveness failure can stop
            // the run before pending-response cycles are examined, even after a complete BFS.
            var result = rep.MonitorViolation?.Property == name ? ProofPropertyResults.Violated
                : !rep.ExploredAllStates || triggers is null ? ProofPropertyResults.Skipped
                : triggers == 0 ? ProofPropertyResults.Vacuous
                : needsCycleCheck && rep.FailureKind == "TemporalLiveness" ? ProofPropertyResults.Skipped
                : ProofPropertyResults.Proved;
            yield return new(v.Name, name, kind, result, "bfs") { TriggerCount = triggers };
        }
    }

    /// <summary>
    /// Turns `aorg prove` obligations into unbounded property results. Unsupported, unknown, non-inductive and undischarged obligations are
    /// recorded as <c>skipped</c>. Proved obligations are flagged <c>fuzzValidated</c> only inside
    /// <see cref="InductionFuzzFragment"/>; only those count toward `strict_formal`.
    /// </summary>
    private static ProofEngineRun RecordInduction(InductionReport report, List<ProofPropertyResult> results)
    {
        if (!report.SolverAvailable)
        {
            var why = report.Obligations.FirstOrDefault()?.Detail ?? "no SMT solver";
            return new ProofEngineRun("induction", true, false, false, false, 0, 0, 0, 0, why);
        }

        var outside = report.OutsideFragmentReasons;
        int proved = 0, validated = 0, skipped = 0;
        foreach (var o in report.Obligations)
        {
            bool holds = o.Holds;
            if (holds) proved++; else skipped++;
            if (o.FuzzValidated == true) validated++;
            var result = holds ? ProofPropertyResults.Proved : ProofPropertyResults.Skipped;
            var kind = o.Kind switch { "invariant" => "inductive_invariant", "guarantee" => "guarantee", "assumption" => "assumption", _ => o.Kind };
            // Invariant obligations are recorded once per `verify` declaration they prove, so they line up with the
            // bounded results of the same properties; contracts are recorded under their `Domain.Contract` subject.
            var targets = o.Covers is { Count: > 0 } covers
                ? covers.Select(c => (Verify: c.Split('.', 2)[0], Name: c.Split('.', 2)[1]))
                : [(Verify: "", Name: o.Subject)];
            foreach (var (verify, name) in targets)
                results.Add(new ProofPropertyResult(verify, name, kind, result, "induction", ProofScopes.Unbounded, o.FuzzValidated)
                {
                    Ranking = o.Ranking,
                    InductionStatus = o.Status.ToString(),
                    Detail = o.Detail,
                    TranslationValidation = o.Validation
                });
        }

        var detail = $"Unbounded inductive proofs ({report.Solver}): {proved} obligation(s) proved ({validated} in the fuzz-validated fragment), {skipped} skipped"
            + (report.BoundedOnly.Count > 0 ? $"; {report.BoundedOnly.Count} property(ies) bounded-only" : "")
            + (outside.Count > 0 ? $"; outside the fuzz-validated fragment: {string.Join("; ", outside)}" : "");
        return new ProofEngineRun("induction", true, true, true, false, 0, 0, 0, 0, detail,
            FuzzValidatedFragment: proved > 0 && validated == proved) { BoundedOnly = report.BoundedOnly };
    }

    /// <summary>Re-derives BFS and any additional evidence the specification requires.</summary>
    public static ProofCertificate Reverify(OrgSpec spec)
    {
        var r = Certify(spec);
        return r.Certificate ?? throw new InvalidOperationException(string.Join("; ", r.Failures));
    }

    /// <summary>Adds on-load re-verification (<see cref="Reverify"/>) to a trust configuration.</summary>
    public static ProofTrustOptions WithReverification(this ProofTrustOptions trust) => trust with { Reverifier = Reverify };

    /// <summary>
    /// Checks a certificate's proof evidence against <paramref name="spec"/> with the locally configured SMT solver and,
    /// for embedded Alethe proofs, Carcara when it is on PATH. Never consults BFS or the signer.
    /// </summary>
    public static IReadOnlyList<ProofEvidenceCheck> CheckEvidence(OrgSpec spec, ProofCertificate certificate)
        => InductionEvidence.Check(spec, certificate, SmtSolverLocator.Locate(out _));

    /// <summary>Adds the loader-side evidence checker (<see cref="CheckEvidence"/>) to a trust configuration.</summary>
    public static ProofTrustOptions WithEvidenceChecking(this ProofTrustOptions trust) => trust with { EvidenceChecker = CheckEvidence };

    /// <summary>Golden conformance vectors for every handler, with this build's kernel outputs; null if they cannot be generated.</summary>
    public static ProofRuntimeBinding? RuntimeBinding(OrgSpec spec)
    {
        try
        {
            var suite = ConformanceExporter.GenerateForSpec(OrgBundle.Build(spec, ""));
            var inputs = suite.Vectors.Select(v => KernelConformance.ToElement(new Dictionary<string, object?>
            {
                ["name"] = v.Name,
                ["actorName"] = v.ActorName,
                ["entityKey"] = v.EntityKey,
                ["envelope"] = new Dictionary<string, object?>
                {
                    ["envelopeId"] = v.Envelope.EnvelopeId,
                    ["correlationId"] = v.Envelope.CorrelationId,
                    ["sender"] = v.Envelope.Sender,
                    ["target"] = v.Envelope.Target,
                    ["msgType"] = v.Envelope.MsgType,
                    ["payload"] = v.Envelope.Payload.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
                },
                ["mockJudgeResult"] = v.MockJudgeResult
            })).ToList();
            return KernelConformance.Bind(spec, inputs);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException
                                       or KeyNotFoundException or NotSupportedException or OrgBundleIntegrityException)
        {
            return null;
        }
    }

    /// <summary>Builds a bundle whose attestation carries <paramref name="certificate"/>, signed when a key is given.</summary>
    public static OrgBundle Seal(OrgSpec spec, string rawSource, ProofCertificate certificate, ECDsa? signingKey = null)
    {
        var bundle = OrgBundle.Build(spec, rawSource);
        if (spec.Assurance is not null && bundle.CertificateBindingErrors(certificate) is { Count: > 0 } errors)
            throw new OrgBundleIntegrityException($"Cannot seal assurance '{spec.Assurance.Name}': {string.Join("; ", errors)}");
        return bundle with { Attestation = ProofAttestation.FromCertificate(
            certificate, signingKey is null ? null : ProofSigning.Sign(certificate, signingKey)) };
    }

    private static string BoundValue(object v) => v switch
    {
        string s => s,
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    private static ProofVerifierBuild ComputeVerifierBuild()
    {
        var asm = typeof(OrgModelChecker).Assembly;
        var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? asm.GetName().Version?.ToString() ?? "0.0.0-dev";
        string? sha = null;
        try
        {
            if (!string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location))
                sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(asm.Location))).ToLowerInvariant();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new ProofVerifierBuild("aorg-verify", version, sha);
    }
}
