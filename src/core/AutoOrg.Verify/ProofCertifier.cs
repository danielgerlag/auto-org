using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record ProofCertificationResult(ProofCertificate? Certificate, IReadOnlyList<string> Failures)
{
    public bool Passed => Certificate is not null && Failures.Count == 0;
}

/// <summary>
/// Runs the verification pipeline (static checks, decision interval proofs, compositional checks, exhaustive BFS model
/// checking, and an optional external backend) and mints a <see cref="ProofCertificate"/>. The tier is derived only from
/// <see cref="ProofCertificate.StrictFormalBlockers"/>: `strict_formal` requires every verify block to be explored
/// exhaustively, at least one property, zero skipped decisions, and every requested engine to have actually run.
/// </summary>
public static class ProofCertifier
{
    public static IReadOnlyList<string> Backends { get; } = ["bfs", "tlc", "apalache", "z3"];

    public static ProofVerifierBuild VerifierBuild { get; } = ComputeVerifierBuild();

    public static ProofCertificationResult Certify(OrgSpec spec, string backend = "bfs", string? emitDir = null, Action<string>? progress = null)
    {
        backend = backend.ToLowerInvariant();
        if (!Backends.Contains(backend))
            throw new ArgumentException($"Unsupported backend '{backend}'. Expected {string.Join(", ", Backends)}.", nameof(backend));

        var failures = new List<string>();
        foreach (var d in StaticAnalyzer.Analyze(spec).Where(d => d.Severity == "ERROR"))
            failures.Add($"[{d.Severity}] {d.Code}: {d.Message}");
        if (failures.Count > 0) return new(null, failures);

        var decProofs = DecisionIntervalProver.VerifyAll(spec);
        foreach (var p in decProofs.Where(x => !x.Proved))
            failures.Add($"[SMT FAIL] {p.DecisionName}.{p.PropertyName}: {p.Counterexample}");
        if (failures.Count > 0) return new(null, failures);

        var properties = new List<ProofPropertyResult>();
        foreach (var p in decProofs)
            properties.Add(new ProofPropertyResult("", $"{p.DecisionName}.{p.PropertyName}", "decision", ProofPropertyResults.Proved, "decision-interval"));
        var decisionNames = decProofs.Select(p => p.DecisionName).Distinct(StringComparer.Ordinal).Count();

        var bounds = new List<ProofBoundsRecord>();
        int bfsStates = 0, bfsTrans = 0, tlcStates = 0, tlcTrans = 0, compStates = 0, propsChecked = 0;
        bool tlcRan = false, apalacheRan = false, z3Ran = false, z3UsedSolver = false;
        int z3Checked = 0, z3Skipped = 0;
        string z3Detail = "not run", apalacheDetail = "not run";

        foreach (var v in spec.Verifications)
        {
            bounds.Add(new ProofBoundsRecord(
                v.Name,
                v.Bounds.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.Select(BoundValue).ToList(), StringComparer.Ordinal),
                v.ExternalEmits.Select(e => $"{e.ExternalName}:{e.MsgType}->{e.TargetActor}").ToList(),
                v.Invariants.Select(i => i.Name).ToList(),
                v.Temporals.Select(t => t.Name).ToList()));

            if (spec.Domains.Count > 0)
            {
                var comp = CompositionalVerifier.Verify(spec, v);
                if (!comp.Passed)
                {
                    failures.Add($"[COMP FAIL] {v.Name}: unmatched assumptions [{string.Join(", ", comp.UnmatchedAssumptions)}]");
                    return new(null, failures);
                }
                compStates += comp.TotalExploredStates;
            }

            progress?.Invoke($"Model checking {v.Name} (BFS)...");
            var rep = OrgModelChecker.Verify(spec, v);
            if (!rep.Passed)
            {
                failures.Add($"[MODEL FAIL] {v.Name}: {rep.ViolatedProperty}");
                return new(null, failures);
            }
            bfsStates += rep.ExploredStates;
            bfsTrans += rep.TransitionsExplored;
            foreach (var i in v.Invariants)
                properties.Add(new ProofPropertyResult(v.Name, i.Name, "invariant", ProofPropertyResults.Proved, "bfs"));
            foreach (var t in v.Temporals)
                properties.Add(new ProofPropertyResult(v.Name, t.Name, "temporal", ProofPropertyResults.Proved, "bfs"));
            propsChecked += v.Invariants.Count + v.Temporals.Count;

            switch (backend)
            {
                case "tlc":
                {
                    progress?.Invoke($"Verifying {v.Name} with TLA+ TLC...");
                    var tlc = TlcRunner.VerifyOrgSpec(spec, v, emitDir);
                    if (!tlc.Passed)
                    {
                        failures.Add($"[TLC FAIL] {v.Name}: {tlc.ViolatedProperty}");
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
                    var apa = SymbolicBackends.RunApalache(spec, v, emitDir);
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

        var engines = new List<ProofEngineRun>
        {
            new("bfs", backend == "bfs", true, true, true, bfsStates, bfsTrans, 0, 0,
                "Exhaustive breadth-first exploration of the declared bounded abstraction (fails closed on state-limit truncation)."),
            new("decision-interval", false, true, true, false, 0, 0, decisionNames, 0,
                "Threshold-interval completeness and mutual exclusion for unique/first decision tables.")
        };
        if (spec.Domains.Count > 0)
            engines.Add(new("compositional", false, true, true, false, compStates, 0, 0, 0, "Assume-guarantee domain composition."));
        if (backend == "tlc")
            engines.Add(new("tlc", true, tlcRan, tlcRan, tlcRan, tlcStates, tlcTrans, 0, 0, tlcRan ? "TLA+ TLC exhaustive model checking." : "no verify block to check"));
        if (backend == "apalache")
            engines.Add(new("apalache", true, apalacheRan, apalacheRan, false, 0, 0, 0, 0, apalacheDetail));
        if (backend == "z3")
        {
            bool hasDecisionObligations = spec.Decisions.Any(d => d.HitPolicy is "unique" or "first");
            bool completed = z3Ran && (z3UsedSolver || (!hasDecisionObligations && z3Skipped == 0));
            engines.Add(new("z3", true, completed, completed, false, 0, 0, z3Checked, z3Skipped,
                completed ? z3Detail : z3Ran ? $"no external Z3 solver ran: {z3Detail}" : "no verify block to check"));
        }

        var coverage = new ProofCoverage(
            VerifyBlocks: spec.Verifications.Count,
            PropertiesChecked: propsChecked,
            PropertiesProved: propsChecked,
            ExploredStates: bfsStates,
            TransitionsExplored: bfsTrans,
            DecisionsTotal: decisionNames,
            DecisionsProved: decisionNames,
            DecisionsSkipped: z3Skipped,
            Truncated: false,
            VacuousProperties: [],
            UnreachableHandlers: []);

        var (contract, law) = OrgBundle.ComputeHashes(spec);
        var engineName = string.Join("+", engines.Where(e => e.Completed && e.Name is "bfs" or "tlc" or "apalache" or "z3").Select(e => e.Name));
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
            IssuedAt: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cert = cert with { Tier = ProofCertificate.ClassifyTier(cert.StrictFormalBlockers()) };
        return new(cert, failures);
    }

    /// <summary>Re-derives a certificate on load with the in-process exhaustive BFS engine.</summary>
    public static ProofCertificate Reverify(OrgSpec spec)
    {
        var r = Certify(spec);
        return r.Certificate ?? throw new InvalidOperationException(string.Join("; ", r.Failures));
    }

    /// <summary>Adds on-load re-verification (<see cref="Reverify"/>) to a trust configuration.</summary>
    public static ProofTrustOptions WithReverification(this ProofTrustOptions trust) => trust with { Reverifier = Reverify };

    /// <summary>Builds a bundle whose attestation carries <paramref name="certificate"/>, signed when a key is given.</summary>
    public static OrgBundle Seal(OrgSpec spec, string rawSource, ProofCertificate certificate, ECDsa? signingKey = null)
        => OrgBundle.Build(spec, rawSource, ProofAttestation.FromCertificate(
            certificate, signingKey is null ? null : ProofSigning.Sign(certificate, signingKey)));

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
