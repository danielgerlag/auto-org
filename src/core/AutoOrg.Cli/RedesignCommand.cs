using System.Globalization;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Verify.Redesign;

namespace AutoOrg.Cli;

/// <summary>`aorg redesign` — approval-gated structural redesign from measured performance.</summary>
internal static class RedesignCommand
{
    public const string Usage =
        "aorg redesign propose <spec.aorg> --space <space.json> --trace <flight.jsonl> [--labels <eval.jsonl>] [--bindings <toml>] [--proposed-by <id>] [-o <proposal.json>] [--json]\n" +
        "  Search the structural alternatives the space permits (routes, delegates, reviewers, escalations). A candidate must\n" +
        "  replay the history conclusively and beat the baseline on the frozen objective, keep the protected surface unchanged,\n" +
        "  and pass the baseline's verify blocks and mutation testing. Exit 2 when no candidate passes every gate.\n" +
        "aorg redesign show <proposal.json>\n" +
        "  Print a proposal's changes, evidence, source diff and digest for review.\n" +
        "aorg redesign approve <proposal.json> --key <approver.key.pem> --approver <id> --role <Role> [--expires-in 72h] -o <approval.json>\n" +
        "  Sign an approval bound to the exact proposal digest (keys from `aorg keygen`). The proposer cannot approve.\n" +
        "aorg redesign promote <spec.aorg> --proposal <proposal.json> --approval <approval.json> --trust <Role>=<pub.pem>... [-o <file.aorg>]\n" +
        "      [--space <space.json>] [--trace <flight.jsonl>] [--labels <eval.jsonl>] [--bindings <toml>]\n" +
        "  Check the approval (trusted key for the role, unexpired, not self-approved), re-run the search over the pinned inputs,\n" +
        "  and write the candidate only if it is exactly what was approved and the spec has not changed. No deployment happens.";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length < 2)
        {
            stderr.WriteLine(Usage);
            return 1;
        }
        try
        {
            // A misspelled output option must never turn an export into an in-place promotion.
            string[] allowed = args[0] switch
            {
                "propose" => ["--space", "--trace", "--labels", "--bindings", "--proposed-by", "--out", "--json"],
                "approve" => ["--key", "--approver", "--role", "--expires-in", "--out"],
                "promote" => ["--proposal", "--approval", "--trust", "--out", "--space", "--trace", "--labels", "--bindings"],
                _ => []
            };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "-o") args[i] = "--out";
                var flag = args[i];
                if (!allowed.Contains(flag)) return Fail(stderr, $"Unexpected argument '{flag}' for redesign {args[0]}.");
                if (!seen.Add(flag) && flag != "--trust") return Fail(stderr, $"Duplicate option '{flag}'.");
                if (flag == "--json") continue;
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-'))
                    return Fail(stderr, $"Missing value for {flag}.");
            }
            return args[0] switch
            {
                "propose" => Propose(args[1..], stdout, stderr),
                "show" => Show(args[1..], stdout),
                "approve" => Approve(args[1..], stdout, stderr),
                "promote" => Promote(args[1..], stdout, stderr),
                _ => Fail(stderr, $"Unknown redesign subcommand '{args[0]}'.\n{Usage}")
            };
        }
        catch (RedesignException ex)
        {
            stderr.WriteLine($"redesign: {ex.Message}");
            return 1;
        }
    }

    private static int Propose(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var space = Opt(args, "--space");
        var trace = Opt(args, "--trace");
        if (space is null || trace is null) return Fail(stderr, "propose requires --space <space.json> and --trace <flight.jsonl>.");
        bool json = args.Contains("--json");
        var outPath = Opt(args, "--out");

        var result = RedesignEngine.Propose(new RedesignRequest(
            args[0], space, trace, Opt(args, "--labels"), Opt(args, "--bindings"),
            Opt(args, "--proposed-by") ?? RedesignEngine.DefaultProposer,
            json ? null : m => stdout.WriteLine($"  {m}")));

        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                proposed = result.Proposal is not null,
                proposalSha256 = result.Proposal is { } p ? RedesignEngine.Digest(p) : null,
                baseline = result.Baseline,
                candidate = result.Proposal?.Candidate,
                changes = result.Proposal?.Changes,
                search = result.Search
            }, RedesignApproval.Json));
        }
        else
        {
            stdout.WriteLine($"Baseline: {RedesignEngine.Pct(result.Baseline.Score)} ({result.Baseline.Matches}/{result.Baseline.Labeled}) | " +
                             $"{result.Baseline.Verification?.Proved.Count} proved | mutation {result.Baseline.Mutation?.Score}%");
            stdout.WriteLine($"Candidates ({result.Search.Count}):");
            foreach (var c in result.Search)
            {
                var what = string.Join(", ", c.Changes.Select(x => $"{x.Slot}: {x.From} -> {x.To}"));
                var score = c.Score is double s ? RedesignEngine.Pct(s) : "-";
                stdout.WriteLine($"  [{c.Status}] {score,6}  {what}{(c.Detail is null ? "" : $"\n      {c.Detail}")}");
            }
        }

        if (result.Proposal is null)
        {
            stderr.WriteLine("No structural candidate passed every gate; nothing proposed.");
            return 2;
        }
        if (!json) PrintSummary(result.Proposal, stdout);
        if (outPath is not null)
        {
            WriteNew(outPath, JsonSerializer.Serialize(result.Proposal, RedesignApproval.Json));
            if (!json) stdout.WriteLine($"Wrote proposal to {outPath}. Review with `aorg redesign show`, then approve as {result.Proposal.ApprovalRole}.");
        }
        return 0;
    }

    private static int Show(string[] args, TextWriter stdout)
    {
        var proposal = RedesignApproval.LoadProposal(args[0]);
        PrintSummary(proposal, stdout);
        return 0;
    }

    private static int Approve(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var keyPath = Opt(args, "--key");
        var approver = Opt(args, "--approver");
        var role = Opt(args, "--role");
        var outPath = Opt(args, "--out");
        if (keyPath is null || approver is null || role is null || outPath is null)
            return Fail(stderr, "approve requires --key <approver.key.pem> --approver <id> --role <Role> -o <approval.json>.");
        var validity = TimeSpan.FromHours(72);
        if (Opt(args, "--expires-in") is { } raw && !DurationParser.TryParse(raw, out validity))
            return Fail(stderr, $"Invalid --expires-in '{raw}' (e.g. 30m, 72h, 7d).");

        var proposal = RedesignApproval.LoadProposal(args[0]);
        PrintSummary(proposal, stdout);
        using var key = ProofSigning.LoadPrivateKeyPem(File.ReadAllText(keyPath));
        var envelope = RedesignApproval.Approve(proposal, approver, role, key, validity);
        WriteNew(outPath, JsonSerializer.Serialize(envelope, ProofSigning.JsonOptions));
        stdout.WriteLine($"Signed approval by {approver} ({role}, key {ProofSigning.KeyId(key)[..16]}...) to {outPath}; valid for {validity.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)}h.");
        return 0;
    }

    private static int Promote(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var proposalPath = Opt(args, "--proposal");
        var approvalPath = Opt(args, "--approval");
        if (proposalPath is null || approvalPath is null)
            return Fail(stderr, "promote requires --proposal <proposal.json> and --approval <approval.json>.");
        var trusted = new Dictionary<string, IReadOnlyList<ProofVerificationKey>>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] != "--trust") continue;
            var eq = args[i + 1].IndexOf('=');
            if (eq <= 0) return Fail(stderr, "--trust expects <Role>=<pub.pem>.");
            var role = args[i + 1][..eq];
            var key = ProofVerificationKey.FromFile(args[i + 1][(eq + 1)..]);
            trusted[role] = [.. trusted.GetValueOrDefault(role) ?? [], key];
        }

        var receipt = RedesignApproval.Promote(new RedesignPromotionRequest(
            args[0],
            RedesignApproval.LoadProposal(proposalPath),
            RedesignApproval.LoadApproval(approvalPath),
            trusted,
            Opt(args, "--out"),
            Opt(args, "--space"),
            Opt(args, "--trace"),
            Opt(args, "--labels"),
            Opt(args, "--bindings"),
            Progress: m => stdout.WriteLine($"  {m}")));
        stdout.WriteLine($"Promoted {receipt.Changes.Count} structural change(s) to {receipt.WrittenTo}");
        stdout.WriteLine($"  approved by {receipt.Approver} ({receipt.Role}, key {receipt.ApprovalKeyId[..16]}...)");
        stdout.WriteLine($"  proposal {receipt.ProposalSha256[..16]}... candidate {receipt.CandidateSha256[..16]}...");
        stdout.WriteLine("  Nothing was deployed: rebuild and roll out the promoted spec through your normal release process.");
        return 0;
    }

    private static void PrintSummary(RedesignProposal p, TextWriter w)
    {
        w.WriteLine($"Redesign proposal for {p.OrgName} v{p.OrgVersion} (digest {RedesignEngine.Digest(p)})");
        w.WriteLine($"  proposed by {p.ProposedBy}; requires approval from {p.ApprovalRole}");
        w.WriteLine("  Changes:");
        foreach (var c in p.Changes) w.WriteLine($"    {c}");
        w.WriteLine($"  Objective: {RedesignEngine.Pct(p.Baseline.Score)} -> {RedesignEngine.Pct(p.Candidate.Score)} " +
                    $"({p.Baseline.Matches} -> {p.Candidate.Matches} of {p.Candidate.Labeled} labels, frozen {p.Inputs.Objective.Path} sha256 {p.Inputs.Objective.Sha256[..12]})");
        foreach (var d in p.Diffs)
            w.WriteLine($"    [{d.CorrelationId}] expected={d.Expected} baseline={d.BaselineActual} -> candidate={d.CandidateActual}");
        if (p.Candidate.Verification is { } v)
            w.WriteLine($"  Verification: {v.Tier}, {v.Proved.Count} proved ({string.Join(", ", v.Proved)}), {v.States} states, bounded");
        if (p.Candidate.Mutation is { } m)
            w.WriteLine($"  Mutation testing: {m.Score}% ({m.Killed}/{m.Total} killed; baseline {p.Baseline.Mutation?.Score}%)");
        w.WriteLine($"  Protected surface sha256 {p.ProtectedSha256[..16]}... unchanged; baseline sha256 {p.Inputs.Spec.Sha256[..16]}...");
        w.WriteLine($"  {p.Assurance}");
        w.WriteLine("  Source diff:");
        foreach (var line in Diff(p)) w.WriteLine($"    {line}");
    }

    private static IEnumerable<string> Diff(RedesignProposal p)
    {
        var candidate = p.CandidateSource.Replace("\r\n", "\n").Split('\n');
        foreach (var c in p.Changes.OrderBy(c => c.Line))
            foreach (var line in c.ResponseHandlerLines.Prepend(c.Line))
                if (line >= 1 && line <= candidate.Length)
                    yield return $"{line,4}: {candidate[line - 1].Trim()}    // {c.Slot}: was {c.From}";
    }

    private static string? Opt(string[] args, string flag)
    {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void WriteNew(string path, string json)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using var file = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file);
        writer.Write(json);
    }

    private static int Fail(TextWriter stderr, string message)
    {
        stderr.WriteLine(message);
        return 1;
    }
}
