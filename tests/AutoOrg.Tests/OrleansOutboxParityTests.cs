using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Storage;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Runs actor turns on the MAF engine and on Orleans grains, then compares what they and their effects did and recorded.</summary>
[Trait("Category", "OrleansCertification")]
public sealed partial class OrleansOutboxParityTests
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
          decision Tier(v: Int) -> Int first { v > 5 => 2 else => 1 }
          actor Desk[id: Id] {
            memory Ops
            state {
              found: Str = ""
              price: Int = 0
              tier: Int = 0
            }
            on w: Work from Client {
              let hit = call Lookup.peek(w.id)
              let amount = extern quote(w.id)
              found = hit
              price = amount
              let level = Tier(amount)
              tier = level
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
        IReadOnlyList<string> Tasks,
        IReadOnlyList<string> Spans,
        IReadOnlyList<string> Replay,
        IReadOnlyList<string> Shadow);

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
        using var files = new TempFolder();
        var candidate = Source.Replace("v > 5", "v > 8");
        await File.WriteAllTextAsync(files["candidate.orgir.json"], OrgBundle.Build(AorgParser.Parse(candidate), candidate).ToManifestJson());
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
            TelemetryBinding: new TelemetryBindingEntry(ReplayLogPath: files["replay.jsonl"]),
            ShadowBinding: new ShadowBindingEntry(BundlePath: files["candidate.orgir.json"], DivergenceLogPath: files["shadow.jsonl"]));
        var spans = new ConcurrentQueue<string>();
        using var tracing = CollectTurnSpans(Bundle.Spec.Name, spans);
        var fabricTasks = new DeferredRoleTaskInbox(new InMemoryDeferredRoleTaskStore(), Bundle.Spec.Name);
        await using var engine = new OrgFabricEngine(Bundle, ProofPolicy.UnsafeUnverified, config, tools, fabricTasks, externs);
        engine.Memory.GetSharedBackend("Playbook").Propose("limit=5", "Worker");
        engine.OnSignal += signal =>
        {
            if (Describe(signal) is { } text) signals.Enqueue(text);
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
                    services.AddOrgActorGrains(OrleansTestSettings.For(Bundle, config));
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
            [.. engine.FlightLog.Where(f => f.EventKind != "EXTERNAL_IN").Select(f => $"{f.CorrelationId} {f.Principal} {f.EventKind} {f.Detail}")],
            [.. signals],
            [.. engine.GetExternalOutputs().Select(o => $"{o.CorrelationId} {o.Sender} {o.MsgType} {JsonSerializer.Serialize(o.Payload)}")],
            [.. timed],
            [.. tasks.Select(t => $"{t.ActorName}[{t.ActorKey}] {t.RoleName} {t.TaskName} {JsonSerializer.Serialize(t.ActorStateSnapshot)}")],
            [.. spans],
            files.Lines("replay.jsonl"),
            [.. files.Lines("shadow.jsonl").Select(line => JsonSerializer.Serialize(JsonSerializer.Deserialize<ShadowComparisonRecord>(line)! with { TimestampUtc = default }))]);
    }

    /// <summary>A live signal without its timestamp and measured duration. The ingress signals of the message itself are dropped.</summary>
    private static string? Describe(RealtimeOrgSignal signal)
    {
        var data = JsonSerializer.SerializeToElement(signal.Data);
        string Get(string name) => data.GetProperty(name).ToString();
        return signal.Type switch
        {
            "memory_state" or "actor_state" => $"{signal.Type} {data}",
            "packet" when Get("category") != "external" => $"packet {Get("from")} -> {Get("to")} {Get("label")} {Get("category")}",
            "node_status" when Get("nodeId") != "Client" => $"node_status {Get("nodeId")} {Get("status")}",
            _ => null
        };
    }

    [Theory]
    [InlineData("Desk")]
    [InlineData("Relayer")]
    public async Task TurnsAndEffectsMatchTheFabricEngine(string target)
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
            () => Assert.Equal(fabric.Tasks, orleans.Tasks),
            () => Assert.Equal(fabric.Spans, orleans.Spans),
            () => Assert.Equal(fabric.Replay, orleans.Replay),
            () => Assert.Equal(fabric.Shadow, orleans.Shadow));
        if (target != "Desk") return;
        Assert.Contains("org.outcome=Committed", Assert.Single(fabric.Spans));
        Assert.Contains("\"effectResults\":[\"ok\",7]", Assert.Single(fabric.Replay));
        Assert.Contains("\"Diverged\":true", Assert.Single(fabric.Shadow));
    }

    /// <summary>Three kinds of actors that send what one tunable decides, so the output shows which threshold was used.</summary>
    private static OrgBundle TunableBundle(string version, string threshold)
    {
        var handler = $$"""
            on s: Score from Client {
              let route = Route(s.risk)
              emit Routed(s.id, route) -> External
            }
            """;
        var source = $$"""
            org TunableParity version "{{version}}"
              msg Score(id: Id, risk: Float)
              msg Routed(id: Id, route: Str)
              msg Wait(id: Id)
              msg Open(id: Id)
              task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
              role Owner sla 1h timeout expire
              decision Route(risk: Float) -> Str first { risk >= {{threshold}} => "Review" else => "Auto" }
              actor Desk[id: Id] {
                state {
                  open: Bool = false
                  expired: Bool = false
                }
                {{handler}}
                on timeout Approve { expired = true }
                on w: Wait from Client { stash_until open }
                on o: Open from Client { open = true }
              }
              reentrant actor Queue[id: Id] { state { open: Bool = false } {{handler}} }
              stateless actor Relay { {{handler}} }
            """;
        return OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
    }

    private static OrgRuntimeConfig TunableConfig(params (string Key, double Value)[] tunables) => new(
        new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
        TunableOverrides: tunables.ToDictionary(t => t.Key, t => t.Value));

    private static OrgFabricEngine TunableEngine(OrgBundle bundle, OrgRuntimeConfig config)
        => new(bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler());

    private static async Task<string?> RouteOnFabricAsync(OrgFabricEngine engine, string target, string id)
    {
        await engine.SubmitExternalAsync(id, "Client", target, "Score", new Dictionary<string, object?> { ["id"] = id, ["risk"] = 0.7 }, id);
        return engine.GetExternalOutputs(id).Single().Payload["route"]?.ToString();
    }

    private static async Task<string?> RouteOnOrleansAsync(OrgFabricEngine engine, IGrainFactory grains, string target, string id, string key = "K")
    {
        var actor = engine.ActiveBundle.Spec.Actors.Single(a => a.Name == target);
        Assert.Equal("Committed", await OrleansOrgRouter.DeliverAsync(grains, actor, key, new OrleansEnvelopeDto
        {
            EnvelopeId = id, CorrelationId = id, Sender = "Client", Target = target, MsgType = "Score",
            PayloadJson = new() { ["id"] = $"\"{key}\"", ["risk"] = "0.7" }
        }));
        if (!actor.IsStateless) await OrleansOrgRouter.GetStatefulActor(grains, actor, key).FlushPendingOutboxAsync();
        return engine.GetExternalOutputs(id).Single().Payload["route"]?.ToString();
    }

    private static IHost TunableSilo(OrgFabricEngine engine, OrgRuntimeConfig config, IGrainStorage? storage = null, TimeProvider? time = null, SiloPorts? ports = null)
        => Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: ports?.Silo ?? GetFreePort(), gatewayPort: GetFreePort(), primarySiloEndpoint: ports?.Primary)
                .UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddKeyedSingleton("AutoOrgStore", storage ?? new SharedStorage());
                services.AddOrgActorGrains(OrleansTestSettings.For(engine.ActiveBundle, config, time));
                services.AddSingleton(sp => new OrleansRoleTaskGateway(engine.ActiveBundle, sp.GetRequiredService<IGrainFactory>(), config, autoRespond: false));
                services.AddSingleton<IOrleansRoleTaskDeliverer>(sp => sp.GetRequiredService<OrleansRoleTaskGateway>());
                services.AddSingleton<IOrleansEffectHost>(sp => new DeclarativeOrleansEffectHost(
                    engine, sp.GetRequiredService<IGrainFactory>(), roleTasks: sp.GetRequiredService<OrleansRoleTaskGateway>()));
            })
            .Build();

    /// <summary>Grain state that outlives a silo.</summary>
    internal sealed class SharedStorage : IGrainStorage
    {
        private readonly ConcurrentDictionary<string, object> _states = new();

        public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            if (_states.TryGetValue($"{stateName}/{grainId}", out var stored)) (grainState.State, grainState.RecordExists) = ((T)stored, true);
            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            _states[$"{stateName}/{grainId}"] = grainState.State!;
            grainState.RecordExists = true;
            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
        {
            _states.TryRemove($"{stateName}/{grainId}", out _);
            grainState.RecordExists = false;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("Desk")]
    [InlineData("Queue")]
    [InlineData("Relay")]
    public async Task TunableOverridesDecideOnFabric(string target)
    {
        var bundle = TunableBundle("1.0.0", "tunable(0.80, 0.50..0.90)");
        var config = TunableConfig(("Route#0", 0.6));
        await using var fabric = TunableEngine(bundle, config);
        Assert.Equal("Review", await RouteOnFabricAsync(fabric, target, "e1"));
    }

    [Theory]
    [InlineData("Desk")]
    [InlineData("Queue")]
    public async Task MigrationKeepsTunableOverridesThatFitAndRejectsABundleTheyDoNot(string target)
    {
        var config = TunableConfig(("Route#0", 0.6));
        var next = TunableBundle("2.0.0", "tunable(0.85, 0.50..0.95)");
        OrgBundle[] unfit = [TunableBundle("3.0.0", "tunable(0.85, 0.65..0.95)"), TunableBundle("3.0.0", "0.85")];
        await using var fabric = TunableEngine(TunableBundle("1.0.0", "tunable(0.80, 0.50..0.90)"), config);
        await using var engine = TunableEngine(fabric.ActiveBundle, config);
        var storage = new SharedStorage();
        using (var silo = TunableSilo(engine, config, storage))
        {
            await silo.StartAsync();
            try
            {
                var grains = silo.Services.GetRequiredService<IGrainFactory>();
                var grain = OrleansOrgRouter.GetStatefulActor(grains, engine.ActiveBundle.Spec.Actors.Single(a => a.Name == target), "K");
                Assert.Equal("Review", await RouteOnFabricAsync(fabric, target, "before"));
                Assert.Equal("Review", await RouteOnOrleansAsync(engine, grains, target, "before"));

                await fabric.UpgradeBundleAsync(next);
                Assert.True(await grain.MigrateStateAsync(next.ToManifestJson()));
                Assert.Equal("Review", await RouteOnFabricAsync(fabric, target, "migrated"));
                Assert.Equal("Review", await RouteOnOrleansAsync(engine, grains, target, "migrated"));

                foreach (var bundle in unfit)
                {
                    await Assert.ThrowsAsync<OrgBindingsValidationException>(() => fabric.UpgradeBundleAsync(bundle));
                    await Assert.ThrowsAsync<OrgBindingsValidationException>(() => grain.MigrateStateAsync(bundle.ToManifestJson()));
                    Assert.Equal(next.LawSha256, fabric.ActiveBundle.LawSha256);
                    Assert.Equal(next.ToManifestJson(), (await grain.InspectStateAsync()).ActiveBundleJson);
                }
            }
            finally { await silo.StopAsync(); }
        }

        using var restarted = TunableSilo(engine, config, storage);
        await restarted.StartAsync();
        try
        {
            Assert.Equal("Review", await RouteOnOrleansAsync(engine, restarted.Services.GetRequiredService<IGrainFactory>(), target, "restarted"));
        }
        finally { await restarted.StopAsync(); }
    }

    [Fact]
    public async Task GrainWhoseStoredBundleNoLongerFitsTheOverridesRejectsMessagesUntilItMigrates()
    {
        var storage = new SharedStorage();
        var stored = TunableBundle("2.0.0", "tunable(0.85, 0.50..0.95)");
        await using (var before = TunableEngine(TunableBundle("1.0.0", "tunable(0.80, 0.50..0.90)"), TunableConfig()))
        {
            using var silo = TunableSilo(before, TunableConfig(), storage);
            await silo.StartAsync();
            var grain = silo.Services.GetRequiredService<IGrainFactory>().GetGrain<IOrgActorGrain>("Desk::K");
            Assert.True(await grain.MigrateStateAsync(stored.ToManifestJson()));
            // Stops between the commit that releases a message and its replay.
            foreach (var type in new[] { "Wait", "Open" })
                await grain.CommitEnvelopeAsync(new OrleansEnvelopeDto
                {
                    EnvelopeId = type, CorrelationId = "K", Sender = "Client", Target = "Desk", MsgType = type, PayloadJson = new() { ["id"] = "\"K\"" }
                });
            await silo.StopAsync();
        }

        var config = TunableConfig(("Route#0", 0.3));
        await using var engine = TunableEngine(TunableBundle("3.0.0", "tunable(0.40, 0.10..0.90)"), config);
        using var restarted = TunableSilo(engine, config, storage);
        await restarted.StartAsync();
        try
        {
            var grains = restarted.Services.GetRequiredService<IGrainFactory>();
            var grain = grains.GetGrain<IOrgActorGrain>("Desk::K");
            await Assert.ThrowsAsync<OrgBindingsValidationException>(() => RouteOnOrleansAsync(engine, grains, "Desk", "unfit"));
            await Assert.ThrowsAsync<OrgBindingsValidationException>(() => grain.FlushPendingOutboxAsync());
            var replay = Assert.Single((await grain.InspectStateAsync()).PendingOutbox);
            Assert.Equal(("Wait", 0), (replay.ReplayEnvelope?.EnvelopeId, replay.Attempts));
            const string deadline = "sla:Owner:Approve:K:hash";
            await Assert.ThrowsAsync<OrgBindingsValidationException>(() => grain.TriggerReminderForTestAsync(deadline));

            Assert.True(await grain.MigrateStateAsync(engine.ActiveBundle.ToManifestJson()));
            Assert.Equal("Review", await RouteOnOrleansAsync(engine, grains, "Desk", "unfit"));
            Assert.Contains("Wait", (await grain.InspectStateAsync()).ProcessedEnvelopeIds);
            // The next tick of the reminder still runs the timeout handler.
            await grain.TriggerReminderForTestAsync(deadline);
            Assert.Equal("true", (await grain.InspectStateAsync()).FieldsJson["expired"]);
        }
        finally { await restarted.StopAsync(); }
    }

    [Fact]
    public async Task SiloDoesNotStartWithoutActorSettings()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                .AddMemoryGrainStorage("AutoOrgStore")
                .UseInMemoryReminderService())
            .Build();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());
        Assert.Contains(nameof(OrleansActorSettings), error.ToString());
    }

    [Theory]
    [InlineData("Route#0", 0.95)]
    [InlineData("Route#0", double.NaN)]
    [InlineData("Missing#0", 0.6)]
    public void BothHostsRejectOverridesTheirBundleWasNotProvenFor(string key, double value)
    {
        var bundle = TunableBundle("1.0.0", "tunable(0.80, 0.50..0.90)");
        var config = TunableConfig((key, value));
        Assert.Throws<OrgBindingsValidationException>(() => TunableEngine(bundle, config));
        Assert.Throws<OrgBindingsValidationException>(() => OrleansTestSettings.For(bundle, config));
    }

    [Fact]
    public void UtilityDecisionTunablesCanBeOverridden()
    {
        const string source = """
            org UtilityTunables version "1.0.0"
              decision Rank(x: Float) -> Float utility {
                require x >= tunable(0.5, 0.1..0.9)
                maximize + 1.0 * linear(tunable(1.0, 0.5..2.0), 0..4)
              }
            """;
        var spec = AorgParser.Parse(source);
        var overrides = new Dictionary<string, double> { ["Rank#0"] = 0.2, ["Rank#1"] = 2.0 };
        OrgBindingsLoader.ValidateTunables(overrides, spec);
        Assert.Equal(0.5, ExprEvaluator.EvaluateDecision(spec.Decisions[0], new Dictionary<string, object?> { ["x"] = 0.3 }, overrides));

        overrides["Rank#1"] = 2.5;
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.ValidateTunables(overrides, spec));
    }

    [Theory]
    [InlineData("[delivery]\nmax_waiters_per_key = 2", "max_waiters_per_key")]
    [InlineData("[delivery]\nreceiver_wait_ms = 50", "receiver_wait_ms")]
    [InlineData("[delivery]\nreceiver_wait_ms = 50\n[delivery.targets.Left]\nmax_concurrency = 0", "receiver_wait_ms")]
    [InlineData("[delivery]\nreceiver_wait_ms = 50\nmax_waiters_per_key = 0\nmax_hops = 4\ninternal_concurrency = 8\nretry_concurrency = 4\nretry_backoff_ms = [10, 500]\n[delivery.targets.Left]\nmax_concurrency = 1", null)]
    public void DeliverySettingsThatGrainsCannotApplyAreRefused(string toml, string? refused)
    {
        var config = OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(toml), CycleBundle.Spec, null);
        if (refused is null) OrleansTestSettings.For(CycleBundle, config);
        else Assert.Contains(refused, Assert.Throws<OrgBindingsValidationException>(() => OrleansTestSettings.For(CycleBundle, config)).Message);
    }
    [Theory]
    [InlineData("59s", "1m", "after 59s")]
    [InlineData("1m", "30s", "every 30s")]
    [InlineData("60s", "1m", null)]
    public void DeploymentChecksBothReminderDurations(string after, string every, string? refused)
    {
        var source = $$"""
            org Clock version "1.0"
              msg Arm(id: Id)
              actor Alarm[id: Id] {
                state { hits: Int = 0 }
                on a: Arm from Client { reminder wake after {{after}} every {{every}} }
                on reminder wake { hits = hits + 1 }
              }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        var config = OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(""), bundle.Spec, null);
        void Validate() => OrleansActorSettings.ValidateDeployment(bundle.Spec, config, false, "webhook");
        if (refused is null)
        {
            Validate();
            OrleansTestSettings.For(bundle, config);
            return;
        }
        var error = Assert.Throws<OrgBindingsValidationException>(Validate);
        Assert.Contains($"Alarm reminder wake {refused}", error.Message);
        Assert.Contains("1m", error.Message);
        Assert.Throws<OrgBindingsValidationException>(() => OrleansTestSettings.For(bundle, config));
    }

    [Fact]
    public void DeploymentChecksUpgradeQueueAndApprovalModesBeforeStartup()
    {
        var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        void Validate(bool watch = false, string mode = "deferred", OrgRuntimeConfig? settings = null)
            => OrleansActorSettings.ValidateDeployment(Bundle.Spec, settings ?? config, watch, mode);
        Validate();
        Assert.Contains("--watch", Assert.Throws<NotSupportedException>(() => Validate(true)).Message);
        Assert.Contains("deferred", Assert.Throws<NotSupportedException>(() => Validate(mode: "webhook")).Message);
        Assert.Contains("[ingress] max_waiters_per_key", Assert.Throws<OrgBindingsValidationException>(() =>
            Validate(settings: config with { IngressBinding = new(MaxWaitersPerKey: 1) })).Message);
        Assert.Contains("[delivery] max_waiters_per_key", Assert.Throws<OrgBindingsValidationException>(() =>
            Validate(settings: config with { DeliveryBinding = new(MaxWaitersPerKey: 1) })).Message);
    }

    private const string CycleSource = """
        org HopParity version "1.0.0"
          msg Open(id: Id)
          msg Ping(id: Id)
          msg Pong(id: Id)
          msg Ask(id: Id)
          msg Seen(id: Id)
          role Owner sla 1h timeout expire
          actor Left[id: Id] {
            state { open: Bool = false n: Int = 0 }
            on o: Open from Client { open = true }
            on p: Ping from Client | Partner {
              stash_until open
              n = n + 1
              emit Pong(p.id) -> Right
            }
          }
          actor Right[id: Id] {
            state { n: Int = 0 }
            on p: Pong from Left {
              n = n + 1
              emit Ask(p.id) -> Helper
              emit Seen(p.id) -> External
            }
          }
          agent Helper {
            model "m" turns 2
            receives Ask
            emits Ask -> Partner
            escalates Owner
            "Ask."
          }
          agent Partner {
            model "m" turns 2
            receives Ask
            emits Ping -> Left
            escalates Owner
            "Ping."
          }
        """;

    private static readonly OrgBundle CycleBundle = OrgBundle.Build(AorgParser.Parse(CycleSource), CycleSource);

    private sealed class EmitOnce(AgentCapabilityShell shell, string tool) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await shell.BoundTools.OfType<AIFunction>().Single(t => t.Name == tool)
                .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = "K-7" }), cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>
    /// Runs a cycle through two actors and two agents, started by a message that was stashed first. Returns what stopped it, how
    /// often each receiver ran, and the inbox entry its outputs belong to.
    /// </summary>
    private static async Task<(string Stopped, int Left, int Right, string?[] Roots)> RunCycleAsync(int maxHops, bool orleans)
    {
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("stub", "chat_completions") }, new Dictionary<string, DecisionTierBinding>(),
            DeliveryBinding: new DeliveryBindingEntry(MaxHops: maxHops));
        await using var engine = new OrgFabricEngine(CycleBundle, ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler())
            .RegisterExternalAgent("Helper", shell => new ChatClientAgent(new EmitOnce(shell, "emit_Ask_to_Partner"), name: shell.AgentName))
            .RegisterExternalAgent("Partner", shell => new ChatClientAgent(new EmitOnce(shell, "emit_Ping_to_Left"), name: shell.AgentName));
        var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnSignal += signal =>
        {
            if (signal.Data is FlightEvent { EventKind: "DELIVERY_MAX_HOPS_EXCEEDED" } flight) stopped.TrySetResult($"{flight.Principal} {flight.Detail}");
        };
        string[] messages = ["Ping", "Open"];
        if (orleans)
        {
            using var host = Host.CreateDefaultBuilder()
                .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: GetFreePort(), gatewayPort: GetFreePort())
                    .AddMemoryGrainStorage("AutoOrgStore")
                    .UseInMemoryReminderService())
                .ConfigureServices(services =>
                {
                    services.AddOrgActorGrains(OrleansTestSettings.For(CycleBundle, config));
                    services.AddSingleton<IOrleansEffectHost>(sp => new DeclarativeOrleansEffectHost(engine, sp.GetRequiredService<IGrainFactory>()));
                })
                .Build();
            await host.StartAsync();
            try
            {
                var grains = host.Services.GetRequiredService<IGrainFactory>();
                engine.ForwardStatelessActors = true;
                engine.ClusterActorForwarder = DeclarativeOrleansEffectHost.ForwardTo(grains, CycleBundle.Spec);
                var left = CycleBundle.Spec.Actors.Single(a => a.Name == "Left");
                foreach (var message in messages)
                    await OrleansOrgRouter.DeliverAsync(grains, left, "K-7", new OrleansEnvelopeDto
                    {
                        EnvelopeId = message, CorrelationId = "corr-1", Sender = "Client", Target = "Left", MsgType = message,
                        PayloadJson = new() { ["id"] = "\"K-7\"" }, InboxRootEnvelopeId = $"root-{message}"
                    });
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(20));
                // Left can stop the cycle while Right is still sending the rest of its effects.
                await UntilAsync(() => Task.FromResult(engine.GetExternalOutputs().Count > 0), "the output");
            }
            finally { await host.StopAsync(); }
        }
        else
        {
            foreach (var message in messages)
            {
                var handoff = await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope(
                    message, "corr-1", "Client", "Left", message, new Dictionary<string, object?> { ["id"] = "K-7" }, $"root-{message}"));
                await engine.DeliverPendingAsync(handoff);
            }
        }

        int Turns(string principal) => engine.FlightLog.Count(f => f.EventKind == "ACTOR_TURN" && f.Principal == principal);
        return (await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1)), Turns("Left[K-7]"), Turns("Right[K-7]"),
            [.. engine.GetExternalOutputs().Select(o => o.RootEnvelopeId)]);
    }

    [Theory]
    [InlineData(2, "Agent:Helper dropped emit Ask -> Partner at hop 3 (max_hops=2)")]
    [InlineData(3, "Left[K-7] dropped emit Pong -> Right at hop 4 (max_hops=3)")]
    [InlineData(4, "Right[K-7] dropped emit Ask -> Helper at hop 5 (max_hops=4)")]
    public async Task MaxHopsStopsACycleAtTheSameHopAsTheFabricEngine(int maxHops, string stopped)
    {
        var fabric = await RunCycleAsync(maxHops, orleans: false);
        var orleans = await RunCycleAsync(maxHops, orleans: true);

        Assert.Equal(stopped, fabric.Stopped);
        Assert.Equal((fabric.Stopped, fabric.Left, fabric.Right), (orleans.Stopped, orleans.Left, orleans.Right));
        // The agent's emits stay with the message that started the cycle, not the one that released it.
        Assert.Equal(["root-Ping"], fabric.Roots);
        Assert.Equal(fabric.Roots, orleans.Roots);
    }
}
