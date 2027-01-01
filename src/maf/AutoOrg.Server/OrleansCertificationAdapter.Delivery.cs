using System.Net;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    private async Task<object> LimitsAsync(CancellationToken ct)
    {
        const string source = """
            org Limits version "1.0.0"
              msg Send(id: Id)
              msg Work(id: Id)
              readonly tool Lookup { peek(id: Id) -> Str }
              actor Desk[id: Id] {
                state { sent: Bool = false }
                on s: Send from Client { sent = true emit Work(s.id) -> Busy }
              }
              actor Busy[id: Id] {
                state { hits: Int = 0 }
                on w: Work from Client | Desk { let hit = call Lookup.peek(w.id) hits = hits + 1 }
              }
            """;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = new Tool("Lookup", value => value == "C" ? Task.CompletedTask : release.Task);
        var config = Defaults with { DeliveryBinding = new(ReceiverWaitMs: 20, RetryBackoffMinMs: 5, RetryBackoffMaxMs: 10,
            Targets: new Dictionary<string, DeliveryTargetEntry> { ["Busy"] = new(1) }) };
        await using var silo = await StartAsync(Build(source), ct, config, [lookup]);
        var external = Task.WhenAll(silo.Grain("A", "Busy").ReceiveEnvelopeAsync(Input("Work", "one", "A", "Busy")),
            silo.Grain("B", "Busy").ReceiveEnvelopeAsync(Input("Work", "two", "B", "Busy")));
        var sender = silo.Grain("C");
        object waiting;
        int started;
        try
        {
            await UntilAsync(() => Task.FromResult(!lookup.Calls.IsEmpty), "first turn");
            await sender.ReceiveEnvelopeAsync(Input("Send", "three", "C"));
            await UntilAsync(async () => (await sender.InspectStateAsync()).PendingOutbox.SingleOrDefault() is not { Deferrals: 0 }, "target refusal");
            waiting = (await sender.InspectStateAsync()).PendingOutbox.Select(i => new { attempts = i.Attempts, error = i.LastError }).ToArray();
            started = lookup.Calls.Count;
        }
        finally { release.TrySetResult(); await external; }
        await UntilAsync(async () => (await sender.InspectStateAsync()).PendingOutbox.Count == 0, "retry");
        var receiver = await silo.Grain("C", "Busy").InspectStateAsync();
        return new { busy = new { waiting, started, concurrent = lookup.Peak, calls = lookup.Calls.Select(c => c.Value).Order(), hits = receiver.FieldsJson["hits"] } };
    }

    private async Task<object> BudgetAsync(CancellationToken ct)
    {
        const string source = """
            org Budget version "1.0.0"
              msg Charge(id: Id)
              role Lead sla 1h timeout expire
              budget Cap { max_usd_per_correlation: 0.15 on_exceeded: escalate(Lead) }
              irreversible tool Ledger { charge(id: Id) -> Str }
              actor Desk[id: Id] {
                state { started: Bool = false }
                on c: Charge from Client { started = true call Ledger.charge(c.id) }
              }
            """;
        var config = Defaults with { ToolBindings = new Dictionary<string, ToolBindingEntry> { ["Ledger"] = new("native", CostUsdPerCall: 0.10) } };
        var ledger = new Tool("Ledger");
        await using var silo = await StartAsync(Build(source), ct, config, [ledger]);
        foreach (string key in new[] { "A", "B", "C" })
        {
            var grain = silo.Grain(key);
            await grain.CommitEnvelopeAsync(Input("Charge", $"charge-{key}", key, correlation: key == "C" ? "control" : "cap"));
            await grain.FlushPendingOutboxAsync();
        }
        var snapshot = silo.Engine.Budgets.GetSnapshot("cap");
        return new { budget = new
        {
            calls = ledger.Calls.Select(c => c.Value), spent = snapshot.TotalUsd, breached = snapshot.Breached,
            control = silo.Engine.Budgets.GetSnapshot("control").Breached, escalations = silo.Engine.Escalations,
            dead = (await silo.Grain("B").InspectStateAsync()).DeadOutbox.Select(i => i.TurnEnvelopeId)
        } };
    }

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => _start.AddTicks(Interlocked.Read(ref _ticks));
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private async Task<object> RetryAsync(CancellationToken ct)
    {
        const string source = """
            org Retry version "1.0.0"
              msg Work(id: Id)
              irreversible tool Ledger { post(id: Id) -> Str }
              actor Desk[id: Id] {
                state { started: Bool = false }
                on w: Work from Client { started = true call Ledger.post(w.id) }
              }
            """;
        var time = new Clock();
        var failed = new HashSet<string>();
        var ledger = new Tool("Ledger", value => failed.Add(value) ? throw new IOException("connection lost") : Task.CompletedTask);
        await using var silo = await StartAsync(Build(source), ct, tools: [ledger], time: time);
        foreach (string key in new[] { "early", "late" })
        {
            var grain = silo.Grain(key);
            await grain.CommitEnvelopeAsync(Input("Work", key, key));
            try { await grain.FlushPendingOutboxAsync(); }
            catch (IOException) { }
            time.Advance(TimeSpan.FromHours(23) - (key == "early" ? TimeSpan.FromTicks(1) : TimeSpan.Zero));
            await grain.FlushPendingOutboxAsync();
        }
        var states = await Task.WhenAll(silo.Grain("early").InspectStateAsync(), silo.Grain("late").InspectStateAsync());
        return new { window = new { calls = ledger.Calls.Select(c => c.Value), keys = ledger.Calls.Select(c => c.Key), pending = states.Sum(s => s.PendingOutbox.Count),
            dead = states.SelectMany(s => s.DeadOutbox).Select(i => i.TurnEnvelopeId) } };
    }

    private sealed class Client(Func<CancellationToken, Task> run) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await run(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedDriver(OrleansCertificationAdapter adapter) : IOrgModelDriver
    {
        public string Name => "scripted";
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier) => false;
        public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
        {
            var client = adapter.Model(request.Agent.Name, request.Tools);
            var agent = new ChatClientAgent(request.Wrap(client), instructions: request.Instructions, name: request.Agent.Name, tools: request.Tools);
            return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
        }
    }

    private static Task<object?> Call(IList<AITool> tools, string tool, Dictionary<string, object?> args, CancellationToken ct)
        => tools.OfType<AIFunction>().Single(t => t.Name == tool).InvokeAsync(new AIFunctionArguments(args), ct).AsTask();

    protected virtual IChatClient Model(string agent, IList<AITool> tools) => new Client(token => agent switch
    {
        "One" or "Two" => Call(tools, "private_write_scratch", new() { ["key"] = "k", ["value"] = agent }, token),
        "Worker" => throw new HttpRequestException("Rejected", null, HttpStatusCode.BadRequest),
        "Relay" or "Mirror" => Call(tools, agent == "Relay" ? "emit_Pass_to_Mirror" : "emit_Pass_to_Relay",
            new() { ["id"] = "K" }, token),
        _ => throw new NotSupportedException(agent)
    });

    private async Task<object> HopsAsync(CancellationToken ct)
    {
        const string source = """
            org Hops version "1.0.0"
              msg Ping(id: Id)
              msg Pass(id: Id)
              actor Left[id: Id] {
                state { hits: Int = 0 }
                on p: Ping from Client | Right { hits = hits + 1 emit Ping(p.id) -> Right }
              }
              actor Right[id: Id] {
                state { hits: Int = 0 }
                on p: Ping from Left { hits = hits + 1 emit Ping(p.id) -> Left }
              }
              role Lead sla 1h timeout expire
              agent Relay { model "model" turns 3 receives Pass emits Pass -> Mirror escalates Lead "Relay." }
              agent Mirror { model "model" turns 3 receives Pass emits Pass -> Relay escalates Lead "Mirror." }
            """;
        await using var silo = await StartAsync(Build(source), ct, Defaults with { DeliveryBinding = new(MaxHops: 2) });
        var engine = silo.Engine;
        string[] Dropped(string correlation) => engine.FlightLog.Where(e => e.CorrelationId == correlation && e.EventKind == "DELIVERY_MAX_HOPS_EXCEEDED")
            .Select(e => $"{e.Principal} {e.Detail}").ToArray();
        await silo.Grain("K", "Left").ReceiveEnvelopeAsync(Input("Ping", "actors", actor: "Left"));
        await UntilAsync(() => Task.FromResult(Dropped("actors").Length > 0), "actor hop limit");
        await engine.SubmitExternalAsync("agents", "Client", "Relay", "Pass", new() { ["id"] = "K" }, "pass", ct);
        return new
        {
            actors = new { turns = engine.FlightLog.Count(e => e.EventKind == "ACTOR_TURN"), dropped = Dropped("actors") },
            agents = new { turns = engine.FlightLog.Count(e => e.EventKind == "AGENT_RUN"), dropped = Dropped("agents") }
        };
    }

    private async Task<object> AgentsAsync(CancellationToken ct)
    {
        const string source = """
            org Agents version "1.0.0"
              msg Start(id: Id)
              msg Ask(id: Id)
              msg Note(id: Id)
              msg Answer(id: Id)
              role Lead sla 1h timeout expire
              actor Desk[id: Id] {
                state { sent: Bool = false }
                on s: Start from Client { sent = true emit Ask(s.id) -> Worker }
                on n: Note from Client { emit Note(n.id) -> One emit Note(n.id) -> Two }
              }
              agent Worker { model "model" turns 3 receives Ask emits Answer -> External escalates Lead "Answer." }
              agent One { model "model" turns 3 private_memory { scratch : kv } receives Note escalates Lead "Note." }
              agent Two { model "model" turns 3 private_memory { scratch : kv } receives Note escalates Lead "Note." }
            """;
        await using var silo = await StartAsync(Build(source), ct);
        var engine = silo.Engine;
        var grain = silo.Grain();
        await grain.CommitEnvelopeAsync(Input("Note", "notes"));
        await grain.FlushPendingOutboxAsync();
        var memory = engine.Memory;
        static string Access(Action call)
        {
            try { call(); return "allowed"; }
            catch (MemoryAccessDeniedException ex) { return ex.GetType().Name; }
        }
        var privateMemory = new
        {
            read = Access(() => memory.ReadPrivate("Two", "One", "scratch")),
            write = Access(() => memory.WritePrivate("Two", "One", "scratch", "k", "overwrite")),
            first = memory.ReadPrivate("One", "One", "scratch"), second = memory.ReadPrivate("Two", "Two", "scratch")
        };
        await grain.CommitEnvelopeAsync(Input("Start", "failure"));
        await grain.FlushPendingOutboxAsync();
        var state = await grain.InspectStateAsync();
        return new { privateMemory, failure = new
        {
            errors = engine.FlightLog.Count(e => e.EventKind == "AGENT_ERROR"),
            escalated = engine.FlightLog.Count(e => e.EventKind == "AGENT_ERROR_ESCALATE"),
            roles = engine.Escalations.Where(e => e.Contains(":failure:")).Select(e => string.Join(":", e.Split(':').Take(3))),
            pending = state.PendingOutbox.Count, dead = state.DeadOutbox.Count
        } };
    }
}
