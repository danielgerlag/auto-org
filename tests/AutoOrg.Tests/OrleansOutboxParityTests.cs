using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Runs one actor turn on the MAF engine and on Orleans grains, then compares what each effect did and recorded.</summary>
[Trait("Category", "OrleansCertification")]
public sealed class OrleansOutboxParityTests
{
    private const string Source = """
        org OutboxParity version "1.0.0"
          msg Work(id: Id, note: Str)
          msg Relay(note: Str)
          msg Done(id: Id)
          readonly tool Lookup { peek(id: Id) -> Str }
          irreversible tool Ledger { charge(id: Id) -> Str }
          extern quote(id: Id) -> Int
          memory Audit: log Internal
          memory Playbook: kv Internal
          group Ops {
            Audit: read | append
            Playbook: read | propose | curate
          }
          task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          role Owner sla 1h timeout expire
          actor Desk[id: Id] {
            memory Ops
            state {
              found: Str = ""
              price: Int = 0
            }
            on w: Work from Client {
              let hit = call Lookup.peek(w.id)
              let amount = extern quote(w.id)
              found = hit
              price = amount
              call Ledger.charge(w.id)
              append Audit(w.note)
              curate Playbook(w.note)
              assign Approve(w.id) -> {Owner} on_hash w.id
              escalate Owner reason "review"
              emit Done(w.id) -> External
            }
          }
          stateless actor Relayer {
            memory Ops
            on r: Relay from Client {
              let hit = call Lookup.peek(r.note)
              call Ledger.charge(r.note)
              append Audit(r.note)
            }
          }
        """;

    private static readonly OrgBundle Bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);

    /// <summary>Recorded by the turn itself, which grains own on Orleans, not by one of its effects.</summary>
    private static readonly HashSet<string> TurnEvents = ["EXTERNAL_IN", "ACTOR_TURN"];

    private sealed class RecordingTool(string name, ConcurrentQueue<string> calls) : IOrgToolAdapter
    {
        public string ToolName => name;
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            calls.Enqueue($"{name}.{opName} {ctx}");
            return Task.FromResult<object?>("ok");
        }
    }

    private sealed class FixedQuote(ConcurrentQueue<string> calls) : IOrgExternDispatcher
    {
        public Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            calls.Enqueue($"{externName} {ctx}");
            return Task.FromResult<object?>(7);
        }
    }

    private sealed record Observed(
        IReadOnlyList<string> Calls,
        IReadOnlyList<string> Flights,
        IReadOnlyList<string> Signals,
        IReadOnlyList<string> Outputs,
        IReadOnlyList<string> TimedEffects,
        IReadOnlyList<string> Tasks);

    private static OrgEnvelope Input(string target) => target == "Desk"
        ? new("e1", "corr-1", "Client", "Desk", "Work", new Dictionary<string, object?> { ["id"] = "K-7", ["note"] = "limit=5" })
        : new("e1", "corr-1", "Client", "Relayer", "Relay", new Dictionary<string, object?> { ["note"] = "limit=5" });

    private static async Task<Observed> ObserveAsync(string target, bool orleans)
    {
        var calls = new ConcurrentQueue<string>();
        var signals = new ConcurrentQueue<string>();
        var timed = new ConcurrentQueue<string>();
        IOrgToolAdapter[] tools = [new RecordingTool("Lookup", calls), new RecordingTool("Ledger", calls)];
        var externs = new FixedQuote(calls);
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var fabricTasks = new DeferredRoleTaskInbox(new InMemoryDeferredRoleTaskStore(), Bundle.Spec.Name);
        await using var engine = new OrgFabricEngine(Bundle, ProofPolicy.UnsafeUnverified, config, tools, fabricTasks, externs);
        engine.Memory.Propose("Worker", [new MemoryGroupBinding("Ops", null)], "Playbook", "limit=5");
        engine.OnSignal += signal =>
        {
            if (Describe(signal, target) is { } text) signals.Enqueue(text);
        };
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "aorg.delivery.effect_latency") listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            if (map.GetValueOrDefault("org.name") == Bundle.Spec.Name) timed.Enqueue(map["effect.kind"]!);
        });
        meters.Start();

        IReadOnlyList<DeferredRoleTaskRecord> tasks;
        if (orleans)
        {
            using var host = Host.CreateDefaultBuilder()
                .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService())
                .ConfigureServices(services =>
                {
                    services.AddSingleton(Bundle);
                    services.AddSingleton(sp => new OrleansRoleTaskGateway(Bundle, sp.GetRequiredService<IGrainFactory>(), config, autoRespond: false));
                    services.AddSingleton<IOrleansRoleTaskDeliverer>(sp => sp.GetRequiredService<OrleansRoleTaskGateway>());
                    services.AddSingleton<IOrleansEffectHost>(sp => new DeclarativeOrleansEffectHost(
                        engine, sp.GetRequiredService<IGrainFactory>(), roleTasks: sp.GetRequiredService<OrleansRoleTaskGateway>()));
                })
                .Build();
            await host.StartAsync();
            try
            {
                var grains = host.Services.GetRequiredService<IGrainFactory>();
                var actor = Bundle.Spec.Actors.Single(a => a.Name == target);
                var input = Input(target);
                var key = OrgStepKernel.ResolveEntityKey(actor, input.Payload);
                var dto = new OrleansEnvelopeDto
                {
                    EnvelopeId = input.EnvelopeId,
                    CorrelationId = input.CorrelationId,
                    Sender = input.Sender,
                    Target = input.Target,
                    MsgType = input.MsgType,
                    PayloadJson = input.Payload.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value))
                };
                Assert.Equal("Committed", await OrleansOrgRouter.DeliverAsync(grains, actor, key, dto));
                if (!actor.IsStateless)
                {
                    var grain = OrleansOrgRouter.GetStatefulActor(grains, actor, key);
                    await grain.FlushPendingOutboxAsync();
                    var state = await grain.InspectStateAsync();
                    Assert.Empty(state.PendingOutbox);
                    Assert.Empty(state.DeadOutbox);
                }
                tasks = await host.Services.GetRequiredService<OrleansRoleTaskGateway>().Inbox.ListAsync();
            }
            finally { await host.StopAsync(); }
        }
        else
        {
            var input = Input(target);
            await engine.SubmitExternalAsync(input.CorrelationId, input.Sender, input.Target, input.MsgType,
                new Dictionary<string, object?>(input.Payload), input.EnvelopeId);
            tasks = await fabricTasks.ListAsync();
        }

        return new Observed(
            [.. calls],
            [.. engine.FlightLog.Where(f => !TurnEvents.Contains(f.EventKind)).Select(f => $"{f.CorrelationId} {f.Principal} {f.EventKind} {f.Detail}")],
            [.. signals],
            [.. engine.GetExternalOutputs().Select(o => $"{o.CorrelationId} {o.Sender} {o.MsgType} {JsonSerializer.Serialize(o.Payload)}")],
            [.. timed],
            [.. tasks.Select(t => $"{t.ActorName}[{t.ActorKey}] {t.RoleName} {t.TaskName} {JsonSerializer.Serialize(t.ActorStateSnapshot)}")]);
    }

    /// <summary>The effect-level part of a live signal. Turn signals and measured durations are dropped.</summary>
    private static string? Describe(RealtimeOrgSignal signal, string actor)
    {
        var data = JsonSerializer.SerializeToElement(signal.Data);
        string Get(string name) => data.GetProperty(name).ToString();
        return signal.Type switch
        {
            "memory_state" => $"memory_state {data}",
            "packet" when Get("category") != "external" => $"packet {Get("from")} -> {Get("to")} {Get("label")} {Get("category")}",
            "node_status" when Get("nodeId") != "Client" && (Get("nodeId") != actor || Get("status") == "waiting_role")
                => $"node_status {Get("nodeId")} {Get("status")}",
            _ => null
        };
    }

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Theory]
    [InlineData("Desk")]
    [InlineData("Relayer")]
    public async Task EffectsMatchTheFabricEngine(string target)
    {
        var fabric = await ObserveAsync(target, orleans: false);
        var orleans = await ObserveAsync(target, orleans: true);

        Assert.Contains(fabric.Flights, f => f.Contains(" OUTBOX_IRREVERSIBLE_CALL "));
        Assert.Multiple(
            () => Assert.Equal(fabric.Calls, orleans.Calls),
            () => Assert.Equal(fabric.Flights, orleans.Flights),
            () => Assert.Equal(fabric.Signals, orleans.Signals),
            () => Assert.Equal(fabric.Outputs, orleans.Outputs),
            () => Assert.Equal(fabric.TimedEffects, orleans.TimedEffects),
            () => Assert.Equal(fabric.Tasks, orleans.Tasks));
    }
}
