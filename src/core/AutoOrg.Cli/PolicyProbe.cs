using System.Collections.Concurrent;
using System.Globalization;
using AutoOrg.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Verify;

// The local MAF and Orleans adapters submit through different host APIs. Observe
// the same barriers and read the actual destination calls and budget snapshots.
internal sealed class PolicyProbe : IOrgToolAdapter
{
    public string ToolName => "Ledger";
    private readonly ConcurrentQueue<string> _events = new();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static OrgRuntimeConfig Prices(OrgRuntimeConfig config) => config with
    {
        ToolBindings = new Dictionary<string, ToolBindingEntry> { ["Ledger"] = new("native", CostUsdPerCall: 0.60) }
    };

    public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        string key = (string)args["id"]!;
        _events.Enqueue($"call={key}");
        if (key == "first")
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        return "ok";
    }

    private static string Cents(double cost) => (cost * 100).ToString("R", CultureInfo.InvariantCulture);

    public async Task<string[]> RunAsync(string[] actions, OrgFabricEngine engine,
        Func<string, string, Task> charge, Func<Task<bool>> secondDead, CancellationToken ct)
    {
        Task? first = null;
        try
        {
            foreach (var action in actions)
            {
                ct.ThrowIfCancellationRequested();
                switch (action)
                {
                    case "reserve":
                        first = charge("first", "shared");
                        await _entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        _events.Enqueue("reserved=" + Cents(engine.Budgets.GetSnapshot("shared").ReservedUsd));
                        break;
                    case "compete":
                        try { await charge("second", "shared"); }
                        catch (ToolBudgetExceededException) { }
                        _events.Enqueue(engine.Budgets.GetSnapshot("shared").Breached ? "denied" : "allowed");
                        _events.Enqueue(await secondDead() ? "dead" : "live");
                        break;
                    case "control":
                        await charge("third", "other");
                        _events.Enqueue("independent=" + Cents(engine.Budgets.GetSnapshot("other").TotalUsd));
                        break;
                    case "settle":
                        _release.TrySetResult();
                        await (first ?? throw new InvalidDataException("Missing reservation."));
                        var snapshot = engine.Budgets.GetSnapshot("shared");
                        _events.Enqueue("spent=" + Cents(snapshot.TotalUsd));
                        _events.Enqueue("reserved=" + Cents(snapshot.ReservedUsd));
                        break;
                    default: throw new InvalidDataException($"Unknown budget action '{action}'.");
                }
            }
            await CheckReplicasAsync(actions, ct);
            return _events.ToArray();
        }
        finally
        {
            _release.TrySetResult();
            if (first is not null) await first;
        }
    }

    public static int Input(string action) => action switch
    {
        "midpoint" => 5, "equal" => 6, "above" => 7,
        _ => throw new InvalidDataException($"Unknown decision action '{action}'.")
    };

    public static IEnumerable<string> Observe(double score, bool ready, IEnumerable<string> roles)
    {
        yield return "score=" + (score * 1_000_000).ToString("R", CultureInfo.InvariantCulture);
        yield return ready ? "ready" : "waiting";
        foreach (var role in roles) yield return role;
    }

    // Tool prices are local to each host. The distributed ledger applies to
    // agents, so exercise that separate path with two independent engines.
    private async Task CheckReplicasAsync(string[] actions, CancellationToken ct)
    {
        const string source = """
            org ReplicaBudget version "1.0.0"
            msg Ping(id: Id)
            role Lead sla 1h timeout expire
            budget Cap { max_usd_per_correlation: 1.00 on_exceeded: escalate(Lead) }
            agent Echo {
              model "stub" turns 1
              receives Ping
              escalates Lead
              "Answer once."
            }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        var ledger = new InMemoryDistributedBudgetLedger();
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["stub"] = new("stub", Provider: "scripted", InputUsdPer1M: 400) },
            new Dictionary<string, DecisionTierBinding>());
        OrgFabricEngine Replica(ReplicaDriver driver) => new(bundle, ProofPolicy.UnsafeUnverified, config,
            [], new AutoRespondRoleTaskHandler(), modelDrivers: [driver])
            { DistributedBudgetLedger = ledger, DistributedBudgetReserveCents = 60 };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new ReplicaDriver(token =>
        {
            entered.TrySetResult();
            return resume.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        });
        var peer = new ReplicaDriver(_ => Task.CompletedTask);
        await using var first = Replica(owner);
        await using var second = Replica(peer);
        Task Submit(OrgFabricEngine engine, string key, string corr) =>
            engine.SubmitExternalAsync(corr, "Client", "Echo", "Ping", new() { ["id"] = key }, key, ct);
        var active = Submit(first, "owner", "shared");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var initial = await ledger.GetTotalsAsync("shared", ct);
            if (initial != (0, 60)) _events.Enqueue($"replica-reserved={initial.ReservedCents}");
            foreach (var action in actions)
            {
                int before = peer.Calls;
                if (action == "compete")
                {
                    await Submit(second, "competitor", "shared");
                    if (peer.Calls != before || !second.Escalations.Contains("Lead:shared:BudgetExceeded"))
                        _events.Enqueue("replica-denial-missing");
                }
                if (action == "control")
                {
                    await Submit(second, "control", "other");
                    if (peer.Calls != before + 1 || await ledger.GetTotalsAsync("other", ct) != (40, 0))
                        _events.Enqueue("replica-control-failed");
                }
            }
        }
        finally
        {
            resume.TrySetResult();
            await active;
        }
        // A $0.60 reservation with $0.40 actual usage must return $0.20.
        if (owner.Calls != 1 || await ledger.GetTotalsAsync("shared", ct) != (40, 0))
            _events.Enqueue("replica-settlement-failed");
    }

    private sealed class ReplicaDriver(Func<CancellationToken, Task> call) : IOrgModelDriver, IChatClient
    {
        public int Calls;
        public string Name => "scripted";
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier) => false;
        public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken ct)
            => throw new NotSupportedException();
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
        {
            var agent = new ChatClientAgent(request.Wrap(this), instructions: request.Instructions, name: request.Agent.Name, tools: request.Tools);
            return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
        }
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            await call(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))
                { Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 0 } };
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
