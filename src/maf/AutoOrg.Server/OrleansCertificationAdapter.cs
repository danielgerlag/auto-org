using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Storage;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter : IRuntimeTckAdapter
{
    internal static async Task<int> ServeAsync()
    {
        var output = Console.Out;
        Console.SetOut(Console.Error);
        await using var adapter = new OrleansCertificationAdapter();
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var request = JsonNode.Parse(line)!.AsObject();
            var response = await adapter.InvokeAsync(request["op"]!.GetValue<string>(), request["params"]!.AsObject());
            var reply = new JsonObject { ["id"] = request["id"]!.DeepClone(), ["ok"] = response.Ok };
            if (response.Ok) reply["result"] = response.Result;
            else reply["error"] = new JsonObject { ["code"] = response.ErrorCode, ["message"] = response.ErrorMessage };
            await output.WriteLineAsync(reply.ToJsonString());
        }
        return 0;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<TckResponse> InvokeAsync(string op, JsonObject parameters, CancellationToken ct = default)
    {
        if (op == "hello")
            return new(true, JsonSerializer.SerializeToNode(new
            {
                runtime = "Orleans local silo", protocolVersion = RuntimeCertificationHarness.ProtocolVersion,
                capabilities = OrleansCertificationHarness.Operations.Keys.Append("run_model").ToArray()
            })!.AsObject());
        if (parameters["protocol"]?.ToString() != RuntimeCertificationHarness.ProtocolVersion)
            return new(false, ErrorCode: "PROTOCOL", ErrorMessage: $"aorg-server requires {RuntimeCertificationHarness.ProtocolVersion}");
        try
        {
            object result = op switch
            {
                "run_model" => await RunModelAsync(parameters, ct),
                "recovery" => await RecoveryAsync(ct),
                "upgrade" => await UpgradeAsync(ct),
                "policy" => await PolicyAsync(ct),
                "decisions" => await DecisionsAsync(ct),
                "limits" => await LimitsAsync(ct),
                "actor-hops" or "agent-hops" => await HopsAsync(op, ct),
                "agents" => await AgentsAsync(ct),
                "budget" => await BudgetAsync(ct),
                "retry" => await RetryAsync(ct),
                "reentrant" => await ReentrantAsync(ct),
                _ => throw new ArgumentException($"Unknown Orleans probe: {op}")
            };
            return new(true, JsonSerializer.SerializeToNode(result)!.AsObject());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new(false, ErrorCode: ex.GetType().Name, ErrorMessage: ex.Message);
        }
    }

    private static readonly OrgRuntimeConfig Defaults = new(
        new Dictionary<string, ModelTierBinding> { ["model"] = new("stub", Provider: "scripted") },
        new Dictionary<string, DecisionTierBinding>());

    protected virtual OrgRuntimeConfig Bindings(OrgRuntimeConfig config) => config;
    private static OrgBundle Build(string source) => OrgBundle.Build(AorgParser.Parse(source), source);
    protected virtual void ConfigureEngine(OrgFabricEngine engine) { }
    protected virtual IGrainStorage Storage() => new SnapshotStore();
    protected virtual OrleansActorSettings Settings(OrgBundle bundle, OrgRuntimeConfig config, ProofPolicy policy, ProofTrustOptions trust, TimeProvider time)
        => new(bundle, config, policy, trust) { Time = time };

    // Snapshot on write, never keep an activation's mutable record alive across eviction or host restart.
    protected class SnapshotStore : IGrainStorage
    {
        private readonly ConcurrentDictionary<(string, GrainId), byte[]> _states = new();

        public virtual Task ReadStateAsync<T>(string name, GrainId id, IGrainState<T> state)
        {
            if (_states.TryGetValue((name, id), out var snapshot))
                (state.State, state.RecordExists) = (JsonSerializer.Deserialize<T>(snapshot)!, true);
            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string name, GrainId id, IGrainState<T> state)
        {
            _states[(name, id)] = JsonSerializer.SerializeToUtf8Bytes(state.State);
            state.RecordExists = true;
            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string name, GrainId id, IGrainState<T> state)
        {
            _states.TryRemove((name, id), out _);
            state.RecordExists = false;
            return Task.CompletedTask;
        }
    }

    private sealed class Silo(IHost host, OrgFabricEngine engine) : IAsyncDisposable
    {
        public OrgFabricEngine Engine => engine;
        public IGrainFactory Grains => host.Services.GetRequiredService<IGrainFactory>();
        public IReminderTable Reminders => host.Services.GetRequiredService<IReminderTable>();
        public IOrgActorGrain Grain(string key = "K", string actor = "Desk") => Grains.GetGrain<IOrgActorGrain>($"{actor}::{key}");

        public async Task DeactivateAsync()
        {
            var management = Grains.GetGrain<IManagementGrain>(0);
            await UntilAsync(async () =>
            {
                await management.ForceActivationCollection(TimeSpan.Zero);
                return !(await management.GetSimpleGrainStatistics()).Any(s =>
                    s.GrainType.Contains(nameof(OrgActorGrain), StringComparison.Ordinal) && s.ActivationCount > 0);
            }, "grain deactivation");
        }

        public async ValueTask DisposeAsync()
        {
            try { await host.StopAsync(); }
            finally { host.Dispose(); await engine.DisposeAsync(); }
        }
    }

    private async Task<Silo> StartAsync(OrgBundle bundle, CancellationToken ct, OrgRuntimeConfig? config = null,
        IOrgToolAdapter[]? tools = null, IGrainStorage? storage = null, ProofPolicy policy = ProofPolicy.UnsafeUnverified,
        ProofTrustOptions? trust = null, TimeProvider? time = null, IIncomingGrainCallFilter? filter = null)
    {
        config = Bindings(config ?? Defaults);
        trust ??= ProofTrustOptions.None;
        var settings = Settings(bundle, config, policy, trust, time ?? TimeProvider.System);
        var engine = new OrgFabricEngine(bundle, policy, config, tools ?? [], new AutoRespondRoleTaskHandler(),
            modelDrivers: [new ScriptedDriver(this)], proofTrust: trust);
        IHost? host = null;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            host = new HostBuilder()
                .ConfigureLogging(log => log.ClearProviders())
                .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: port, gatewayPort: 0).UseInMemoryReminderService())
                .ConfigureServices(services =>
                {
                    if (filter is not null) services.AddSingleton<IIncomingGrainCallFilter>(filter);
                    services.AddKeyedSingleton("AutoOrgStore", storage ?? Storage());
                    services.AddOrgActorGrains(settings);
                    services.AddSingleton<IOrleansEffectHost>(sp => new DeclarativeOrleansEffectHost(engine, sp.GetRequiredService<IGrainFactory>()));
                }).Build();
            listener.Stop();
            await host.StartAsync(ct);
            var silo = new Silo(host, engine);
            engine.ForwardStatelessActors = true;
            engine.ClusterActorForwarder = DeclarativeOrleansEffectHost.ForwardTo(silo.Grains, bundle.Spec);
            ConfigureEngine(engine);
            return silo;
        }
        catch
        {
            host?.Dispose();
            await engine.DisposeAsync();
            throw;
        }
    }

    private static OrleansEnvelopeDto Input(string type, string id, string key = "K", string actor = "Desk", string? correlation = null)
        => new()
        {
            EnvelopeId = id, CorrelationId = correlation ?? id, Sender = "Client", Target = actor, MsgType = type,
            PayloadJson = new() { ["id"] = JsonSerializer.Serialize(key) }
        };

    private static async Task UntilAsync(Func<Task<bool>> predicate, string what)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!await predicate())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException($"Waiting for {what}");
            await Task.Delay(20);
        }
    }

    private sealed class Tool(string name, Func<string, Task>? during = null) : IOrgToolAdapter
    {
        public string ToolName => name;
        public ConcurrentQueue<(string Value, string? Key)> Calls { get; } = new();
        private int _active;
        public int Peak { get; private set; }

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            string value = args.Values.Single()!.ToString()!;
            Calls.Enqueue((value, ctx.IdempotencyKey));
            lock (Calls) Peak = Math.Max(Peak, ++_active);
            try
            {
                if (during is not null) await during(value);
                return "ok";
            }
            finally { lock (Calls) _active--; }
        }
    }
}
