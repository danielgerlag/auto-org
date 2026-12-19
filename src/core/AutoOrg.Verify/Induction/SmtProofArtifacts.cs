using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>Standalone SMT-LIB problems for direct induction, regenerated from the definition on replay.</summary>
public sealed class SmtProofArtifacts
{
    private sealed record Problem(string Kind, string[] Subjects, string Site, string Premises, string Violation);
    private sealed record Query(string Kind, string[] Subjects, string Site, string File, string Expected,
        string Sha256, string? Proof, string? ProofSha256);
    private readonly List<Problem> _problems = [];

    private SmtProofArtifacts() { }

    internal void Add(string kind, IEnumerable<string> subjects, string site, SmtScript script,
        IEnumerable<string> hypotheses, string violation)
        => _problems.Add(new(kind, subjects.ToArray(), site, Premises(script, hypotheses), violation));

    internal static string Premises(SmtScript script, IEnumerable<string> hypotheses)
    {
        var premises = new StringBuilder(script.Snapshot());
        foreach (var term in hypotheses) premises.Append($"(assert {term})\n");
        return premises.ToString().ReplaceLineEndings("\n");
    }

    /// <summary>The standalone query file: the premises, plus the violation for an <c>unsat</c> obligation.</summary>
    internal static byte[] QueryBytes(string premises, string? violation)
        => Encoding.UTF8.GetBytes($"(set-logic ALL)\n{Body(premises, violation)}(check-sat)\n");

    internal static string Body(string premises, string? violation) => premises + (violation is null ? "" : $"(assert {violation})\n");

    public static InductionReport Export(OrgSpec spec, string directory, int timeoutMs, bool alethe = false,
        int bmcDepth = 3, bool satWitness = false)
    {
        var path = Path.GetFullPath(directory);
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException($"SMT export requires a new directory: {path}");
        var staging = Path.TrimEndingDirectorySeparator(path) + $".{Guid.NewGuid():N}.tmp";
        Directory.CreateDirectory(staging);
        try
        {
            var report = new SmtProofArtifacts().Run(spec, staging, timeoutMs, alethe, bmcDepth, satWitness, checking: false);
            if (report.Passed) Directory.Move(staging, path);
            return report;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public static InductionReport Check(OrgSpec spec, string directory, int timeoutMs, bool alethe = false,
        int bmcDepth = 3, bool satWitness = false)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"Missing SMT artifact directory: {directory}");
        return new SmtProofArtifacts().Run(spec, directory, timeoutMs, alethe, bmcDepth, satWitness, checking: true);
    }

    private InductionReport Run(OrgSpec spec, string directory, int timeoutMs, bool alethe, int bmcDepth, bool satWitness, bool checking)
    {
        var solver = SmtSolverLocator.Locate(out var reason) ?? throw new SmtSolverException(reason);
        var report = InductiveInvariantProver.Prove(spec, new InductionOptions
        {
            Artifacts = this, Solver = solver, TimeoutMs = timeoutMs, BmcDepth = bmcDepth, Strengthen = false
        });
        if (!report.Passed) return report;
        if (_problems.Count == 0 || report.Obligations.Any(o =>
            !_problems.Any(p => p.Kind == o.Kind && p.Subjects.Contains(o.Subject))))
            throw new NotSupportedException("SMT artifacts require at least one query for every induction obligation.");

        // All names, expected verdicts and solver inputs come from regeneration, never the manifest.
        void WriteOrCompare(string name, byte[] bytes)
        {
            var path = Path.Combine(directory, name);
            if (!checking) File.WriteAllBytes(path, bytes);
            else if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length ||
                     !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException($"Missing or mismatched SMT artifact: {name}");
        }

        using var replay = SmtSession.Start(solver, timeoutMs);
        var irHash = OrgBundle.ComputeIrSha256(spec);
        var queries = new List<Query>();
        foreach (var problem in _problems)
        {
            // Check consistency with the hypotheses enabled, including peer guarantees for entailment.
            foreach (var expected in new[] { "sat", "unsat" })
            {
                var stem = $"{queries.Count:D4}-{expected}";
                var file = stem + ".smt2";
                var violation = expected == "sat" ? null : problem.Violation;
                var body = Body(problem.Premises, violation);
                var smt = QueryBytes(problem.Premises, violation);
                var hash = Hash(smt);
                WriteOrCompare(file, smt);
                replay.Replay(body, expected, file);
                string? proof = null;
                string? proofHash = null;
                if (satWitness && expected == "sat")
                {
                    proof = stem + ".witness.json";
                    var path = Path.Combine(directory, proof);
                    var witness = new SatWitness(problem.Premises, file, hash, irHash);
                    var bytes = checking ? File.ReadAllBytes(path) : witness.Create(replay);
                    witness.Check(bytes);
                    if (!checking) File.WriteAllBytes(path, bytes);
                    proofHash = Hash(bytes);
                }
                else if (alethe && expected == "unsat")
                {
                    proof = stem + ".alethe";
                    var path = Path.Combine(directory, proof);
                    var bytes = AletheProof.Check(smt, checking ? File.ReadAllBytes(path) : null, timeoutMs);
                    if (!checking) File.WriteAllBytes(path, bytes);
                    proofHash = Hash(bytes);
                }
                queries.Add(new(problem.Kind, problem.Subjects, problem.Site, file, expected, hash, proof, proofHash));
            }
        }
        WriteOrCompare("manifest.json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "aorg-smt-v1", ir_sha256 = irHash,
            mode = (alethe, satWitness) switch
            {
                (true, true) => "alethe+sat-witness",
                (false, true) => "sat-witness",
                (true, false) => "alethe",
                _ => "replay"
            },
            queries
        }, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
        if (checking && Directory.EnumerateFileSystemEntries(directory).Count() != 1 + queries.Count + queries.Count(q => q.Proof is not null))
            throw new InvalidDataException("Unexpected files in SMT artifact directory.");
        return report;
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
