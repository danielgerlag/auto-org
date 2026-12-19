using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>Correlation statuses reported by <see cref="CounterfactualComparer"/>.</summary>
public static class CounterfactualStatuses
{
    /// <summary>Both sides were replayed through the kernel with recorded inputs and recorded effect results only.</summary>
    public const string Replayed = "replayed";
    /// <summary>At least one turn needed data the recording does not hold (a new or changed effect request, a changed agent input, ...).</summary>
    public const string Uncertain = "uncertain";
    /// <summary>The candidate cannot accept the recorded traffic (missing actor/message, ACL denial, type mismatch).</summary>
    public const string Incompatible = "incompatible";
    /// <summary>The baseline itself could not be reproduced from the recording (missing effect results, unknown actor).</summary>
    public const string IncompleteTrace = "incomplete_trace";
}

/// <summary>Unit prices used to turn replayed call counts into cost estimates. Unpriced calls are reported, never guessed.</summary>
public sealed record CounterfactualCostModel
{
    /// <summary>USD per judge evaluation, by judge name.</summary>
    public IReadOnlyDictionary<string, double>? JudgeUsd { get; init; }
    /// <summary>USD per agent dispatch (one LLM agent run), by agent name.</summary>
    public IReadOnlyDictionary<string, double>? AgentUsd { get; init; }
    /// <summary>USD per tool call, by tool name. Defaults to each side's declared <c>cost_usd</c>.</summary>
    public IReadOnlyDictionary<string, double>? ToolUsd { get; init; }
    /// <summary>Human minutes per approval (role task); null when unknown.</summary>
    public double? MinutesPerApproval { get; init; }
    /// <summary>Human-readable provenance for the prices, e.g. "mean of 42 recorded JUDGE_EVAL flights".</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];
}

public sealed record CounterfactualOptions
{
    /// <summary>Correlation whose step-by-step side-by-side timeline is returned.</summary>
    public string? FocusCorrelationId { get; init; }
    /// <summary>Tunable overrides active on the baseline (the bindings the recording was made with).</summary>
    public IReadOnlyDictionary<string, double>? BaselineTunables { get; init; }
    /// <summary>Tunable overrides for the candidate. Must lie inside the candidate's declared bounds.</summary>
    public IReadOnlyDictionary<string, double>? CandidateTunables { get; init; }
    public CounterfactualCostModel? Costs { get; init; }
    /// <summary>Set by hosts that only loaded the tail of a recording.</summary>
    public bool TraceTruncated { get; init; }
    public int MaxRecords { get; init; } = 50_000;
    /// <summary>Upper bound on candidate-only turns executed beyond the recording.</summary>
    public int MaxNovelTurns { get; init; } = 2_000;
    public int MaxNovelDepth { get; init; } = 16;
    public int MaxListedCorrelations { get; init; } = 200;
    public int MaxFocusSteps { get; init; } = 500;
}

public sealed record CounterfactualTraceParse(
    IReadOnlyList<ReplayTraceRecord> Records,
    int MalformedLines,
    IReadOnlyList<int> MalformedLineNumbers,
    bool Truncated);

internal sealed record StructuralReplayReport(
    double Score,
    int TotalLabeled,
    int Matches,
    int Turns,
    IReadOnlyDictionary<string, string> Outcomes,
    IReadOnlyDictionary<string, string> Inconclusive,
    IReadOnlyList<string> Violations);

public sealed record CounterfactualCorrelationSummary(
    string CorrelationId,
    int Turns,
    string FirstMsgType,
    string LastMsgType,
    IReadOnlyList<string> Actors,
    int FirstIndex,
    int LastIndex,
    int EffectResults);

public sealed record CounterfactualSpecInfo(
    string OrgName,
    string Version,
    string ContractSha256,
    string LawSha256,
    IReadOnlyDictionary<string, double> Tunables);

public sealed record CounterfactualDiagnostic(string Severity, string Code, string Message);

public sealed record CounterfactualCompatibility(
    string Classification,
    string Detail,
    IReadOnlyList<CounterfactualDiagnostic> StaticDiagnostics,
    IReadOnlyList<string> Incompatibilities);

/// <summary>Recorded inputs: what the trace actually contains and how faithfully the baseline reproduces it.</summary>
public sealed record CounterfactualTraceInfo(
    int Records,
    int Correlations,
    int IngressRecords,
    int DerivedRecords,
    int Redeliveries,
    bool Truncated,
    int BaselineMissingEffects,
    int BaselineUnreproducedDeliveries,
    int BaselineUnrecordedEmits,
    IReadOnlyList<string> Notes);

public sealed record CounterfactualTurnView(
    string Outcome,
    string? Key,
    string? Detail,
    IReadOnlyList<string> Decisions,
    IReadOnlyList<string> Intents,
    string? Note);

public sealed record CounterfactualStep(
    int Sequence,
    int? RecordIndex,
    string Origin,
    string Sender,
    string Target,
    string MsgType,
    IReadOnlyList<string> PayloadFields,
    CounterfactualTurnView Baseline,
    CounterfactualTurnView Candidate,
    bool Diverged);

public sealed record CounterfactualSideSummary(
    string Outcome,
    IReadOnlyList<string> Intents,
    IReadOnlyList<string> Decisions,
    int Turns,
    bool OpenEnded,
    IReadOnlyList<string> Notes);

public sealed record CounterfactualCorrelationDiff(
    string CorrelationId,
    string Status,
    bool OutcomeChanged,
    bool IntentChanged,
    CounterfactualSideSummary Baseline,
    CounterfactualSideSummary Candidate,
    IReadOnlyList<string> Reasons);

/// <summary>Replayed outcomes across every correlation in the recording.</summary>
public sealed record CounterfactualPopulation(
    int Correlations,
    int Unchanged,
    int Changed,
    int OutcomeChanged,
    int IntentChanged,
    int Uncertain,
    int Incompatible,
    int IncompleteTrace,
    int AffectedUpperBound,
    IReadOnlyList<CounterfactualCorrelationDiff> Differences,
    bool DifferencesTruncated);

public sealed record CounterfactualCostLine(
    string Category,
    string Name,
    int BaselineCount,
    int CandidateCount,
    double? UnitUsd,
    double? BaselineUsd,
    double? CandidateUsd);

/// <summary>Estimates derived from replayed call counts and the cost model; not measurements.</summary>
public sealed record CounterfactualCosts(
    IReadOnlyList<CounterfactualCostLine> Lines,
    double BaselinePricedUsd,
    double CandidatePricedUsd,
    int BaselineUnpricedCalls,
    int CandidateUnpricedCalls,
    int BaselineApprovals,
    int CandidateApprovals,
    int BaselineEscalations,
    int CandidateEscalations,
    double? BaselineHumanMinutes,
    double? CandidateHumanMinutes,
    IReadOnlyList<string> Sources);

public sealed record CounterfactualFocus(
    string CorrelationId,
    bool Found,
    CounterfactualCorrelationDiff? Diff,
    IReadOnlyList<CounterfactualStep> Steps,
    bool StepsTruncated);

/// <summary>What is (and is not) formally established. This comparison never proves anything by itself.</summary>
public sealed record CounterfactualProof(
    bool Established,
    string Kind,
    string Statement,
    IReadOnlyList<string> Notes);

public sealed record CounterfactualReport(
    string Schema,
    CounterfactualSpecInfo Baseline,
    CounterfactualSpecInfo Candidate,
    CounterfactualCompatibility Compatibility,
    CounterfactualTraceInfo Trace,
    CounterfactualPopulation Population,
    CounterfactualCosts Costs,
    CounterfactualFocus? Focus,
    CounterfactualProof Proof,
    IReadOnlyList<string> Assumptions,
    bool Bounded,
    IReadOnlyList<string> Limits);

/// <summary>Raised when a candidate or its tunables cannot be compared at all.</summary>
public sealed class CounterfactualInputException(string message, IReadOnlyList<CounterfactualDiagnostic>? diagnostics = null) : Exception(message)
{
    public IReadOnlyList<CounterfactualDiagnostic> Diagnostics { get; } = diagnostics ?? [];
}
