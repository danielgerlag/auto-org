using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Verify.Redesign;

public sealed record RedesignInput(string Path, string Sha256);

public sealed record RedesignInputs(
    RedesignInput Spec,
    RedesignInput Space,
    RedesignInput Trace,
    RedesignInput Objective,
    RedesignInput? Bindings);

/// <summary>Bounded verification evidence: exhaustive only within each `verify` block's declared bounds.</summary>
public sealed record RedesignVerification(
    string Tier,
    int States,
    int Transitions,
    IReadOnlyList<string> Proved,
    IReadOnlyList<string> Vacuous,
    bool Truncated);

public sealed record RedesignMutation(int Total, int Killed, int Survived, double? Score);

public sealed record RedesignEvidence(
    double Score,
    int Matches,
    int Labeled,
    int Turns,
    RedesignVerification? Verification,
    RedesignMutation? Mutation);

public sealed record RedesignCandidateResult(
    IReadOnlyList<RedesignChange> Changes,
    double? Score,
    string Status,
    string? Detail);

/// <summary>
/// A reviewable structural redesign. Every input is pinned by SHA-256; <see cref="CandidateSource"/> is the complete
/// proposed `.aorg`. Its canonical digest (<see cref="RedesignEngine.Digest"/>) is what an approval signs.
/// </summary>
public sealed record RedesignProposal(
    string Schema,
    string OrgName,
    string OrgVersion,
    string ProposedBy,
    string ApprovalRole,
    RedesignInputs Inputs,
    string ProtectedSha256,
    string BaselineIrSha256,
    string CandidateIrSha256,
    IReadOnlyList<RedesignChange> Changes,
    string CandidateSha256,
    string CandidateSource,
    RedesignEvidence Baseline,
    RedesignEvidence Candidate,
    IReadOnlyList<CounterfactualDiff> Diffs,
    IReadOnlyList<RedesignCandidateResult> Search,
    string Assurance)
{
    public const string SchemaV1 = "autoorg.redesign.proposal/v1";
}

public sealed record RedesignRequest(
    string SpecPath,
    string SpacePath,
    string TracePath,
    string? LabelsPath = null,
    string? BindingsPath = null,
    string ProposedBy = RedesignEngine.DefaultProposer,
    Action<string>? Progress = null);

/// <summary>Outcome of a search. <see cref="Proposal"/> is null when no candidate passed every gate.</summary>
public sealed record RedesignResult(
    RedesignProposal? Proposal,
    RedesignEvidence Baseline,
    IReadOnlyList<RedesignCandidateResult> Search);

public static class RedesignCandidateStatus
{
    public const string Selected = "selected";
    public const string InvalidEdit = "rejected:invalid-edit";
    public const string Inconclusive = "rejected:replay-inconclusive";
    public const string ContractViolation = "rejected:contract-violation";
    public const string NoImprovement = "rejected:no-improvement";
    public const string Regression = "rejected:regression";
    public const string Verification = "rejected:verification";
    public const string WeakerEvidence = "rejected:weaker-evidence";
    public const string Mutation = "rejected:mutation";
    public const string NotChecked = "not-checked:lower-ranked";
}

/// <summary>
/// `aorg redesign`: a deterministic search over the structural alternatives a human-authored <see cref="RedesignSpace"/>
/// permits. Each candidate is derived from the original source, must be exactly the baseline plus the permitted edits,
/// must leave the protected surface (verify blocks, roles, approvals, policies, learn blocks, contract) untouched, must
/// replay the recorded history conclusively with a measurable improvement against a frozen objective, and must pass the
/// baseline's own `verify` blocks (exhaustive bounded model checking, decision proofs, vacuity) and spec mutation testing
/// at least as well as the baseline. Any missing or inconclusive evidence fails closed.
/// </summary>
public static class RedesignEngine
{
    public const string DefaultProposer = "aorg-redesign";

    private static readonly JsonSerializerOptions DigestJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string Digest(RedesignProposal proposal) =>
        CanonicalJson.Sha256(JsonSerializer.SerializeToElement(proposal, DigestJson));

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>Include verification inputs and bounds, not just the runtime's upgrade hashes.</summary>
    public static string ProtectedSha256(OrgSpec spec) => OrgBundle.ComputeIrSha256(spec with { Actors = [], Decisions = [] });

    public static RedesignResult Propose(RedesignRequest request)
    {
        void Log(string m) => request.Progress?.Invoke(m);
        if (string.IsNullOrWhiteSpace(request.ProposedBy)) throw new RedesignException("A proposer identity is required.");

        var specFull = Path.GetFullPath(request.SpecPath);
        var specDir = Path.GetDirectoryName(specFull)!;
        var specBytes = ReadInput(specFull, "spec");
        var source = Text(specBytes);
        var baseline = AorgParser.Parse(source, specDir);
        var errors = StaticAnalyzer.Analyze(baseline).Where(d => d.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0)
            throw new RedesignException($"Baseline has static errors: {string.Join("; ", errors.Select(e => $"{e.Code}: {e.Message}"))}");
        if (!baseline.Verifications.Any(v => v.BoundedClaims().Any()))
            throw new RedesignException("Baseline declares no bounded `verify` properties; there are no protected guarantees to preserve.");

        var spaceFull = Path.GetFullPath(request.SpacePath);
        var spaceBytes = ReadInput(spaceFull, "redesign space");
        var space = RedesignSpace.Parse(Text(spaceBytes));
        if (baseline.Roles.All(r => r.Name != space.ApprovalRole))
            throw new RedesignException($"`approvalRole` '{space.ApprovalRole}' is not a declared role of {baseline.Name}.");
        foreach (var l in baseline.LearnLoops)
            if (l.RequireApprovalRole is { } required && required != space.ApprovalRole)
                throw new RedesignException($"learn block `{l.Name}` requires approval from {required}; the space names {space.ApprovalRole}.");

        var slots = RedesignSites.Resolve(baseline, source, space);
        long combos = 1;
        foreach (var s in slots)
        {
            combos *= s.Options.Count + 1;
            if (combos - 1 > space.MaxCandidates)
                throw new RedesignException($"The space permits more than {space.MaxCandidates} candidates; narrow it or raise `maxCandidates`.");
        }

        var objectiveFull = ResolveObjective(baseline, specDir, request.LabelsPath);
        var traceFull = Path.GetFullPath(request.TracePath);
        if (SamePath(objectiveFull, traceFull))
            throw new RedesignException("The objective must be independent of the replayed history (labels and trace are the same file).");
        var traceBytes = ReadInput(traceFull, "trace");
        var objectiveBytes = ReadInput(objectiveFull, "objective");
        var trace = CounterfactualComparer.ParseTrace(Text(traceBytes));
        if (trace.MalformedLines > 0)
            throw new RedesignException($"Malformed trace record(s): {string.Join(", ", trace.MalformedLineNumbers)}.");
        if (trace.Truncated)
            throw new RedesignException($"The trace exceeds the {trace.Records.Count}-record replay limit. Supply a complete, smaller recording.");
        var traces = trace.Records;
        var labels = LoadOrFail(() => LearnLoopEngine.ParseFrozenLabels(Text(objectiveBytes), strict: true), "objective");
        ValidateEvidence(baseline, traces, labels);

        RedesignInput? bindingsInput = null;
        IReadOnlyDictionary<string, double>? tunables = null;
        if (request.BindingsPath is not null)
        {
            var bindingsFull = Path.GetFullPath(request.BindingsPath);
            var bindingsBytes = ReadInput(bindingsFull, "bindings");
            bindingsInput = new(Rel(specDir, bindingsFull), Sha256Hex(bindingsBytes));
            var cfg = OrgBindingsLoader.ParseRaw(Text(bindingsBytes));
            OrgBindingsLoader.ValidateAgainstSpec(cfg, baseline);
            tunables = cfg.Tunables;
        }

        var inputs = new RedesignInputs(
            new(Rel(specDir, specFull), Sha256Hex(specBytes)),
            new(Rel(specDir, spaceFull), Sha256Hex(spaceBytes)),
            new(Rel(specDir, traceFull), Sha256Hex(traceBytes)),
            new(Rel(specDir, objectiveFull), Sha256Hex(objectiveBytes)),
            bindingsInput);
        var protectedSha = ProtectedSha256(baseline);
        var baselineIr = OrgBundle.ComputeIrSha256(baseline);

        Log($"Replaying {traces.Count} recorded turn(s) against {labels.Count} frozen label(s)...");
        var baseReplay = CounterfactualComparer.ReplayStructural(baseline, baseline, traces, labels, tunables);
        if (baseReplay.Inconclusive.Count > 0)
            throw new RedesignException("Baseline replay is inconclusive (stale or incomplete history): " +
                string.Join("; ", baseReplay.Inconclusive.Select(kv => $"{kv.Key}: {kv.Value}")));
        if (baseReplay.Violations.Count > 0)
            throw new RedesignException($"Baseline replay hit contract violations; the history does not fit this spec: {string.Join("; ", baseReplay.Violations)}");

        Log("Verifying baseline (bounded model checking + mutation testing)...");
        var baseVerification = Certify(baseline, out var baseFailure)
            ?? throw new RedesignException($"Baseline does not verify: {baseFailure}");
        var baseMutation = Mutate(baseline, out var baseMutationFailure)
            ?? throw new RedesignException($"Baseline mutation testing is inconclusive: {baseMutationFailure}");
        var baseEvidence = new RedesignEvidence(baseReplay.Score, baseReplay.Matches, baseReplay.TotalLabeled, baseReplay.Turns,
            baseVerification, baseMutation);

        var candidates = new List<Candidate>();
        foreach (var choice in Enumerate(slots))
        {
            var changes = choice.Select(c => c.Slot.Change(c.Option)).ToList();
            var cand = new Candidate(changes);
            candidates.Add(cand);
            try
            {
                cand.Source = RedesignSites.ApplyText(source, choice);
                var reparsed = AorgParser.Parse(cand.Source, specDir);
                var expected = RedesignSites.ApplyAst(baseline, choice);
                if (OrgBundle.ComputeIrSha256(reparsed) != OrgBundle.ComputeIrSha256(expected)
                    || OrgBundle.ComputeHashes(reparsed) != OrgBundle.ComputeHashes(expected)
                    || OrgBundle.ComputeIrSha256(reparsed) == baselineIr)
                    throw new RedesignException("edited source does not parse to exactly the permitted structural change");
                if (ProtectedSha256(reparsed) != protectedSha)
                    throw new RedesignException("edit touches the protected surface");
                var diagnostics = StaticAnalyzer.Analyze(reparsed).Where(d => d.Severity == "ERROR").ToList();
                if (diagnostics.Count > 0)
                    throw new RedesignException(string.Join("; ", diagnostics.Select(e => $"{e.Code}: {e.Message}")));
                cand.Spec = reparsed with { Verifications = baseline.Verifications, Assurance = baseline.Assurance };
            }
            catch (Exception ex) when (ex is RedesignException or FormatException or InvalidOperationException)
            {
                cand.Reject(RedesignCandidateStatus.InvalidEdit, ex.Message);
                continue;
            }

            StructuralReplayReport replay;
            try { replay = CounterfactualComparer.ReplayStructural(baseline, cand.Spec, traces, labels, tunables); }
            catch (Exception ex) when (ex is CounterfactualInputException or InvalidOperationException or ArgumentException or FormatException)
            {
                cand.Reject(RedesignCandidateStatus.Inconclusive, $"replay failed: {ex.Message}");
                continue;
            }
            cand.Replay = replay;
            cand.Score = replay.Score;
            if (replay.Violations.Count > 0)
                cand.Reject(RedesignCandidateStatus.ContractViolation, string.Join("; ", replay.Violations));
            else if (replay.Inconclusive.Count > 0)
                cand.Reject(RedesignCandidateStatus.Inconclusive, string.Join("; ", replay.Inconclusive.Select(kv => $"{kv.Key}: {kv.Value}")));
            else if (replay.Score <= baseReplay.Score + space.MinImprovement + 1e-9)
                cand.Reject(RedesignCandidateStatus.NoImprovement,
                    $"score {Pct(replay.Score)} does not exceed baseline {Pct(baseReplay.Score)} + {Pct(space.MinImprovement)}");
            else if (!space.AllowRegressions && Regressions(labels, baseReplay, replay) is { Count: > 0 } lost)
                cand.Reject(RedesignCandidateStatus.Regression, $"newly mismatched: {string.Join(", ", lost)}");
        }

        Candidate? selected = null;
        foreach (var cand in candidates.Where(c => c.Status is null)
                     .OrderByDescending(c => c.Score)
                     .ThenBy(c => c.Changes.Count)
                     .ThenBy(c => string.Join("|", c.Changes.Select(x => $"{x.Slot}={x.To}")), StringComparer.Ordinal))
        {
            if (selected is not null)
            {
                cand.Reject(RedesignCandidateStatus.NotChecked, null);
                continue;
            }
            Log($"Verifying candidate: {string.Join(", ", cand.Changes.Select(c => $"{c.Slot}={c.To}"))}...");
            var verification = Certify(cand.Spec!, out var failure);
            if (verification is null)
            {
                cand.Reject(RedesignCandidateStatus.Verification, failure);
                continue;
            }
            if (WeakerThan(verification, baseVerification) is { } weaker)
            {
                cand.Reject(RedesignCandidateStatus.WeakerEvidence, weaker);
                continue;
            }
            var mutation = Mutate(cand.Spec!, out var mutationFailure);
            if (mutation is null)
            {
                cand.Reject(RedesignCandidateStatus.Mutation, mutationFailure);
                continue;
            }
            if ((long)mutation.Killed * baseMutation.Total < (long)baseMutation.Killed * mutation.Total)
            {
                cand.Reject(RedesignCandidateStatus.Mutation,
                    $"mutation score {mutation.Score}% is below the baseline's {baseMutation.Score}%: the protected properties lose their teeth");
                continue;
            }
            cand.Verification = verification;
            cand.Mutation = mutation;
            cand.Status = RedesignCandidateStatus.Selected;
            selected = cand;
        }

        var search = candidates.Select(c => new RedesignCandidateResult(c.Changes, c.Score, c.Status!, c.Detail)).ToList();
        if (selected is null) return new RedesignResult(null, baseEvidence, search);

        var r = selected.Replay!;
        var diffs = labels
            .Select(l => new CounterfactualDiff(l.CorrelationId, l.ExpectedVerdict,
                baseReplay.Outcomes.GetValueOrDefault(l.CorrelationId, "(none)"), r.Outcomes.GetValueOrDefault(l.CorrelationId, "(none)")))
            .Where(d => d.BaselineActual != d.CandidateActual)
            .ToList();
        var proposal = new RedesignProposal(
            RedesignProposal.SchemaV1,
            baseline.Name,
            baseline.Version,
            request.ProposedBy.Trim(),
            space.ApprovalRole,
            inputs,
            protectedSha,
            baselineIr,
            OrgBundle.ComputeIrSha256(selected.Spec!),
            selected.Changes,
            Sha256Hex(selected.Source!),
            selected.Source!,
            baseEvidence,
            new RedesignEvidence(r.Score, r.Matches, r.TotalLabeled, r.Turns, selected.Verification, selected.Mutation),
            diffs,
            search,
            "Protected properties are checked exhaustively only within each verify block's declared bounds (bounded model " +
            "checking); improvement is measured by deterministic replay of the pinned history against the pinned frozen objective.");
        return new RedesignResult(proposal, baseEvidence, search);
    }

    private static IEnumerable<IReadOnlyList<(ResolvedSlot Slot, string Option)>> Enumerate(IReadOnlyList<ResolvedSlot> slots)
    {
        var idx = new int[slots.Count];
        while (true)
        {
            int i = slots.Count - 1;
            while (i >= 0 && idx[i] == slots[i].Options.Count) idx[i--] = 0;
            if (i < 0) yield break;
            idx[i]++;
            var choice = new List<(ResolvedSlot, string)>();
            for (int k = 0; k < slots.Count; k++)
                if (idx[k] > 0) choice.Add((slots[k], slots[k].Options[idx[k] - 1]));
            yield return choice;
        }
    }

    private static List<string> Regressions(IReadOnlyList<FrozenEvalLabel> labels, StructuralReplayReport before, StructuralReplayReport after)
    {
        bool Match(StructuralReplayReport rep, FrozenEvalLabel l) =>
            rep.Outcomes.TryGetValue(l.CorrelationId, out var v) && string.Equals(v, l.ExpectedVerdict, StringComparison.OrdinalIgnoreCase);
        return labels.Where(l => l.Weight > 0 && Match(before, l) && !Match(after, l)).Select(l => l.CorrelationId).ToList();
    }

    private static RedesignVerification? Certify(OrgSpec spec, out string failure)
    {
        failure = "";
        ProofCertificationResult result;
        try { result = ProofCertifier.Certify(spec, "bfs", failOnVacuity: true); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or FormatException)
        {
            failure = $"verifier error: {ex.Message}";
            return null;
        }
        if (!result.Passed || result.Certificate is not { } cert)
        {
            failure = result.Failures.Count > 0 ? string.Join("; ", result.Failures) : "verification did not pass";
            return null;
        }
        if (cert.Coverage.Truncated || cert.Coverage.DecisionsSkipped != 0)
        {
            failure = "inconclusive verification: truncated state exploration or skipped decision proof";
            return null;
        }
        return new RedesignVerification(
            cert.Tier,
            cert.Coverage.ExploredStates,
            cert.Coverage.TransitionsExplored,
            cert.Properties.Where(p => p.Result == ProofPropertyResults.Proved).Select(p => $"{p.Verify}.{p.Name}".TrimStart('.')).Order(StringComparer.Ordinal).ToList(),
            cert.Coverage.VacuousProperties.Order(StringComparer.Ordinal).ToList(),
            cert.Coverage.Truncated);
    }

    private static string? WeakerThan(RedesignVerification candidate, RedesignVerification baseline)
    {
        if (baseline.Tier == ProofTiers.StrictFormal && candidate.Tier != ProofTiers.StrictFormal)
            return $"proof tier drops from {baseline.Tier} to {candidate.Tier}";
        var lost = baseline.Proved.Except(candidate.Proved, StringComparer.Ordinal).ToList();
        if (lost.Count > 0) return $"no longer proved: {string.Join(", ", lost)}";
        var vacuous = candidate.Vacuous.Except(baseline.Vacuous, StringComparer.Ordinal).ToList();
        return vacuous.Count > 0 ? $"newly vacuous: {string.Join(", ", vacuous)}" : null;
    }

    private static RedesignMutation? Mutate(OrgSpec spec, out string failure)
    {
        failure = "";
        MutationReport report;
        try { report = MutationTester.Run(spec); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or FormatException)
        {
            failure = $"mutation tester error: {ex.Message}";
            return null;
        }
        if (!report.Complete || report.Score is null)
        {
            failure = !report.BaselinePassed
                ? report.BaselineFailure ?? "mutation baseline failed"
                : $"incomplete run ({report.Inconclusive} inconclusive, {report.Unsupported.Count} unsupported of {report.TotalMutants})";
            return null;
        }
        return new RedesignMutation(report.TotalMutants, report.Killed, report.Survived, report.Score);
    }

    private static void ValidateEvidence(OrgSpec spec, IReadOnlyList<ReplayTraceRecord> traces, IReadOnlyList<FrozenEvalLabel> labels)
    {
        if (traces.Count == 0) throw new RedesignException("The trace is empty; there is no history to replay.");
        if (labels.Count == 0) throw new RedesignException("The objective has no labels.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in labels)
        {
            if (l is null || string.IsNullOrWhiteSpace(l.CorrelationId) || string.IsNullOrWhiteSpace(l.ExpectedVerdict))
                throw new RedesignException("Every objective label needs a correlationId and expectedVerdict.");
            if (!double.IsFinite(l.Weight) || l.Weight < 0) throw new RedesignException($"Label {l.CorrelationId} has an invalid weight.");
            if (!seen.Add(l.CorrelationId)) throw new RedesignException($"Label {l.CorrelationId} is duplicated.");
        }
        var total = labels.Sum(l => l.Weight);
        if (total <= 0 || !double.IsFinite(total)) throw new RedesignException("The objective's label weights must have a finite, positive sum.");
        var actors = spec.Actors.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var stimulated = traces.Where(t => !actors.Contains(t.Sender)).Select(t => t.CorrelationId).ToHashSet(StringComparer.Ordinal);
        var missing = labels.Where(l => !stimulated.Contains(l.CorrelationId)).Select(l => l.CorrelationId).ToList();
        if (missing.Count > 0)
            throw new RedesignException($"Missing history: no recorded input for labeled correlation(s) {string.Join(", ", missing)}.");
    }

    private static string ResolveObjective(OrgSpec spec, string specDir, string? labelsPath)
    {
        var evaluators = spec.LearnLoops.Where(l => !string.IsNullOrWhiteSpace(l.FrozenEvaluatorPath))
            .DistinctBy(l => l.FrozenEvaluatorPath).ToList();
        if (evaluators.Count > 1)
            throw new RedesignException("Redesign needs a single frozen objective; the learn blocks specify different evaluators.");
        var learn = evaluators.SingleOrDefault();
        string? declared = null;
        if (learn is not null)
        {
            if (!learn.EvaluatorIsFrozen)
                throw new RedesignException($"learn block `{learn.Name}` does not declare a frozen evaluator; redesign needs a frozen objective.");
            declared = Path.GetFullPath(Path.Combine(specDir, learn.FrozenEvaluatorPath));
        }
        var given = labelsPath is null ? null : Path.GetFullPath(labelsPath);
        if (given is not null && declared is not null && !SamePath(given, declared))
            throw new RedesignException($"--labels {labelsPath} differs from the frozen evaluator `{learn!.FrozenEvaluatorPath}` declared by learn block `{learn.Name}`.");
        return given ?? declared ?? throw new RedesignException("No objective: pass --labels <eval.jsonl> or declare `evaluator: frozen(\"...\")` in a learn block.");
    }

    private static byte[] ReadInput(string path, string what) =>
        File.Exists(path) ? File.ReadAllBytes(path) : throw new RedesignException($"Missing {what} file: {path}");

    private static string Text(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static T LoadOrFail<T>(Func<T> load, string what)
    {
        try { return load(); }
        catch (JsonException ex) { throw new RedesignException($"Malformed {what}: {ex.Message}"); }
    }

    private static string Rel(string baseDir, string full) => Path.GetRelativePath(baseDir, full).Replace('\\', '/');

    public static string Pct(double v) => (v * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private sealed class Candidate(IReadOnlyList<RedesignChange> changes)
    {
        public IReadOnlyList<RedesignChange> Changes { get; } = changes;
        public string? Source { get; set; }
        public OrgSpec? Spec { get; set; }
        public StructuralReplayReport? Replay { get; set; }
        public double? Score { get; set; }
        public RedesignVerification? Verification { get; set; }
        public RedesignMutation? Mutation { get; set; }
        public string? Status { get; set; }
        public string? Detail { get; private set; }

        public void Reject(string status, string? detail)
        {
            Status = status;
            Detail = detail;
        }
    }
}
