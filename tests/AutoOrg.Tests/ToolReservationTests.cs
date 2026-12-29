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
}
