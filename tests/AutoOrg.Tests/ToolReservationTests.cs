using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Tests;

public sealed class ToolReservationTests
{
    [Theory]
    [InlineData(false, 0.0)]
    [InlineData(true, 0.0)]
    [InlineData(true, 0.25)]
    public void RetryKeepsTheOriginalChargeAcrossPriceChanges(bool initialCap, double initialCost)
    {
        BudgetDecl[] budgets = [new("Cap", MaxUsdPerCorrelation: 1.00)];
        var tracker = new CorrelationBudgetTracker(initialCap ? budgets : [],
            toolCallPricing: new Dictionary<string, double> { ["Job"] = initialCost });
        using (var first = tracker.TryReserveToolCall("run", "Job", "effect"))
            Assert.True(first.Allowed);

        tracker.UpdateRules(budgets, toolCallPricing: new Dictionary<string, double> { ["Job"] = 0.75 });
        using (var retry = tracker.TryReserveToolCall("run", "Job", "effect"))
        {
            Assert.True(retry.Allowed);
            Assert.Equal(0, retry.Snapshot.ReservedUsd);
        }
        Assert.Equal(initialCost, tracker.GetSnapshot("run").TotalUsd);

        using (var next = tracker.TryReserveToolCall("run", "Job", "other"))
        {
            Assert.True(next.Allowed);
            Assert.Equal(0.75, next.Snapshot.ReservedUsd);
        }
        Assert.Equal(initialCost + 0.75, tracker.GetSnapshot("run").TotalUsd);
    }

    [Fact]
    public void RestoredFreeEffectStaysFreeWhenAPriceIsIntroduced()
    {
        var tracker = new CorrelationBudgetTracker([]);
        tracker.RestoreToolCharge("run", "Job", "effect");
        tracker.UpdateRules([new("Cap", MaxUsdPerCorrelation: 1.00)],
            toolCallPricing: new Dictionary<string, double> { ["Job"] = 1.25 });
        tracker.RestoreToolCharge("run", "Job", "effect");
        using (var retry = tracker.TryReserveToolCall("run", "Job", "effect"))
            Assert.True(retry.Allowed);
        Assert.Equal(0, tracker.GetSnapshot("run").TotalUsd);
        using var next = tracker.TryReserveToolCall("run", "Job", "other");
        Assert.False(next.Allowed);
    }

    [Fact]
    public void FinalizationWaitsForFreeCallsAndReplaysAndKeepsTheLedgerClosed()
    {
        var tracker = new CorrelationBudgetTracker([]);
        Assert.False(tracker.TryFinalizeToolHistory("missing"));
        Assert.Equal(new ToolHistoryStats(0, 0, 0, 0), tracker.GetToolHistoryStats());
        using var first = tracker.TryReserveToolCall("run", "Job", "effect");
        using var retry = tracker.TryReserveToolCall("run", "Job", "effect");
        Assert.Equal(new ToolHistoryStats(1, 0, 1, 2), tracker.GetToolHistoryStats());
        Assert.False(tracker.TryFinalizeToolHistory("run"));
        first.Dispose();
        first.Dispose();
        Assert.False(tracker.TryFinalizeToolHistory("run"));
        retry.Dispose();

        Assert.True(tracker.TryFinalizeToolHistory("run"));
        Assert.True(tracker.TryFinalizeToolHistory("run"));
        Assert.Equal(new ToolHistoryStats(1, 1, 0, 0), tracker.GetToolHistoryStats());
        tracker.UpdateRules([], toolCallPricing: new Dictionary<string, double> { ["Job"] = 0.75 });
        Assert.Throws<InvalidOperationException>(() => tracker.TryReserveToolCall("run", "Job", "effect"));
        Assert.Throws<InvalidOperationException>(() => tracker.TryReserveToolCall("run", "Job"));
        Assert.Throws<InvalidOperationException>(() => tracker.RestoreToolCharge("run", "Job", "effect"));
        Assert.Throws<InvalidOperationException>(() => tracker.RecordToolCall("run", "Job"));
        Assert.Equal(0, tracker.GetSnapshot("run").TotalUsd);
    }

    [Fact]
    public void RetiringToolKeysPreservesSpendAndBreachAndOtherCorrelations()
    {
        var tracker = new CorrelationBudgetTracker([new("Cap", MaxUsdPerCorrelation: 1)],
            toolCallPricing: new Dictionary<string, double> { ["Job"] = 0.75 });
        using (var paid = tracker.TryReserveToolCall("run", "Job", "effect"))
        {
            Assert.True(paid.Allowed);
            Assert.False(tracker.TryFinalizeToolHistory("run"));
        }
        using var denied = tracker.TryReserveToolCall("run", "Job", "next");
        Assert.False(denied.Allowed);
        tracker.RestoreToolCharge("other", "Job", "effect");
        Assert.True(tracker.TryFinalizeToolHistory("run"));
        var snap = tracker.GetSnapshot("run");
        Assert.Equal((0.75, true, "Cap"), (snap.TotalUsd, snap.Breached, snap.BreachedBudgetName));
        Assert.False(tracker.TryAuthorizeStep("run").Allowed);
        using var retry = tracker.TryReserveToolCall("other", "Job", "effect");
        Assert.Equal(0, retry.CostUsd);
        Assert.Equal(new ToolHistoryStats(2, 1, 1, 1), tracker.GetToolHistoryStats());
    }
}
