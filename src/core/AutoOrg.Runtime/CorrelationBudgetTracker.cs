using System.Collections.Concurrent;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

public sealed record BudgetSnapshot(
    string CorrelationId,
    double TotalUsd,
    int TotalTokens,
    long ElapsedMs,
    bool Breached,
    string? BreachedBudgetName,
    string? OnExceededAction,
    string? EscalateRole,
    string? BreachReason)
{
    /// <summary>Admitted tool costs that have not yet settled into TotalUsd.</summary>
    public double ReservedUsd { get; init; }
}

/// <summary>A fixed price locked in at dispatch. Dispose once the adapter returns or throws.</summary>
public sealed class ToolCallReservation : IDisposable
{
    private Action? _settle;
    public bool Allowed => !Snapshot.Breached;
    public BudgetSnapshot Snapshot { get; }
    public double CostUsd { get; }

    internal ToolCallReservation(BudgetSnapshot snapshot, double costUsd, Action? settle)
    {
        Snapshot = snapshot;
        CostUsd = costUsd;
        _settle = settle;
    }

    public void Dispose() => Interlocked.Exchange(ref _settle, null)?.Invoke();
}

/// <summary>Engine-local retention counts. No correlation or tool identifiers are exposed.</summary>
public sealed record ToolHistoryStats(
    long Correlations, long FinalizedCorrelations, long ReplayKeys, long ActiveReservations);

public sealed record BudgetDecision(
    bool Allowed,
    BudgetSnapshot Snapshot);

/// <summary>
/// Thread-safe per-correlation cost, token, and latency budget enforcement engine
/// backing `.aorg` `budget` blocks across `.NET` runtime targets.
/// </summary>
public sealed class CorrelationBudgetTracker
{
    private sealed class CorrelationLedger(TimeProvider clock)
    {
        public readonly object Gate = new();
        private readonly long _started = clock.GetTimestamp();
        public long ElapsedMs => clock.GetElapsedTime(_started).Ticks / TimeSpan.TicksPerMillisecond;
        public double TotalUsd;
        public double ReservedUsd;
        public HashSet<string>? PricedEffects;
        public int ActiveReservations;
        public bool ToolHistoryFinalized;

        public void EnsureToolHistoryOpen()
        {
            if (ToolHistoryFinalized)
                throw new InvalidOperationException("Tool history has been finalized for this correlation.");
        }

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
    private readonly TimeProvider _clock;

    private CorrelationLedger Ledger(string id) => _ledgers.GetOrAdd(id, static (_, clock) => new CorrelationLedger(clock), _clock);

    public bool HasBudgets => _budgets.Count > 0;

    public CorrelationBudgetTracker(
        IReadOnlyList<BudgetDecl> budgets,
        IReadOnlyDictionary<string, (double InputPer1M, double OutputPer1M)>? tierPricing = null,
        IReadOnlyDictionary<string, double>? toolCallPricing = null,
        TimeProvider? timeProvider = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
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

    public BudgetDecision TryAuthorizeStep(string correlationId) => TryAuthorizeStep(correlationId, 0, 0.0);

    public BudgetDecision TryAuthorizeStep(string correlationId, int projectedTokens, double projectedUsd)
    {
        var ledger = Ledger(correlationId);
        lock (ledger.Gate)
        {
            EvaluateLocked(ledger, projectedTokens, projectedUsd);
            return new BudgetDecision(!ledger.Breached, ToSnapshotLocked(correlationId, ledger));
        }
    }

    public BudgetDecision RecordModelUsage(string correlationId, string modelTier, int inputTokens, int outputTokens, double? explicitUsd = null)
    {
        double usd = explicitUsd ?? 0.0;
        if (explicitUsd is null && TryGetTierPricing(modelTier, out var price))
            usd = (Math.Max(0, inputTokens) / 1_000_000.0) * price.InputPer1M
                  + (Math.Max(0, outputTokens) / 1_000_000.0) * price.OutputPer1M;
        return RecordUsage(correlationId, Math.Max(0, inputTokens) + Math.Max(0, outputTokens), usd);
    }

    private bool TryGetTierPricing(string modelTier, out (double InputPer1M, double OutputPer1M) price)
    {
        var pricing = _tierPricing;
        if (!string.IsNullOrWhiteSpace(modelTier) && pricing.TryGetValue(modelTier, out price))
            return true;
        if (pricing.TryGetValue("*", out price))
            return true;
        if (pricing.TryGetValue("default", out price))
            return true;
        if (pricing.TryGetValue("default-llm", out price))
            return true;
        price = default;
        return false;
    }

    /// <summary>
    /// Permanently close tool accounting for an existing correlation on this tracker.
    /// The host must first fence new work and drain all producers and replay sources, including
    /// other replicas and dead letters. Use the engine helper to also check its actor store.
    /// Returns false for an unknown correlation or an outstanding reservation.
    /// </summary>
    public bool TryFinalizeToolHistory(string correlationId)
    {
        if (!_ledgers.TryGetValue(correlationId, out var ledger)) return false;
        lock (ledger.Gate)
        {
            if (ledger.ActiveReservations != 0) return false;
            // Keep totals, breach state and a terminal marker. A late request must never see a fresh balance.
            ledger.ToolHistoryFinalized = true;
            ledger.PricedEffects = null;
            return true;
        }
    }

    /// <summary>Point-in-time counts per ledger, sampled without locking other correlations.</summary>
    public ToolHistoryStats GetToolHistoryStats()
    {
        long correlations = 0, finalized = 0, keys = 0, active = 0;
        foreach (var (_, ledger) in _ledgers)
        {
            lock (ledger.Gate)
            {
                correlations++;
                if (ledger.ToolHistoryFinalized) finalized++;
                keys += ledger.PricedEffects?.Count ?? 0;
                active += ledger.ActiveReservations;
            }
        }
        return new(correlations, finalized, keys, active);
    }

    /// <summary>
    /// Check spent + all outstanding reservations + this price under one correlation lock.
    /// A retry with the same outbox key reuses its original charge. Once an invocation starts
    /// even an exception can mean that the remote service applied it, so settle conservatively.
    /// </summary>
    public ToolCallReservation TryReserveToolCall(string correlationId, string toolName, string? idempotencyKey = null)
    {
        var ledger = Ledger(correlationId);
        lock (ledger.Gate)
        {
            ledger.EnsureToolHistoryOpen();
            bool replay = idempotencyKey is not null && ledger.PricedEffects?.Contains(idempotencyKey) == true;
            double cost = replay ? 0 : ToolPrice(toolName);
            EvaluateLocked(ledger, projectedUsd: cost);
            if (ledger.Breached)
                return new ToolCallReservation(ToSnapshotLocked(correlationId, ledger), 0, null);

            // Even a free effect can be retried after a hot swap introduces a price or a cap.
            if (!replay && idempotencyKey is not null)
                (ledger.PricedEffects ??= new(StringComparer.Ordinal)).Add(idempotencyKey);

            // A free call or retry is still in flight even when ReservedUsd is zero.
            ledger.ActiveReservations++;
            ledger.ReservedUsd += cost;
            return new ToolCallReservation(ToSnapshotLocked(correlationId, ledger), cost, () =>
            {
                lock (ledger.Gate)
                {
                    ledger.ActiveReservations--;
                    ledger.ReservedUsd = Math.Max(0, ledger.ReservedUsd - cost);
                    ledger.TotalUsd += cost;
                    EvaluateLocked(ledger);
                }
            });
        }
    }

    /// <summary>Rebuild known spend from the durable completed prefix of an unacknowledged batch.</summary>
    public void RestoreToolCharge(string correlationId, string toolName, string idempotencyKey)
    {
        var ledger = Ledger(correlationId);
        lock (ledger.Gate)
        {
            ledger.EnsureToolHistoryOpen();
            var cost = ToolPrice(toolName);
            if (!(ledger.PricedEffects ??= new(StringComparer.Ordinal)).Add(idempotencyKey)) return;
            ledger.TotalUsd += cost;
            EvaluateLocked(ledger);
        }
    }

    private double ToolPrice(string toolName)
    {
        double cost = _toolCallPricing.TryGetValue(toolName, out var price) ? price : 0;
        if (!double.IsFinite(cost) || cost < 0)
            throw new OrgConfigurationException($"Invalid USD price for tool '{toolName}'.");
        return cost;
    }

    public BudgetDecision RecordToolCall(string correlationId, string toolName, double? explicitUsd = null)
    {
        double usd = explicitUsd ?? (_toolCallPricing.TryGetValue(toolName, out var c) ? c : 0.0);
        return RecordUsageCore(correlationId, 0, usd, isTool: true);
    }

    public BudgetDecision RecordUsage(string correlationId, int tokens, double usd)
        => RecordUsageCore(correlationId, tokens, usd, isTool: false);

    private BudgetDecision RecordUsageCore(string correlationId, int tokens, double usd, bool isTool)
    {
        var ledger = Ledger(correlationId);
        lock (ledger.Gate)
        {
            if (isTool) ledger.EnsureToolHistoryOpen();
            ledger.TotalTokens += Math.Max(0, tokens);
            ledger.TotalUsd += Math.Max(0.0, usd);
            EvaluateLocked(ledger);
            return new BudgetDecision(!ledger.Breached, ToSnapshotLocked(correlationId, ledger));
        }
    }

    public BudgetSnapshot GetSnapshot(string correlationId)
    {
        var ledger = Ledger(correlationId);
        lock (ledger.Gate)
            return ToSnapshotLocked(correlationId, ledger);
    }

    /// <summary>Observe spend without starting the latency clock for an unused correlation.</summary>
    public BudgetSnapshot PeekSnapshot(string correlationId)
    {
        if (!_ledgers.TryGetValue(correlationId, out var ledger))
            return new(correlationId, 0, 0, 0, false, null, null, null, null);
        lock (ledger.Gate) return ToSnapshotLocked(correlationId, ledger);
    }

    private void EvaluateLocked(CorrelationLedger ledger, int projectedTokens = 0, double projectedUsd = 0.0)
    {
        if (ledger.Breached || _budgets.Count == 0) return;
        long elapsed = ledger.ElapsedMs;
        double checkUsd = ledger.TotalUsd + ledger.ReservedUsd + Math.Max(0.0, projectedUsd);
        int checkTokens = ledger.TotalTokens + Math.Max(0, projectedTokens);
        foreach (var b in _budgets)
        {
            if (b.MaxUsdPerCorrelation is double maxUsd && checkUsd > maxUsd + maxUsd * 1e-12)
            {
                var kind = projectedUsd > 0 || ledger.ReservedUsd > 0 ? "Projected USD cost" : "USD cost";
                MarkBreached(ledger, b, $"{kind} ${checkUsd:G12} exceeded max_usd_per_correlation ${maxUsd:G12}");
                return;
            }
            if (b.MaxTokensPerCorrelation is int maxTok && checkTokens > maxTok)
            {
                MarkBreached(ledger, b, $"Tokens {checkTokens} exceeded max_tokens_per_correlation {maxTok}");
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
        l.ElapsedMs,
        l.Breached,
        l.BreachedBudgetName,
        l.OnExceededAction,
        l.EscalateRole,
        l.BreachReason) { ReservedUsd = l.ReservedUsd };
}

public sealed record BudgetReservationResult(bool Allowed, string? ReservationId, long SpentCents, long ReservedCents, string? Reason = null);

/// <summary>
/// Multi-pod distributed correlation budget ledger implementing `specs/tla/DistributedBudget.tla`:
/// atomic pre-call reservations (`spent + totalReserved + reserveCents <= maxCents`),
/// post-call reconciliation (refund unused reserve), and conservative lease expiry reaping on pod SIGKILL.
/// </summary>
public interface IDistributedBudgetLedger
{
    Task<BudgetReservationResult> TryReserveAsync(string correlationId, long reserveCents, long maxCents, TimeSpan leaseDuration, CancellationToken ct = default);
    Task ReconcileAsync(string correlationId, string reservationId, long actualCents, CancellationToken ct = default);
    Task<int> ReapExpiredReservationsAsync(CancellationToken ct = default);
    Task<(long SpentCents, long ReservedCents)> GetTotalsAsync(string correlationId, CancellationToken ct = default);
}

public sealed class InMemoryDistributedBudgetLedger : IDistributedBudgetLedger
{
    private sealed class CorrRow
    {
        public long SpentCents;
        public Dictionary<string, (long ReservedCents, DateTimeOffset ExpiresAt)> Reservations { get; } = new(StringComparer.Ordinal);
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, CorrRow> _rows = new(StringComparer.Ordinal);

    public Task<BudgetReservationResult> TryReserveAsync(string correlationId, long reserveCents, long maxCents, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        if (reserveCents < 0 || maxCents < 0)
            throw new ArgumentOutOfRangeException(nameof(reserveCents), "Budget amounts must be non-negative.");
        lock (_lock)
        {
            if (!_rows.TryGetValue(correlationId, out var row))
                row = _rows[correlationId] = new CorrRow();
            var totalReserved = row.Reservations.Values.Sum(v => v.ReservedCents);
            if (row.SpentCents + totalReserved + reserveCents > maxCents)
                return Task.FromResult(new BudgetReservationResult(false, null, row.SpentCents, totalReserved, $"Budget ceiling {maxCents}c exceeded."));

            var resId = $"res_{Guid.NewGuid():N}"[..16];
            row.Reservations[resId] = (reserveCents, DateTimeOffset.UtcNow + leaseDuration);
            return Task.FromResult(new BudgetReservationResult(true, resId, row.SpentCents, totalReserved + reserveCents));
        }
    }

    public Task ReconcileAsync(string correlationId, string reservationId, long actualCents, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_rows.TryGetValue(correlationId, out var row)) return Task.CompletedTask;
            if (!row.Reservations.Remove(reservationId, out var entry)) return Task.CompletedTask;
            var settled = Math.Clamp(actualCents, 0, entry.ReservedCents);
            row.SpentCents += settled;
        }
        return Task.CompletedTask;
    }

    public Task<int> ReapExpiredReservationsAsync(CancellationToken ct = default)
    {
        int reaped = 0;
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            foreach (var row in _rows.Values)
            {
                var expired = row.Reservations.Where(kv => kv.Value.ExpiresAt <= now).ToList();
                foreach (var (id, entry) in expired)
                {
                    row.Reservations.Remove(id);
                    // Conservative settlement (matches DistributedBudget.tla ReapExpiredReservation)
                    row.SpentCents += entry.ReservedCents;
                    reaped++;
                }
            }
        }
        return Task.FromResult(reaped);
    }

    public Task<(long SpentCents, long ReservedCents)> GetTotalsAsync(string correlationId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_rows.TryGetValue(correlationId, out var row)) return Task.FromResult((0L, 0L));
            return Task.FromResult((row.SpentCents, row.Reservations.Values.Sum(v => v.ReservedCents)));
        }
    }
}
