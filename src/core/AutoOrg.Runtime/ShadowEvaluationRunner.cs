using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record ShadowComparisonRecord(
    DateTimeOffset TimestampUtc,
    string CorrelationId,
    string EnvelopeId,
    string ActorName,
    string Key,
    string MsgType,
    string PrimaryLawSha256,
    string CandidateLawSha256,
    string PrimaryOutcome,
    string ShadowOutcome,
    IReadOnlyList<string> PrimaryDecisions,
    IReadOnlyList<string> ShadowDecisions,
    IReadOnlyList<string> PrimaryOutboxIntents,
    IReadOnlyList<string> ShadowOutboxIntents,
    bool Diverged);

/// <summary>
/// Zero-side-effect Canary &amp; Shadow Evaluation runner for `OrgFabricEngine`:
/// Replays each committed actor turn's pre-turn state, envelope, and already-recorded pre-commit `EffectResults`
/// through a candidate `OrgBundle` or `[tunables]` profile (zero extra LLM/judge calls, zero shadow outbox execution!),
/// emits an `org.shadow` OpenTelemetry span, and appends structured divergence records to JSONL.
/// </summary>
public sealed class ShadowEvaluationRunner
{
    private readonly OrgBundle _candidateBundle;
    private readonly OrgStepKernel _shadowKernel;
    private readonly Dictionary<string, ActorDecl> _shadowActors;
    private readonly string? _divergenceLogPath;
    private readonly double _sampleRate;
    private readonly object _logLock = new();
    private readonly List<ShadowComparisonRecord> _records = [];

    public string CandidateLawSha256 => _candidateBundle.LawSha256;
    public IReadOnlyList<ShadowComparisonRecord> Records { get { lock (_logLock) return _records.ToList(); } }

    public ShadowEvaluationRunner(
        OrgBundle primaryBundle,
        ShadowBindingEntry binding,
        string? baseDirectory = null,
        ProofPolicy proofPolicy = ProofPolicy.DevBfs,
        ProofTrustOptions? proofTrust = null)
    {
        var root = baseDirectory ?? Directory.GetCurrentDirectory();
        if (!string.IsNullOrWhiteSpace(binding.BundlePath))
        {
            var bpath = Path.IsPathRooted(binding.BundlePath)
                ? binding.BundlePath
                : Path.GetFullPath(Path.Combine(root, binding.BundlePath));
            _candidateBundle = OrgBundle.FromManifestJson(File.ReadAllText(bpath), proofPolicy, proofTrust);
        }
        else
        {
            _candidateBundle = primaryBundle;
        }

        IReadOnlyDictionary<string, double>? shadowTunables = null;
        if (!string.IsNullOrWhiteSpace(binding.TunablesFile))
        {
            var tpath = Path.IsPathRooted(binding.TunablesFile)
                ? binding.TunablesFile
                : Path.GetFullPath(Path.Combine(root, binding.TunablesFile));
            var parsed = OrgBindingsLoader.LoadFile(tpath);
            OrgBindingsLoader.ValidateAgainstSpec(parsed, _candidateBundle.Spec);
            shadowTunables = parsed.Tunables;
        }

        _shadowKernel = new OrgStepKernel(_candidateBundle.Spec, shadowTunables);
        _shadowActors = _candidateBundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _sampleRate = Math.Clamp(binding.SampleRate, 0.0, 1.0);
        if (!string.IsNullOrWhiteSpace(binding.DivergenceLogPath))
        {
            _divergenceLogPath = Path.IsPathRooted(binding.DivergenceLogPath)
                ? binding.DivergenceLogPath
                : Path.GetFullPath(Path.Combine(root, binding.DivergenceLogPath));
            Directory.CreateDirectory(Path.GetDirectoryName(_divergenceLogPath)!);
        }
    }

    /// <param name="rebasedStates">
    /// For a reentrant turn, the state it continued from after each effect. Turns that interleaved may have changed it, and the
    /// candidate has to see the same.
    /// </param>
    public ShadowComparisonRecord? EvaluateTurn(
        string primaryLawSha256,
        string actorName,
        string key,
        ActorInstanceState preTurnState,
        OrgEnvelope env,
        IReadOnlyList<object?> recordedEffectResults,
        StepOutcome primaryOutcome,
        IReadOnlyList<ActorInstanceState>? rebasedStates = null)
    {
        if (_sampleRate <= 0.0) return null;
        if (_sampleRate < 1.0 && Random.Shared.NextDouble() > _sampleRate) return null;
        if (!_shadowActors.TryGetValue(actorName, out var shadowActor)) return null;

        using var activity = OrgTelemetry.Source.StartActivity("org.shadow");
        activity?.SetTag("org.correlation_id", env.CorrelationId);
        activity?.SetTag("org.actor", actorName);
        activity?.SetTag("org.shadow.primary_law", primaryLawSha256);
        activity?.SetTag("org.shadow.candidate_law", _candidateBundle.LawSha256);

        StepOutcome shadowOutcome;
        try
        {
            var session = _shadowKernel.BeginTurn(shadowActor, key, preTurnState.Clone(), env);
            var step = session.Advance();
            int idx = 0;
            while (step is NeedPreCommitEffect need)
            {
                if (idx >= recordedEffectResults.Count)
                {
                    step = new ContractViolation("SHADOW_MISSING_EFFECT", $"Candidate requested extra pre-commit effect #{idx + 1} ({need.Effect.GetType().Name}) not recorded on primary turn.");
                    break;
                }
                if (idx < rebasedStates?.Count) session.RebaseState(rebasedStates[idx].Clone());
                step = session.Resume(need.ContinuationId, recordedEffectResults[idx++]);
            }
            shadowOutcome = step;
        }
        catch (Exception ex)
        {
            shadowOutcome = new ContractViolation("SHADOW_ERR", ex.Message);
        }

        var primDecs = ExtractDecisions(primaryOutcome);
        var shadDecs = ExtractDecisions(shadowOutcome);
        var primOut = ExtractOutboxIntents(primaryOutcome);
        var shadOut = ExtractOutboxIntents(shadowOutcome);
        bool diverged = !string.Equals(primaryOutcome.GetType().Name, shadowOutcome.GetType().Name, StringComparison.Ordinal)
                        || !primDecs.SequenceEqual(shadDecs, StringComparer.Ordinal)
                        || !primOut.SequenceEqual(shadOut, StringComparer.Ordinal);

        activity?.SetTag("org.shadow.diverged", diverged);
        activity?.SetTag("org.shadow.primary_outcome", primaryOutcome.GetType().Name);
        activity?.SetTag("org.shadow.candidate_outcome", shadowOutcome.GetType().Name);

        var rec = new ShadowComparisonRecord(
            DateTimeOffset.UtcNow,
            env.CorrelationId,
            env.EnvelopeId,
            actorName,
            key,
            env.MsgType,
            primaryLawSha256,
            _candidateBundle.LawSha256,
            primaryOutcome.GetType().Name,
            shadowOutcome.GetType().Name,
            primDecs,
            shadDecs,
            primOut,
            shadOut,
            diverged);

        lock (_logLock)
        {
            _records.Add(rec);
            if (_divergenceLogPath is not null)
                File.AppendAllText(_divergenceLogPath, JsonSerializer.Serialize(rec) + Environment.NewLine);
        }
        return rec;
    }

    private static List<string> ExtractDecisions(StepOutcome o)
        => o is Committed c
            ? c.DecisionsEvaluated.Select(d => $"{d.DecisionName}={d.ResultSummary}").ToList()
            : [];

    private static List<string> ExtractOutboxIntents(StepOutcome o)
        => o is Committed c
            ? c.Outbox.Select(FormatIntent).ToList()
            : [];

    private static string FormatIntent(OutboxEffect eff) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => $"irreversible_tool:{irr.ToolName}.{irr.OpName}",
        EmitMessageOutbox em => $"emit:{em.Target}:{em.MsgType}",
        RoleTaskOutbox rt => $"assign_role_task:{rt.RoleName}:{rt.TaskName}:{rt.BoundHash}",
        EscalateOutbox esc => $"escalate:{esc.RoleName}",
        AppendMemoryOutbox am => $"append_memory:{am.MemoryName}",
        CurateMemoryOutbox cm => $"curate_memory:{cm.MemoryName}",
        _ => eff.GetType().Name
    };
}
