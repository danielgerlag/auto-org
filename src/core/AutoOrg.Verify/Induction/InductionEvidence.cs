using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// Proof-carrying evidence for unbounded invariant proofs. <see cref="Build"/> (at certification) and
/// <see cref="Check"/> (at admission) derive each query through the same function from the IR and the recorded
/// inductive set, so their digests agree exactly when the encoder and IR agree. Checking trusts the encoder, the
/// concrete base-case evaluator, and either the SMT solver (replay) or Carcara (Alethe proofs); never the signer.
/// </summary>
public static partial class InductionEvidence
{
    public const string EncoderTool = "aorg-induction-encoder";
    public const string SmtFormat = "aorg-smt-v1";

    public static ProofEncoderIdentity Encoder { get; } = new(EncoderTool, ProofCertifier.VerifierBuild.Version, SmtFormat)
    {
        AssemblySha256 = ProofCertifier.VerifierBuild.AssemblySha256
    };

    [GeneratedRegex(@"^\s*forall\s+([A-Za-z_][A-Za-z0-9_]*)\s+in\s+([A-Za-z_][A-Za-z0-9_]*)\s*:\s*(.+)$", RegexOptions.Singleline)]
    private static partial Regex LemmaPattern();

    /// <summary>
    /// Evidence for every actor whose proved invariants (with any auxiliary lemmas) form a self-contained inductive set.
    /// Actors that cannot be evidenced (conditional on domain assumptions, unsupported, or failing the step) are noted
    /// and omitted; their proofs stay unchecked.
    /// </summary>
    public static ProofEvidence? Build(OrgSpec spec, InductionReport report, SmtSolverInfo solver, int timeoutMs, bool alethe, List<string> notes)
    {
        var obligations = new List<ProofObligationEvidence>();
        foreach (var group in report.Obligations
                     .Where(o => o.Kind == "invariant" && o.Holds && o.Covers is { Count: > 0 })
                     .GroupBy(o => o.Subject.Split('.')[0], StringComparer.Ordinal))
        {
            var refs = group.Select(o => Declared(spec, o.Covers![0]))
                .Concat(group.SelectMany(o => o.SuggestedLemmas ?? []).Distinct(StringComparer.Ordinal).Select(l => new ProofInvariantRef { Lemma = l }))
                .ToList();
            var covers = group.SelectMany(o => o.Covers!).Distinct(StringComparer.Ordinal).ToList();
            try
            {
                var actor = spec.Actors.First(a => a.Name == group.Key);
                var problem = Problem(spec, actor, refs, solver);
                List<ProofQueryEvidence> queries;
                try
                {
                    queries = Discharge(problem, solver, timeoutMs, alethe ? AletheMode.Produce : AletheMode.None, null, out _);
                }
                catch (SmtSolverException ex) when (alethe)
                {
                    // Alethe production is best-effort (cvc5 cannot emit proofs for every theory); keep replayable evidence.
                    notes.Add($"{group.Key}: no Alethe proof ({ex.Message}); evidence is checkable by solver replay only");
                    queries = Discharge(problem, solver, timeoutMs, AletheMode.None, null, out _);
                }
                obligations.Add(new(ProofEvidenceKinds.InductiveStep, actor.Name, covers, refs, queries));
            }
            catch (Exception ex) when (ex is EncodingUnsupportedException or SmtSolverException or FormatException or InvalidOperationException)
            {
                notes.Add($"{group.Key}: no checkable evidence ({ex.Message})");
            }
        }
        return obligations.Count == 0 ? null : new ProofEvidence(ProofEvidence.FormatV1, Encoder, obligations);
    }

    /// <summary>Independently checks each evidence obligation in <paramref name="certificate"/> against <paramref name="spec"/>.</summary>
    public static IReadOnlyList<ProofEvidenceCheck> Check(OrgSpec spec, ProofCertificate certificate, SmtSolverInfo? solver, int timeoutMs = 30_000)
    {
        var evidence = certificate.Evidence;
        if (evidence is null) return [new("none", "", false, "none", [], "certificate carries no proof evidence")];
        if (evidence.Format != ProofEvidence.FormatV1)
            return [new("none", "", false, "none", [], $"unsupported evidence format '{evidence.Format}'")];
        var checks = new List<ProofEvidenceCheck>();
        foreach (var o in evidence.Obligations ?? [])
        {
            if (o is null) continue;
            if (o.Kind != ProofEvidenceKinds.InductiveStep)
            {
                checks.Add(new(o.Kind ?? "", o.Subject ?? "", false, "none", [], $"unsupported evidence kind '{o.Kind}'"));
                continue;
            }
            checks.Add(CheckStep(spec, o, solver, timeoutMs));
        }
        return checks;
    }

    /// <summary>
    /// The queries (with digests) a checker re-derives for an inductive set over <paramref name="actor"/>, so audits and
    /// tooling can reproduce evidence digests. Throws when the set cannot be encoded or fails its base case.
    /// </summary>
    public static IReadOnlyList<ProofQueryEvidence> ExpectedQueries(OrgSpec spec, string actor, IReadOnlyList<ProofInvariantRef> invariants, SmtSolverInfo solver)
        => Hashes(Problem(spec, spec.Actors.First(a => a.Name == actor), invariants, solver)).Select(h => new ProofQueryEvidence(h.Expected, h.Sha256)).ToList();

    private static ProofEvidenceCheck CheckStep(OrgSpec spec, ProofObligationEvidence o, SmtSolverInfo? solver, int timeoutMs)
    {
        ProofEvidenceCheck Fail(string detail) => new(o.Kind, o.Subject ?? "", false, "none", [], detail);
        if (solver is null) return Fail("no SMT solver is available to discharge the evidence");
        var actor = spec.Actors.FirstOrDefault(a => a.Name == o.Subject);
        if (actor is null) return Fail($"no actor '{o.Subject}' in the IR");
        var refs = o.Invariants ?? [];
        try
        {
            var problem = Problem(spec, actor, refs, solver);
            // The covered claims are recomputed from the IR: every same-named declaration must be a member of the set.
            var members = Resolve(spec, actor, refs.Where(r => r?.Lemma is null).ToList())
                .Select(p => (p.QuantVar, AorgExprPrinter.Print(p.Expr))).ToHashSet();
            var covers = new List<string>();
            foreach (var claim in (o.Covers ?? []).Distinct(StringComparer.Ordinal))
            {
                // Match on the joined `Verify.Name` key, as claims are reported: names may contain dots, so every IR
                // invariant that renders to this key must be a member, never just one parse of it.
                var declared = spec.Verifications.SelectMany(v => v.Invariants.Where(i => $"{v.Name}.{i.Name}" == claim)).ToList();
                if (declared.Count == 0 || declared.Any(i => i.TargetCollection != actor.Name ||
                        !members.Contains((i.QuantifierVar, AorgExprPrinter.Print(i.Predicate)))))
                    return Fail($"claim '{claim}' is not a member of the evidenced inductive set");
                covers.Add(claim!);
            }
            var recorded = o.Queries ?? [];
            var expected = Hashes(problem);
            if (recorded.Count != 2 || recorded.Any(q => q is null) ||
                !recorded.Select(q => (q.Expected, q.Sha256)).SequenceEqual(expected))
                return Fail("query digests differ from the queries re-derived from the IR (different IR or encoder build)");
            var supplied = recorded.Single(q => q.Expected == "unsat").Proof;
            // A supplied Alethe proof replaces trust in the solver for the step query when Carcara is installed.
            var mode = supplied is not null && SmtSolverLocator.FindOnPath("carcara") is not null ? AletheMode.Verify : AletheMode.None;
            Discharge(problem, solver, timeoutMs, mode, supplied, out var how);
            return new(o.Kind, actor.Name, true, how, covers,
                $"{refs.Count} predicate(s) hold initially and are preserved by {actor.Handlers.Count} handler(s)");
        }
        catch (Exception ex) when (ex is EncodingUnsupportedException or SmtSolverException or FormatException
                                       or InvalidOperationException or InvalidDataException)
        {
            return Fail(ex.Message);
        }
    }

    private enum AletheMode { None, Produce, Verify }

    private sealed record StepProblem(byte[] Sat, byte[] Unsat, string Premises, string Violation);

    private static StepProblem Problem(OrgSpec spec, ActorDecl actor, IReadOnlyList<ProofInvariantRef?> refs, SmtSolverInfo solver)
    {
        if (refs.Count == 0 || refs.Any(r => r is null)) throw new FormatException("the inductive set is empty or malformed");
        var set = new List<(string QuantVar, Expr Expr)>();
        set.AddRange(Resolve(spec, actor, refs.Where(r => r!.Lemma is null).ToList()));
        foreach (var r in refs.Where(r => r!.Lemma is not null))
        {
            if (r!.Verify is not null || r.Name is not null) throw new FormatException("a set member is both a lemma and a declaration");
            var m = LemmaPattern().Match(r.Lemma!);
            if (!m.Success || m.Groups[2].Value != actor.Name) throw new FormatException($"lemma `{r.Lemma}` is not a predicate over {actor.Name}");
            var expr = AorgParser.ParseExpression(m.Groups[3].Value.Trim());
            var lemma = new NamedAssertion("lemma", m.Groups[1].Value, actor.Name, expr);
            if (ProofReferenceBinder.AnalyzeAssertion(spec, lemma, "lemma").FirstOrDefault() is { } error)
                throw new FormatException($"lemma `{r.Lemma}`: {error}");
            set.Add((m.Groups[1].Value, expr));
        }
        var (premises, violation) = InductiveInvariantProver.EncodeInductiveStep(spec, actor, set, solver);
        return new(SmtProofArtifacts.QueryBytes(premises, null), SmtProofArtifacts.QueryBytes(premises, violation), premises, violation);
    }

    /// <summary>Declared members: every IR invariant with the referenced verify block and name, which must target the actor.</summary>
    private static IEnumerable<(string QuantVar, Expr Expr)> Resolve(OrgSpec spec, ActorDecl actor, IReadOnlyList<ProofInvariantRef?> declared)
    {
        foreach (var r in declared)
        {
            if (string.IsNullOrEmpty(r!.Verify) || string.IsNullOrEmpty(r.Name)) throw new FormatException("a declared member needs verify and name");
            var found = Invariants(spec, r.Verify, r.Name).ToList();
            if (found.Count == 0 || found.Any(i => i.TargetCollection != actor.Name))
                throw new FormatException($"'{r.Verify}.{r.Name}' is not an invariant over {actor.Name} in the IR");
            foreach (var i in found) yield return (i.QuantifierVar, i.Predicate);
        }
    }

    private static IEnumerable<NamedAssertion> Invariants(OrgSpec spec, string verify, string name)
        => spec.Verifications.Where(v => v.Name == verify).SelectMany(v => v.Invariants).Where(i => i.Name == name);

    // Covers are reported as `Verify.Name`; names may contain dots, so take the declaring pair from the IR.
    private static ProofInvariantRef Declared(OrgSpec spec, string cover)
    {
        var (verify, name) = spec.Verifications.SelectMany(v => v.Invariants.Select(i => (v.Name, i.Name)))
            .First(p => $"{p.Item1}.{p.Item2}" == cover);
        return new ProofInvariantRef { Verify = verify, Name = name };
    }

    private static IEnumerable<(string Expected, string Sha256)> Hashes(StepProblem p) => [("sat", Sha(p.Sat)), ("unsat", Sha(p.Unsat))];

    private static List<ProofQueryEvidence> Discharge(StepProblem problem, SmtSolverInfo solver, int timeoutMs, AletheMode alethe,
        ProofArtifact? supplied, out string mode)
    {
        using (var session = SmtSession.Start(solver, timeoutMs))
        {
            // Consistency: with the hypotheses enabled the premises must be satisfiable, or every unsat is vacuous.
            session.Replay(SmtProofArtifacts.Body(problem.Premises, null), "sat", "consistency query");
            if (alethe != AletheMode.Verify) session.Replay(SmtProofArtifacts.Body(problem.Premises, problem.Violation), "unsat", "step query");
        }
        mode = $"solver ({solver.Kind})";
        ProofArtifact? proof = null;
        if (alethe == AletheMode.Produce)
        {
            var text = AletheProof.Check(problem.Unsat, null, timeoutMs);
            proof = new ProofArtifact("alethe", Sha(text), Encoding.UTF8.GetString(text));
        }
        else if (alethe == AletheMode.Verify)
        {
            if (supplied!.Format != "alethe") throw new InvalidDataException($"unsupported proof format '{supplied.Format}'");
            var bytes = Encoding.UTF8.GetBytes(supplied.Text ?? "");
            if (Sha(bytes) != supplied.Sha256) throw new InvalidDataException("Alethe proof does not match its digest");
            AletheProof.Check(problem.Unsat, bytes, timeoutMs);
            proof = supplied;
            mode = "alethe (carcara)";
        }
        return [new("sat", Sha(problem.Sat)), new("unsat", Sha(problem.Unsat)) { Proof = proof }];
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
