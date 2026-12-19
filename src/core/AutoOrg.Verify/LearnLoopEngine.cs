using System.Globalization;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record ReplayTraceRecord(
    string EnvelopeId,
    string CorrelationId,
    string Sender,
    string Target,
    string MsgType,
    Dictionary<string, object?> Payload,
    List<object?>? EffectResults = null);

public sealed record FrozenEvalLabel(
    string CorrelationId,
    string ExpectedVerdict,
    double Weight = 1.0);

public sealed record CounterfactualDiff(
    string CorrelationId,
    string Expected,
    string BaselineActual,
    string CandidateActual);

public sealed record LearnLoopReport(
    string LearnName,
    IReadOnlyDictionary<string, double> BaselineTunables,
    IReadOnlyDictionary<string, double> CandidateTunables,
    double BaselineScore,
    double CandidateScore,
    int TotalLabeled,
    int BaselineMatches,
    int CandidateMatches,
    bool ZeroContractViolations,
    IReadOnlyList<CounterfactualDiff> Diffs);

/// <summary>
/// Bounded Counterfactual Replay Optimizer ("Plasticity Inside Proof"):
/// Replays historical flight traces against a frozen labeled evaluator, searching candidate `[tunables]`
/// strictly clamped inside `.aorg`-verified `tunable(default, min..max)` bounds with zero LLM calls.
/// </summary>
public static class LearnLoopEngine
{
    public static List<ReplayTraceRecord> LoadTraces(string path)
    {
        var raw = File.ReadAllText(path).Trim();
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        if (raw.StartsWith('['))
            return JsonSerializer.Deserialize<List<ReplayTraceRecord>>(raw, opts) ?? [];

        var list = new List<ReplayTraceRecord>();
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var rec = JsonSerializer.Deserialize<ReplayTraceRecord>(trimmed, opts);
            if (rec is not null) list.Add(rec);
        }
        return list;
    }

    public static List<FrozenEvalLabel> LoadFrozenLabels(string path) => ParseFrozenLabels(File.ReadAllText(path));

    internal static List<FrozenEvalLabel> ParseFrozenLabels(string source, bool strict = false)
    {
        var raw = source.Trim();
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, AllowDuplicateProperties = !strict };
        if (raw.StartsWith('['))
            return JsonSerializer.Deserialize<List<FrozenEvalLabel>>(raw, opts) ?? [];

        var list = new List<FrozenEvalLabel>();
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var rec = JsonSerializer.Deserialize<FrozenEvalLabel>(trimmed, opts);
            if (rec is not null) list.Add(rec);
            else if (strict) throw new JsonException("Null objective label.");
        }
        return list;
    }

    public static LearnLoopReport Optimize(
        OrgSpec spec,
        IReadOnlyList<ReplayTraceRecord> traces,
        IReadOnlyList<FrozenEvalLabel> labels,
        IReadOnlyDictionary<string, double>? baselineOverrides = null,
        LearnDecl? learnDecl = null)
    {
        var bounds = OrgBindingsLoader.ExtractTunableBounds(spec);
        var targets = learnDecl is not null && learnDecl.Targets.Count > 0
            ? learnDecl.Targets.Where(bounds.ContainsKey).ToList()
            : bounds.Keys.ToList();

        var step = learnDecl is not null && learnDecl.StepSize > 0 ? learnDecl.StepSize : 0.05;

        var baseline = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (k, b) in bounds)
        {
            var v = baselineOverrides is not null && baselineOverrides.TryGetValue(k, out var ov) ? ov : b.DefaultVal;
            baseline[k] = Math.Clamp(v, b.MinVal, b.MaxVal);
        }

        var (baseScore, baseMatches, baseViolations, baseOutcomes) = EvaluateProfile(spec, traces, labels, baseline);
        var best = new Dictionary<string, double>(baseline, StringComparer.Ordinal);
        double bestScore = baseScore;
        int bestMatches = baseMatches;
        bool bestZeroViol = baseViolations == 0;
        var bestOutcomes = baseOutcomes;

        // Coordinate-ascent search strictly inside proven [MinVal, MaxVal] intervals
        for (int pass = 0; pass < 2; pass++)
        {
            bool improved = false;
            foreach (var key in targets)
            {
                var b = bounds[key];
                var grid = BuildGrid(b.MinVal, b.MaxVal, step, best[key]);
                foreach (var val in grid)
                {
                    var trial = new Dictionary<string, double>(best, StringComparer.Ordinal) { [key] = val };
                    var (score, matches, viols, outcomes) = EvaluateProfile(spec, traces, labels, trial);
                    if (viols == 0 && (!bestZeroViol || score > bestScore + 1e-9))
                    {
                        best = trial;
                        bestScore = score;
                        bestMatches = matches;
                        bestZeroViol = true;
                        bestOutcomes = outcomes;
                        improved = true;
                    }
                }
            }
            if (!improved) break;
        }

        var diffs = new List<CounterfactualDiff>();
        foreach (var lbl in labels)
        {
            var bAct = baseOutcomes.GetValueOrDefault(lbl.CorrelationId, "(none)");
            var cAct = bestOutcomes.GetValueOrDefault(lbl.CorrelationId, "(none)");
            if (!string.Equals(bAct, cAct, StringComparison.Ordinal))
                diffs.Add(new CounterfactualDiff(lbl.CorrelationId, lbl.ExpectedVerdict, bAct, cAct));
        }

        return new LearnLoopReport(
            learnDecl?.Name ?? "DefaultLearn",
            baseline,
            best,
            Math.Round(baseScore, 4),
            Math.Round(bestScore, 4),
            labels.Count,
            baseMatches,
            bestMatches,
            bestZeroViol,
            diffs);
    }

    public static string RenderTunablesToml(IReadOnlyDictionary<string, double> tunables)
    {
        var lines = new List<string> { "[tunables]" };
        foreach (var (k, v) in tunables.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            lines.Add($"\"{k}\" = {v.ToString("0.####", CultureInfo.InvariantCulture)}");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static List<double> BuildGrid(double minVal, double maxVal, double step, double current)
    {
        var lo = Math.Min(minVal, maxVal);
        var hi = Math.Max(minVal, maxVal);
        var set = new SortedSet<double> { Math.Round(lo, 6), Math.Round(hi, 6), Math.Round(Math.Clamp(current, lo, hi), 6) };
        if (step > 0 && hi > lo)
        {
            const int maxPoints = 200;
            double rawSteps = Math.Ceiling((hi - lo) / step);
            int steps = rawSteps > maxPoints ? maxPoints : (int)rawSteps;
            double effectiveStep = rawSteps > maxPoints ? (hi - lo) / maxPoints : step;
            for (int i = 0; i <= steps; i++)
            {
                var v = Math.Min(hi, lo + i * effectiveStep);
                set.Add(Math.Round(v, 6));
            }
        }
        return set.ToList();
    }

    private static (double WeightedAccuracy, int ExactMatches, int ContractViolations, Dictionary<string, string> Outcomes)
        EvaluateProfile(
            OrgSpec spec,
            IReadOnlyList<ReplayTraceRecord> traces,
            IReadOnlyList<FrozenEvalLabel> labels,
            IReadOnlyDictionary<string, double> tunables)
    {
        var kernel = new OrgStepKernel(spec, tunables);
        var states = new Dictionary<string, ActorInstanceState>(StringComparer.Ordinal);
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        int violations = 0;

        var queue = new Queue<(OrgEnvelope Env, IReadOnlyList<object?>? Effects)>();
        foreach (var entry in traces)
        {
            var normPayload = entry.Payload.ToDictionary(p => p.Key, p => Unwrap(p.Value), StringComparer.Ordinal);
            queue.Enqueue((
                new OrgEnvelope(entry.EnvelopeId, entry.CorrelationId, entry.Sender, entry.Target, entry.MsgType, normPayload),
                entry.EffectResults));
        }

        while (queue.Count > 0)
        {
            var (env, effList) = queue.Dequeue();
            var actor = spec.Actors.FirstOrDefault(a => a.Name == env.Target);
            if (actor is null) continue;
            var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
            var skey = $"{actor.Name}::{key}";
            if (!states.TryGetValue(skey, out var st)) st = ActorInstanceState.CreateInitial(actor);

            var session = kernel.BeginTurn(actor, key, st, env);
            var step = session.Advance();
            int effIdx = 0;
            while (step is NeedPreCommitEffect need)
            {
                var val = effList is not null && effIdx < effList.Count
                    ? Unwrap(effList[effIdx++])
                    : null;
                step = session.Resume(need.ContinuationId, val);
            }

            if (step is Committed c)
            {
                states[skey] = c.NewState;
                if (SelectVerdict(c, outcomes.GetValueOrDefault(env.CorrelationId)) is { } verdict)
                    outcomes[env.CorrelationId] = verdict;
                foreach (var unstashed in c.UnstashedToReplay)
                    queue.Enqueue((unstashed, null));
            }
            else if (step is Stashed s)
            {
                states[skey] = s.UpdatedState;
            }
            else if (step is ContractViolation)
            {
                violations++;
            }
        }

        double totalWeight = labels.Sum(l => Math.Max(0.0, l.Weight));
        double matchedWeight = 0.0;
        int exactMatches = 0;
        foreach (var lbl in labels)
        {
            if (outcomes.TryGetValue(lbl.CorrelationId, out var actual)
                && string.Equals(actual, lbl.ExpectedVerdict, StringComparison.OrdinalIgnoreCase))
            {
                exactMatches++;
                matchedWeight += Math.Max(0.0, lbl.Weight);
            }
        }

        double score = totalWeight > 0 ? matchedWeight / totalWeight : 0.0;
        return (score, exactMatches, violations, outcomes);
    }

    internal static string? SelectVerdict(Committed turn, string? previous)
    {
        if (turn.DecisionsEvaluated.Count > 0) return turn.DecisionsEvaluated[^1].ResultSummary;
        if (previous is not null) return previous;
        var output = turn.Outbox.OfType<EmitMessageOutbox>().FirstOrDefault(e => e.Target == ExternalIngressGuard.ExternalTarget);
        return output?.Payload.GetValueOrDefault("status")?.ToString() ?? output?.MsgType;
    }

    private static object? Unwrap(object? v) => v is JsonElement je
        ? je.ValueKind switch
        {
            JsonValueKind.String => je.GetString(),
            JsonValueKind.Number => je.TryGetInt32(out var iv) ? iv : je.TryGetInt64(out var lv) ? lv : je.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Array => je.EnumerateArray().Select(item => Unwrap(item)).ToList(),
            JsonValueKind.Object => je.EnumerateObject().ToDictionary(p => p.Name, p => Unwrap(p.Value), StringComparer.Ordinal),
            _ => je.GetRawText()
        }
        : v;
}
