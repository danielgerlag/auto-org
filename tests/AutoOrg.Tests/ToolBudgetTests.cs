using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class ToolBudgetTests
{
    private static string Source()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "budget", "tool-admission.aorg"));
    }

    private sealed class Recorder(string name = "Job") : IOrgToolAdapter
    {
        public string ToolName => name;
        public ConcurrentQueue<(string? Key, int Index)> Calls { get; } = new();
        public Func<OrgCallContext, Task>? OnCall { get; init; }

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default)
        {
            Calls.Enqueue((ctx.IdempotencyKey, (int)args["index"]!));
            if (OnCall is not null) await OnCall(ctx);
            return "ok";
        }
    }

    private static OrgFabricEngine Engine(Recorder tool, string? price = null, bool escalate = false, IActorStateStore? store = null)
    {
        var source = escalate ? Source().Replace("on_exceeded: halt", "on_exceeded: escalate(Ops)") : Source();
        var spec = AorgParser.Parse(source);
        var bindings = OrgBindingsLoader.Parse("[tools.Job]\nbackend = \"native\"\n" +
            (price is null ? "" : $"cost_usd_per_call = {price}\n"));
        var config = OrgRuntimeConfig.FromParsed(bindings, spec, null);
        return new OrgFabricEngine(OrgBundle.Build(spec, source), ProofPolicy.UnsafeUnverified, config,
            [tool], new AutoRespondRoleTaskHandler(), actorStateStore: store) { OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) };
    }

    private static Task Submit(OrgFabricEngine engine, string msg = "Start", string key = "A", string corr = "run") =>
        engine.SubmitExternalAsync(corr, "Client", "Desk", msg, new() { ["id"] = key }, $"e-{key}");

    [Theory]
    [InlineData(null, 1, 0.60, false)]
    [InlineData("0.50", 2, 1.00, true)]
    [InlineData("1.01", 0, 0.00, true)]
    [InlineData("0.00", 3, 0.00, false)]
    public async Task FixedCostIsReservedBeforeDispatch(string? price, int expectedCalls, double spent, bool escalate)
    {
        var tool = new Recorder();
        var store = new InMemoryActorStateStore();
        await using var engine = Engine(tool, price, escalate, store);
        if (expectedCalls < 3)
            await Assert.ThrowsAsync<ToolBudgetExceededException>(() => Submit(engine));
        else
            await Submit(engine);

        var snap = engine.Budgets.GetSnapshot("run");
        Assert.Equal(expectedCalls < 3, snap.Breached);
        Assert.Equal(spent, snap.TotalUsd);
        Assert.Equal(0, snap.ReservedUsd);
        var state = await store.LoadOneAsync("Desk", "A", engine.ActiveBundle.Spec.Actors.Single());
        Assert.Equal(true, state!.State.Fields["started"]);
        if (snap.Breached)
        {
            var batch = Assert.Single(state.PendingBatches);
            Assert.True(batch.Dead);
            Assert.Equal(expectedCalls, batch.DeliveredThrough);
            Assert.Contains("Projected USD cost", batch.LastError);
            Assert.Equal(0, await engine.RecoverPendingOutboxesAsync());
            await using var restarted = Engine(tool, price, escalate, store);
            Assert.Equal(0, await restarted.RecoverPendingOutboxesAsync());
            Assert.Equal(spent, restarted.Budgets.GetSnapshot("run").TotalUsd);
        }
        else Assert.Empty(state.PendingBatches);
        Assert.Equal(escalate ? ["Ops:run:BudgetExceeded"] : Array.Empty<string>(), engine.Escalations);
        Assert.Equal(Enumerable.Range(1, expectedCalls), tool.Calls.Select(c => c.Index));
    }

    [Fact]
    public async Task TwoKeysCannotSpendTheSameBalanceWhileAnotherCorrelationIsIndependent()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new Recorder
        {
            OnCall = async ctx =>
            {
                if (ctx.CallerKey == "A")
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }
            }
        };
        await using var engine = Engine(tool);
        var first = Submit(engine, "Once");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0.6, engine.Budgets.GetSnapshot("run").ReservedUsd);
            await Assert.ThrowsAsync<ToolBudgetExceededException>(() => Submit(engine, "Once", "B"));
            await Submit(engine, "Once", "C", "other");
        }
        finally { release.TrySetResult(); }
        await first;
        Assert.Equal(2, tool.Calls.Count);
        Assert.Equal(0.60, engine.Budgets.GetSnapshot("run").TotalUsd);
        Assert.Equal(0.60, engine.Budgets.GetSnapshot("other").TotalUsd);
    }

    [Fact]
    public async Task LostResponseDoesNotFreeOrDoubleChargeAnEffect()
    {
        int attempts = 0;
        var tool = new Recorder
        {
            OnCall = _ => ++attempts == 1 ? Task.FromException(new IOException("lost response")) : Task.CompletedTask
        };
        await using var engine = Engine(tool);
        await Assert.ThrowsAsync<IOException>(() => Submit(engine, "Once"));
        Assert.Equal(0.60, engine.Budgets.GetSnapshot("run").TotalUsd);
        Assert.Equal(1, await engine.RecoverPendingOutboxesAsync());
        Assert.Equal(2, tool.Calls.Count);
        Assert.NotNull(Assert.Single(tool.Calls.Select(c => c.Key).Distinct()));
        Assert.Equal(0.60, engine.Budgets.GetSnapshot("run").TotalUsd);
        Assert.False(engine.Budgets.GetSnapshot("run").Breached);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedPrefixSurvivesAdapterFailure(bool restart)
    {
        // Same three effects and failure point as LangGraph's test_retry_keeps_the_successful_prefix.
        int attempts = 0;
        var tool = new Recorder
        {
            OnCall = _ => ++attempts == 2 ? Task.FromException(new IOException("second reply lost")) : Task.CompletedTask
        };
        var store = new InMemoryActorStateStore();
        var env = new OrgEnvelope("e-A", "run", "Client", "Desk", "Start", new Dictionary<string, object?> { ["id"] = "A" });

        async Task Recover(OrgFabricEngine engine)
        {
            Assert.Equal(3, await engine.RecoverPendingOutboxesAsync());
            var state = await store.LoadOneAsync("Desk", "A", engine.ActiveBundle.Spec.Actors.Single());
            Assert.Empty(state!.PendingBatches);
            var calls = tool.Calls.ToArray();
            Assert.Equal([1, 2, 2, 3], calls.Select(c => c.Index));
            Assert.Equal(calls[1], calls[2]);
            Assert.All(calls, c => Assert.NotNull(c.Key));
            Assert.Equal(3, calls.Select(c => c.Key).Distinct().Count());
            var snap = engine.Budgets.GetSnapshot("run");
            Assert.Equal((0.75, 0.0, false), (snap.TotalUsd, snap.ReservedUsd, snap.Breached));
        }

        await using (var first = Engine(tool, "0.25", store: store))
        {
            var handoff = await first.SubmitExternalWithHandoffAsync(env);
            await Assert.ThrowsAsync<IOException>(() => first.DeliverPendingAsync(handoff));
            var state = await store.LoadOneAsync("Desk", "A", first.ActiveBundle.Spec.Actors.Single());
            var batch = Assert.Single(state!.PendingBatches);
            Assert.Equal((1, 1, false), (batch.DeliveredThrough, batch.Attempts, batch.Dead));
            Assert.True((await first.SubmitExternalWithHandoffAsync(env)).Incomplete);
            Assert.Equal(0.50, first.Budgets.GetSnapshot("run").TotalUsd);
            if (!restart)
            {
                await Recover(first);
                return;
            }
        }
        await using var restarted = Engine(tool, "0.25", store: store);
        Assert.Equal(0.25, restarted.Budgets.GetSnapshot("run").TotalUsd);
        await Recover(restarted);
    }

    [Theory]
    [InlineData("handoff", InboxStatus.Completed, InboxOutcome.Committed)]
    [InlineData("completed", InboxStatus.Failed, InboxOutcome.BudgetExceeded)]
    public async Task InboxNeverReportsCompleteOutputsAfterDenial(string release, string status, string outcome)
    {
        var tool = new Recorder();
        await using var engine = Engine(tool);
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on", LaneRelease: release));
        inbox.Start();
        var env = new OrgEnvelope("e", "run", "Client", "Desk", "Start", new Dictionary<string, object?> { ["id"] = "A" });
        await inbox.AdmitAsync(new IngressSubmission(env, InboxEntryCodec.Sha256Hex("body"), "pod"));
        var entry = await inbox.WaitForTerminalAsync("e", TimeSpan.FromSeconds(10));
        Assert.Equal((status, outcome, false), (entry!.Status, entry.Outcome, entry.OutputsComplete));
        Assert.Single(tool.Calls);
    }

    [Fact]
    public async Task OnlyTheHostCanRetireReplayKeysAfterAcknowledgement()
    {
        var tool = new Recorder();
        await using var engine = Engine(tool, "0.25");
        var env = new OrgEnvelope("e", "run", "Client", "Desk", "Start", new Dictionary<string, object?> { ["id"] = "A" });
        var handoff = await engine.SubmitExternalWithHandoffAsync(env);
        Assert.False(await engine.TryFinalizeToolHistoryAsync("run"));
        Assert.True(await engine.DeliverPendingAsync(handoff));
        Assert.Equal(3, engine.Budgets.GetToolHistoryStats().ReplayKeys);
        Assert.True(await engine.TryFinalizeToolHistoryAsync("run"));
        Assert.Equal(0, engine.Budgets.GetToolHistoryStats().ReplayKeys);
        Assert.Equal(0.75, engine.Budgets.GetSnapshot("run").TotalUsd);
    }

    [Fact]
    public async Task DeadLetterStillOwnsItsPaidPrefix()
    {
        await using var engine = Engine(new Recorder());
        await Assert.ThrowsAsync<ToolBudgetExceededException>(() => Submit(engine));
        var dead = Assert.Single(await engine.ListDeadOutboxBatchesAsync());
        Assert.False(await engine.TryFinalizeToolHistoryAsync("run"));
        Assert.Equal(1, engine.Budgets.GetToolHistoryStats().ReplayKeys);
        // The refused call was never sent, so nobody can have found that it went through.
        Assert.Equal(OrgFabricEngine.OutboxBatchChange.NoFailedCall, (await engine.ConfirmDeadOutboxCallAsync(dead.Batch.BatchId)).Change);
        await engine.DiscardDeadOutboxBatchAsync(dead.Batch.BatchId);
        Assert.True(await engine.TryFinalizeToolHistoryAsync("run"));
        Assert.True(engine.Budgets.GetSnapshot("run").Breached);
    }

    [Fact]
    public async Task ReadonlyCallsAreCheckedBeforeCommit()
    {
        var tool = new Recorder("Lookup");
        await using var engine = Engine(tool);
        await Assert.ThrowsAsync<ToolBudgetExceededException>(() => Submit(engine, "Read"));
        Assert.Single(tool.Calls);
        Assert.Equal(0.60, engine.Budgets.GetSnapshot("run").TotalUsd);
        Assert.Null(await engine.ActorStore.LoadOneAsync("Desk", "A", engine.ActiveBundle.Spec.Actors.Single()));
    }

    [Fact]
    public async Task OrleansApplianceUsesTheEngineBudget()
    {
        var tool = new Recorder();
        await using var engine = Engine(tool);
        var host = new DeclarativeOrleansEffectHost(engine, grains: null!);
        var item = new PendingOutboxItemDto
        {
            Kind = "irreversible_tool", TargetOrTool = "Job", OpOrMsgType = "run",
            IdempotencyKey = "one", ArgsJson = new() { ["index"] = "1" }
        };
        await host.DispatchOutboxItemAsync("run", "Desk", "A", item);
        item.IdempotencyKey = "two";
        await Assert.ThrowsAsync<ToolBudgetExceededException>(() => host.DispatchOutboxItemAsync("run", "Desk", "A", item));
        Assert.Single(tool.Calls);
    }

    [Fact]
    public void ExplicitInvariantChecksCommittedIntentCostEvenWhenRuntimeWouldStop()
    {
        var spec = AorgParser.Parse(Source() + """
            verify Spend {
              bounds { Id: {"A"} max_world_inputs_per_key: 1 }
              input Client: Start -> Desk
              invariant WithinBudget: correlation_cost <= 1.00
            }
            """);
        var report = OrgModelChecker.Verify(spec, spec.Verifications.Single());
        Assert.False(report.Passed);
        Assert.Contains("WithinBudget", report.ViolatedProperty);
    }
}
