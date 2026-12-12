using System.Collections.Concurrent;
using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

public sealed record BudgetSnapshot(
    string CorrelationId,
    double TotalUsd,
    int TotalTokens,
    long ElapsedMs,
    bool Breached,
    string? BreachedBudgetName,
    string? OnExceededAction,
    string? EscalateRole,
    string? BreachReason);

public sealed record BudgetDecision(
    bool Allowed,
    BudgetSnapshot Snapshot);

/// <summary>
/// Thread-safe per-correlation cost, token, and latency budget enforcement engine
/// backing `.aorg` `budget` blocks across `.NET` runtime targets.
/// </summary>
public sealed class CorrelationBudgetTracker
{
    private sealed class CorrelationLedger
    {
        public readonly object Gate = new();
        public readonly Stopwatch Timer = Stopwatch.StartNew();
        public double TotalUsd;
        public int TotalTokens;
        public bool Breached;
        public string? BreachedBudgetName;
        public string? OnExceededAction;
        public string? EscalateRole;
        public string? BreachReason;
    }

    private volatile IReadOnlyList<BudgetDecl> _budgets;
    private volatile IReadOnlyDictionary<string, (double InputPer1M, double OutputPer1M)> _tierPricing;
    private volatile IReadOnlyDictionary<string, double> _toolCallPricing;
    private readonly ConcurrentDictionary<string, CorrelationLedger> _ledgers = new(StringComparer.Ordinal);

    public bool HasBudgets => _budgets.Count > 0;

    public CorrelationBudgetTracker(
        IReadOnlyList<BudgetDecl> budgets,
        IReadOnlyDictionary<string, (double InputPer1M, double OutputPer1M)>? tierPricing = null,
        IReadOnlyDictionary<string, double>? toolCallPricing = null)
    {
        _budgets = budgets;
        _tierPricing = tierPricing ?? new Dictionary<string, (double, double)>(StringComparer.Ordinal);
        _toolCallPricing = toolCallPricing ?? new Dictionary<string, double>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Updates budget rules and pricing during zero-downtime bundle upgrades WITHOUT wiping accumulated in-flight ledgers.
    /// </summary>
    public void UpdateRules(
        IReadOnlyList<BudgetDecl> budgets,
        IReadOnlyDictionary<string, (double InputPer1M, double OutputPer1M)>? tierPricing = null,
        IReadOnlyDictionary<string, double>? toolCallPricing = null)
    {
        _budgets = budgets;
        if (tierPricing is not null) _tierPricing = tierPricing;
        if (toolCallPricing is not null) _toolCallPricing = toolCallPricing;
        foreach (var ledger in _ledgers.Values)
        {
            lock (ledger.Gate)
                EvaluateLocked(ledger);
        }
    }

    public BudgetDecision TryAuthorizeStep(string correlationId)
    {
        var ledger = _ledgers.GetOrAdd(correlationId, _ => new CorrelationLedger());
        lock (ledger.Gate)
        {
            EvaluateLocked(ledger);
            return new BudgetDecision(!ledger.Breached, ToSnapshotLocked(correlationId, ledger));
        }
    }

    public BudgetDecision RecordModelUsage(string correlationId, string modelTier, int inputTokens, int outputTokens, double? explicitUsd = null)
    {
        double usd = explicitUsd ?? 0.0;
        if (explicitUsd is null && _tierPricing.TryGetValue(modelTier, out var price))
            usd = (Math.Max(0, inputTokens) / 1_000_000.0) * price.InputPer1M
                  + (Math.Max(0, outputTokens) / 1_000_000.0) * price.OutputPer1M;
        return RecordUsage(correlationId, Math.Max(0, inputTokens) + Math.Max(0, outputTokens), usd);
    }

    public BudgetDecision RecordToolCall(string correlationId, string toolName, double? explicitUsd = null)
    {
        double usd = explicitUsd ?? (_toolCallPricing.TryGetValue(toolName, out var c) ? c : 0.0);
        return RecordUsage(correlationId, 0, usd);
    }

    public BudgetDecision RecordUsage(string correlationId, int tokens, double usd)
    {
        var ledger = _ledgers.GetOrAdd(correlationId, _ => new CorrelationLedger());
        lock (ledger.Gate)
        {
            ledger.TotalTokens += Math.Max(0, tokens);
            ledger.TotalUsd += Math.Max(0.0, usd);
            EvaluateLocked(ledger);
            return new BudgetDecision(!ledger.Breached, ToSnapshotLocked(correlationId, ledger));
        }
    }

    public BudgetSnapshot GetSnapshot(string correlationId)
    {
        var ledger = _ledgers.GetOrAdd(correlationId, _ => new CorrelationLedger());
        lock (ledger.Gate)
            return ToSnapshotLocked(correlationId, ledger);
    }

    private void EvaluateLocked(CorrelationLedger ledger)
    {
        if (ledger.Breached || _budgets.Count == 0) return;
        long elapsed = ledger.Timer.ElapsedMilliseconds;
        foreach (var b in _budgets)
        {
            if (b.MaxUsdPerCorrelation is double maxUsd && ledger.TotalUsd > maxUsd + 1e-9)
            {
                MarkBreached(ledger, b, $"USD cost ${ledger.TotalUsd:0.0000} exceeded max_usd_per_correlation ${maxUsd:0.00}");
                return;
            }
            if (b.MaxTokensPerCorrelation is int maxTok && ledger.TotalTokens > maxTok)
            {
                MarkBreached(ledger, b, $"Tokens {ledger.TotalTokens} exceeded max_tokens_per_correlation {maxTok}");
                return;
            }
            if (b.MaxLatencyMs is int maxLat && elapsed > maxLat)
            {
                MarkBreached(ledger, b, $"Latency {elapsed}ms exceeded max_latency_ms {maxLat}ms");
                return;
            }
        }
    }

    private static void MarkBreached(CorrelationLedger ledger, BudgetDecl b, string reason)
    {
        ledger.Breached = true;
        ledger.BreachedBudgetName = b.Name;
        ledger.OnExceededAction = b.OnExceededAction;
        ledger.EscalateRole = b.EscalateRole;
        ledger.BreachReason = reason;
    }

    private static BudgetSnapshot ToSnapshotLocked(string corrId, CorrelationLedger l) => new(
        corrId,
        Math.Round(l.TotalUsd, 6),
        l.TotalTokens,
        l.Timer.ElapsedMilliseconds,
        l.Breached,
        l.BreachedBudgetName,
        l.OnExceededAction,
        l.EscalateRole,
        l.BreachReason);
}
