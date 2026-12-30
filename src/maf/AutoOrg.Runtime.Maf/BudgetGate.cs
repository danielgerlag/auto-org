using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Authorizes and records budget use for one organization: correlation budgets, the correlation-wide agent step cap,
/// tool prices and the optional distributed cost ledger. Every denial is recorded and escalated here, once.
/// </summary>
internal sealed class BudgetGate
{
    private readonly OrgRuntimeConfig _config;
    private readonly OrgEventLog _events;
    private readonly object _agentStepsGate = new();
    private readonly Dictionary<string, int> _correlationAgentSteps = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<BudgetDecl> _budgets;

    public BudgetGate(OrgSpec spec, OrgRuntimeConfig config, OrgEventLog events)
    {
        _config = config;
        _events = events;
        _budgets = spec.Budgets;
        var (tierPricing, toolPricing) = BuildPricingMaps(spec, config);
        Tracker = new CorrelationBudgetTracker(spec.Budgets, tierPricing: tierPricing, toolCallPricing: toolPricing);
    }

    public CorrelationBudgetTracker Tracker { get; }
    public IDistributedBudgetLedger? DistributedLedger { get; set; }
    public long DistributedReserveCents { get; set; } = 100;
    public TimeSpan DistributedLeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public int? MaxAgentStepsPerCorrelation { get; set; }
    public int ProjectedAgentStepTokens { get; set; }
    public double ProjectedAgentStepCostUsd { get; set; }

    /// <summary>Applies a hot-swapped bundle's budgets and prices without resetting accumulated spend.</summary>
    public void UpdateRules(OrgSpec spec)
    {
        var (tierPricing, toolPricing) = BuildPricingMaps(spec, _config);
        Tracker.UpdateRules(spec.Budgets, tierPricing, toolPricing);
        _budgets = spec.Budgets;
    }

    /// <summary>Checks the correlation's accumulated spend.</summary>
    public BudgetDecision Authorize(string correlationId)
        => RecordIfDenied(correlationId, Tracker.TryAuthorizeStep(correlationId));

    /// <summary>
    /// Checks the correlation's accumulated spend plus one projected agent step.
    /// <paramref name="blockedNode"/> is shown as blocked when the step is denied.
    /// </summary>
    public BudgetDecision AuthorizeAgentStep(string correlationId, string? blockedNode = null)
        => RecordIfDenied(correlationId,
            Tracker.TryAuthorizeStep(correlationId, ProjectedAgentStepTokens, ProjectedAgentStepCostUsd), blockedNode);

    /// <summary>Checks <see cref="MaxAgentStepsPerCorrelation"/> without using a step; escalates when it is reached.</summary>
    public bool AuthorizeStepCap(string correlationId, AgentDecl agent)
    {
        if (MaxAgentStepsPerCorrelation is not int maxSteps) return true;
        lock (_agentStepsGate)
            if (_correlationAgentSteps.GetValueOrDefault(correlationId) < maxSteps) return true;
        _events.EmitNodeStatus(correlationId, agent.Name, "blocked", "max-agent-steps");
        _events.RecordHarnessEscalation(correlationId, agent, "MAX_TURNS_ESCALATE", "MaxAgentSteps", $"MaxAgentSteps={maxSteps}");
        return false;
    }

    /// <summary>Uses one agent step, unless <see cref="MaxAgentStepsPerCorrelation"/> is reached.</summary>
    public bool TryReserveAgentStep(string correlationId)
    {
        if (MaxAgentStepsPerCorrelation is not int maxSteps) return true;
        lock (_agentStepsGate)
        {
            var current = _correlationAgentSteps.GetValueOrDefault(correlationId);
            if (current >= maxSteps) return false;
            _correlationAgentSteps[correlationId] = current + 1;
            return true;
        }
    }

    /// <summary>
    /// Authorizes one agent turn and, with a distributed ledger, reserves its cost across replicas
    /// (<c>specs/tla/DistributedBudget.tla</c>). Returns null when denied.
    /// </summary>
    public async Task<AgentTurnBudget?> TryBeginAgentTurnAsync(string correlationId, AgentDecl agent, CancellationToken ct)
    {
        if (!AuthorizeAgentStep(correlationId, blockedNode: agent.Name).Allowed) return null;

        var ledger = DistributedLedger;
        string? reservationId = null;
        double spentUsd = Tracker.GetSnapshot(correlationId).TotalUsd;
        if (ledger is not null && _budgets.FirstOrDefault(b => b.MaxUsdPerCorrelation is > 0) is { MaxUsdPerCorrelation: { } maxUsd } cap)
        {
            long maxCents = Math.Max(1, (long)Math.Round(maxUsd * 100.0));
            long reserveCents = Math.Clamp(DistributedReserveCents, 1, maxCents);
            var reservation = await ledger.TryReserveAsync(correlationId, reserveCents, maxCents, DistributedLeaseDuration, ct).ConfigureAwait(false);
            if (!reservation.Allowed)
            {
                RecordBreach(correlationId, cap.Name, reservation.Reason ?? "distributed budget ceiling exceeded",
                    cap.OnExceededAction, cap.EscalateRole, blockedNode: agent.Name);
                return null;
            }
            reservationId = reservation.ReservationId;
        }
        return new AgentTurnBudget(this, correlationId, agent.ModelTier, ledger, reservationId, spentUsd);
    }

    /// <summary>Runs a tool call at its price: admits it before the call and settles it afterwards.</summary>
    public async Task<(object? Result, double? CostUsd)> InvokeToolAsync(
        IOrgToolAdapter tool, string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var reservation = Tracker.TryReserveToolCall(ctx.CorrelationId, tool.ToolName, ctx.IdempotencyKey);
        if (!reservation.Allowed)
        {
            var snap = reservation.Snapshot;
            var message = $"Budget '{snap.BreachedBudgetName}' exceeded before tool '{tool.ToolName}.{opName}': {snap.BreachReason}";
            RecordBreach(ctx.CorrelationId, snap.BreachedBudgetName, message, snap.OnExceededAction, snap.EscalateRole);
            _events.EmitNodeStatus(ctx.CorrelationId, tool.ToolName, "blocked", "budget-exceeded");
            throw new ToolBudgetExceededException(message);
        }
        var result = await tool.InvokeAsync(opName, ctx, args, ct).ConfigureAwait(false);
        return (result, reservation.CostUsd > 0 ? reservation.CostUsd : null);
    }

    public double? ComputeModelCostUsd(string tierName, int inTok, int outTok, bool isJudge = false)
    {
        if (inTok <= 0 && outTok <= 0) return null;
        double inRate = 0.0, outRate = 0.0;
        if (isJudge)
        {
            if (_config.TryResolveDecisionTier(tierName, out var dt))
            {
                inRate = dt.InputUsdPer1M;
                outRate = dt.OutputUsdPer1M;
            }
        }
        else if (_config.TryResolveModelTier(tierName, out var mt))
        {
            inRate = mt.InputUsdPer1M;
            outRate = mt.OutputUsdPer1M;
        }
        if (inRate <= 0.0 && outRate <= 0.0) return null;
        return Math.Round((Math.Max(0, inTok) / 1_000_000.0) * inRate + (Math.Max(0, outTok) / 1_000_000.0) * outRate, 8);
    }

    internal BudgetDecision RecordIfDenied(string correlationId, BudgetDecision decision, string? blockedNode = null)
    {
        var snap = decision.Snapshot;
        if (!decision.Allowed)
            RecordBreach(correlationId, snap.BreachedBudgetName, snap.BreachReason ?? "budget exceeded",
                snap.OnExceededAction, snap.EscalateRole, blockedNode);
        return decision;
    }

    private void RecordBreach(
        string correlationId, string? budgetName, string reason, string? onExceeded, string? escalateRole, string? blockedNode = null)
    {
        if (blockedNode is not null) _events.EmitNodeStatus(correlationId, blockedNode, "blocked", "budget-exceeded");
        _events.RecordFlight(correlationId, $"Budget:{budgetName}", "BUDGET_EXCEEDED", reason);
        if (string.Equals(onExceeded, "escalate", StringComparison.OrdinalIgnoreCase) && escalateRole is not null)
            _events.RecordEscalation($"{escalateRole}:{correlationId}:BudgetExceeded");
    }

    private static (Dictionary<string, (double InputPer1M, double OutputPer1M)> TierPricing, Dictionary<string, double> ToolPricing)
        BuildPricingMaps(OrgSpec spec, OrgRuntimeConfig config)
    {
        var tierPricing = new Dictionary<string, (double, double)>(StringComparer.Ordinal);
        foreach (var (name, tier) in config.ModelTiers)
            tierPricing[name] = (tier.InputUsdPer1M, tier.OutputUsdPer1M);

        var toolPricing = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var t in spec.Tools)
            if (t.CostUsd > 0.0)
                toolPricing[t.Name] = t.CostUsd;
        if (config.ToolBindings is not null)
            foreach (var (name, tb) in config.ToolBindings)
                if (tb.HasExplicitCost || tb.CostUsdPerCall != 0.0)
                    toolPricing[name] = tb.CostUsdPerCall;
        return (tierPricing, toolPricing);
    }
}

/// <summary>
/// One authorized agent turn's model usage. Without a distributed ledger, usage is recorded as the model reports it.
/// With one, it is recorded when the reservation settles; disposing settles a reservation that nothing else did.
/// </summary>
internal sealed class AgentTurnBudget(
    BudgetGate gate, string correlationId, string modelTier,
    IDistributedBudgetLedger? ledger, string? reservationId, double spentBeforeUsd) : IAsyncDisposable
{
    private string? _reservationId = reservationId;
    private bool _settled;
    private int _recordedInput;
    private int _recordedOutput;

    public void RecordIncrementalUsage(int inputTokens, int outputTokens)
    {
        if (ledger is not null) return;
        if (inputTokens <= 0 && outputTokens <= 0) return;
        Interlocked.Add(ref _recordedInput, inputTokens);
        Interlocked.Add(ref _recordedOutput, outputTokens);
        gate.Tracker.RecordModelUsage(correlationId, modelTier, inputTokens, outputTokens);
    }

    /// <summary>Records the turn's usage and reconciles its distributed reservation, if it holds one.</summary>
    public async Task SettleReservationAsync(int inputTokens, int outputTokens)
    {
        if (ledger is null || _reservationId is not { } id) return;
        _reservationId = null;
        var after = gate.Tracker.RecordModelUsage(correlationId, modelTier, inputTokens, outputTokens);
        _settled = true;
        double deltaUsd = Math.Max(0.0, after.Snapshot.TotalUsd - spentBeforeUsd);
        long actualCents = (long)Math.Ceiling(deltaUsd * 100.0);
        try { await ledger.ReconcileAsync(correlationId, id, actualCents, CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    /// <summary>Records usage not reported yet, then checks the budget unless a tool already recorded the breach.</summary>
    public void Complete(int inputTokens, int outputTokens, bool breachRecorded)
    {
        int restInput = Math.Max(0, inputTokens - Volatile.Read(ref _recordedInput));
        int restOutput = Math.Max(0, outputTokens - Volatile.Read(ref _recordedOutput));
        var after = _settled || (restInput == 0 && restOutput == 0)
            ? gate.Tracker.TryAuthorizeStep(correlationId)
            : gate.Tracker.RecordModelUsage(correlationId, modelTier, restInput, restOutput);
        if (!breachRecorded) gate.RecordIfDenied(correlationId, after);
    }

    public async ValueTask DisposeAsync() => await SettleReservationAsync(0, 0).ConfigureAwait(false);
}
