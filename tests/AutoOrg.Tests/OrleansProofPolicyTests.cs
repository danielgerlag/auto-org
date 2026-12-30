using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Storage;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Grains hold a stored or offered bundle to the proof policy of their host.</summary>
[Trait("Category", "OrleansCertification")]
public sealed class OrleansProofPolicyTests : IDisposable
{
    private static readonly OrgRuntimeConfig Config = new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly OrleansOutboxParityTests.SharedStorage _storage = new();
    private readonly ConcurrentQueue<string> _delivered = new();
    private readonly LogCapture _logs = new();
    private int _reverified;
    private Exception? _lookupError;

    public void Dispose() => _key.Dispose();

    /// <summary>Trusts the test's key and counts how often a proof is derived again.</summary>
    private ProofTrustOptions Trust => new()
    {
        TrustedKeys = [ProofVerificationKey.FromPem(_key.ExportSubjectPublicKeyInfoPem())],
        Reverifier = _ =>
        {
            Interlocked.Increment(ref _reverified);
            throw new InvalidOperationException("no local proof");
        }
    };

    private const string Response = """
        on a: Approve from Owner {
              let hit = call Lookup.peek(a.id)
              require count < 2
              count = 3
            }
        """;

    private static string Source(string version, int count, string response = Response) => $$"""
        org PolicyDesk version "{{version}}"
          msg Charge(id: Id)
          readonly tool Lookup { peek(id: Id) -> Str }
          irreversible tool Ledger { charge(id: Id) -> Str }
          task Approve(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          role Owner sla 1h timeout expire
          actor Desk[id: Id] {
            state { count: Int = 0 }
            on c: Charge from Client {
              count = {{count}}
              call Ledger.charge(c.id)
            }
            {{response}}
            on timeout Approve { count = 5 }
          }
          verify Desks {
            bounds { Id: {"K"} max_mailboxes: 3 max_agent_steps: 0 }
            input Client: Charge -> Desk
            invariant Small: forall d in Desk: d.count <= 5
          }
        """;

    private static OrgBundle Unsigned(string version, int count)
        => OrgBundle.Build(AorgParser.Parse(Source(version, count)), Source(version, count), new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    private OrgBundle Signed(string version, int count, string response = Response)
    {
        var spec = AorgParser.Parse(Source(version, count, response));
        return ProofCertifier.Seal(spec, Source(version, count, response), ProofCertifier.Certify(spec).Certificate!, _key);
    }

    private async Task WithSiloAsync(OrleansActorSettings settings, Func<IGrainFactory, Task> run)
    {
        using var host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering(siloPort: FreePort(), gatewayPort: FreePort()).UseInMemoryReminderService())
            .ConfigureServices(services =>
            {
                services.AddKeyedSingleton<IGrainStorage>("AutoOrgStore", _storage);
                services.AddSingleton(settings);
                services.AddSingleton<IOrleansEffectHost>(new RecordingEffectHost(_delivered, () => _lookupError));
                services.AddLogging(logging => logging.AddProvider(_logs));
            })
            .Build();
        await host.StartAsync();
        try { await run(host.Services.GetRequiredService<IGrainFactory>()); }
        finally { await host.StopAsync(); }
    }

    private Task OnStrictHostAsync(Func<IGrainFactory, Task> run)
        => WithSiloAsync(new OrleansActorSettings(Signed("3.0.0", 1), Config, ProofPolicy.StrictFormal, Trust), run);

    private static OrleansEnvelopeDto Charge(string id, string key = "K") => new()
    {
        EnvelopeId = id, CorrelationId = key, Sender = "Client", Target = "Desk", MsgType = "Charge", PayloadJson = new() { ["id"] = $"\"{key}\"" }
    };

    /// <summary>Migrates grains to an unsigned bundle on a development host, which stops before it delivers their effects.</summary>
    private Task StoreUnsignedAsync(Func<string, string> damage, params string[] keys)
        => WithSiloAsync(new OrleansActorSettings(Unsigned("1.0.0", 1), Config, ProofPolicy.DevBfs, ProofTrustOptions.None), async grains =>
        {
            foreach (var key in keys)
            {
                var grain = grains.GetGrain<IOrgActorGrain>($"Desk::{key}");
                Assert.True(await grain.MigrateStateAsync(Unsigned("2.0.0", 2).ToManifestJson()));
                Assert.Equal("Committed", (await grain.CommitEnvelopeAsync(Charge("stored", key))).Outcome);
                var stored = new GrainState<OrleansActorRecord>();
                await _storage.ReadStateAsync("orgActor", grain.GetGrainId(), stored);
                stored.State.ActiveBundleJson = damage(stored.State.ActiveBundleJson!);
                await _storage.WriteStateAsync("orgActor", grain.GetGrainId(), stored);
            }
        });

    [Fact]
    public void AHostCannotStartGrainsWithABundleItsPolicyRefuses()
    {
        Assert.Throws<OrgBundleIntegrityException>(() => new OrleansActorSettings(Unsigned("1.0.0", 1), Config, ProofPolicy.StrictFormal, Trust));
        Assert.Throws<OrgBundleIntegrityException>(() => new OrleansActorSettings(Signed("1.0.0", 1), Config, ProofPolicy.StrictFormal, ProofTrustOptions.None));
    }

    [Fact]
    public Task AStrictHostOnlyMigratesAGrainToAProvenBundle() => OnStrictHostAsync(async grains =>
    {
        var grain = grains.GetGrain<IOrgActorGrain>("Desk::K");
        var refused = await Assert.ThrowsAsync<OrgBundleIntegrityException>(() => grain.MigrateStateAsync(Unsigned("4.0.0", 2).ToManifestJson()));
        Assert.Contains("StrictFormal", refused.Message);
        Assert.Null((await grain.InspectStateAsync()).ActiveBundleJson);

        var proven = Signed("4.0.0", 4).ToManifestJson();
        Assert.True(await grain.MigrateStateAsync(proven));
        Assert.Equal("Committed", await grain.ReceiveEnvelopeAsync(Charge("e1")));
        var state = await grain.InspectStateAsync();
        Assert.Equal((proven, "4"), (state.ActiveBundleJson, state.FieldsJson["count"]));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGrainWithARefusedStoredBundleDoesNothingUntilItMigrates(bool altered)
    {
        await StoreUnsignedAsync(json => altered ? json.Replace("\"lawSha256\": \"", "\"lawSha256\": \"0") : json, "K", "K2");
        await OnStrictHostAsync(async grains =>
        {
            var grain = grains.GetGrain<IOrgActorGrain>("Desk::K");
            var error = await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.ReceiveEnvelopeAsync(Charge("e1")));
            Assert.Contains("Desk[K]", error.Message);
            Assert.Contains(altered ? "law_sha256 mismatch" : "StrictFormal", error.Message);
            Assert.Contains(_logs.Errors, line => line.Contains("Desk[K]") && line.Contains(altered ? "law_sha256 mismatch" : "StrictFormal"));

            await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.FlushPendingOutboxAsync());
            await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.TriggerReminderForTestAsync("aorg1:Nudge"));
            await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.ResolveSlaTimeoutAsync("Owner", "Approve", "K", "hash"));
            await grain.TriggerReminderForTestAsync(OrgActorGrainBase.OutboxPendingReminder);
            var held = await grain.InspectStateAsync();
            Assert.Equal(("irreversible_tool", 0), Assert.Single(held.PendingOutbox.Select(item => (item.Kind, item.Attempts))));
            Assert.Equal("2", held.FieldsJson["count"]);
            Assert.Empty(held.ResolvedRoleTaskGates);
            Assert.Empty(_delivered);

            // The silo checks a bundle once, however many grains stored it.
            await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grains.GetGrain<IOrgActorGrain>("Desk::K2").ReceiveEnvelopeAsync(Charge("e1", "K2")));
            Assert.Equal(altered ? 0 : 1, _reverified);

            // An operator can drop an effect instead of letting the migration deliver it.
            var other = grains.GetGrain<IOrgActorGrain>("Desk::K2");
            await other.AcknowledgeOutboxItemAsync((await other.InspectStateAsync()).PendingOutbox.Single().ItemId);

            // The same program is accepted once it is signed.
            foreach (var each in new[] { grain, other })
            {
                Assert.True(await each.MigrateStateAsync(Signed("2.0.0", 2).ToManifestJson()));
                await each.FlushPendingOutboxAsync();
            }
            Assert.Equal(["irreversible_tool K"], _delivered);
            Assert.Equal("Committed", await grain.ReceiveEnvelopeAsync(Charge("e1")));
            Assert.Contains("stored", (await grain.InspectStateAsync()).ProcessedEnvelopeIds);
        });
    }

    [Theory]
    [InlineData("guard")]
    [InlineData("budget")]
    [InlineData("route")]
    public async Task AHeldResponseThatFailsForGoodAfterTheMigrationLetsTheTaskTimeOut(string failure)
    {
        await StoreUnsignedAsync(json => json, "K");
        await OnStrictHostAsync(async grains =>
        {
            var grain = grains.GetGrain<IOrgActorGrain>("Desk::K");
            var response = new OrleansEnvelopeDto
            {
                EnvelopeId = "r1", CorrelationId = "K", Sender = "Owner", Target = "Desk", MsgType = "Approve",
                PayloadJson = new() { ["id"] = "\"K\"", ["role"] = "\"Owner\"", ["hash"] = "\"h\"", ["approved"] = "true" }
            };
            await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.ReceiveEnvelopeAsync(response));
            Assert.True(await grain.MigrateStateAsync(Signed("2.0.0", 2, failure == "route" ? "" : Response).ToManifestJson()));

            if (failure != "route")
            {
                _lookupError = new TimeoutException("try again");
                await Assert.ThrowsAsync<TimeoutException>(() => grain.ReceiveEnvelopeAsync(response));
            }
            await grain.ResolveSlaTimeoutAsync("Owner", "Approve", "K", "h");
            Assert.Equal("2", (await grain.InspectStateAsync()).FieldsJson["count"]);

            _lookupError = failure == "budget" ? new ToolBudgetExceededException("spent") : null;
            if (failure == "guard") Assert.Equal("GuardBlocked", await grain.ReceiveEnvelopeAsync(response));
            else await Assert.ThrowsAnyAsync<Exception>(() => grain.ReceiveEnvelopeAsync(response));
            await grain.ResolveSlaTimeoutAsync("Owner", "Approve", "K", "h");
            Assert.Equal("5", (await grain.InspectStateAsync()).FieldsJson["count"]);
        });
    }

    [Fact]
    public async Task AGrainWhoseStoredBundleCannotBeReadStaysStoppedAndInspectable()
    {
        await StoreUnsignedAsync(_ => "{", "K");
        await OnStrictHostAsync(async grains =>
        {
            var grain = grains.GetGrain<IOrgActorGrain>("Desk::K");
            await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.ReceiveEnvelopeAsync(Charge("e1")));
            var error = await Assert.ThrowsAsync<ActorBundleRejectedException>(() => grain.MigrateStateAsync(Signed("3.0.0", 1).ToManifestJson()));
            Assert.Contains("backup", error.Message);
            Assert.Equal(("2", 1, "{"), await grain.InspectStateAsync() is var s ? (s.FieldsJson["count"], s.PendingOutbox.Count, s.ActiveBundleJson) : default);
        });
    }

    [Fact]
    public async Task TheApplianceGivesItsPolicyToTheGrainsAndTellsCallersThatAnActorIsStopped()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-orleans-policy").FullName;
        try
        {
            var (bundlePath, keyPath, bindingsPath) = (Path.Combine(dir, "org.orgir.json"), Path.Combine(dir, "key.pem"), Path.Combine(dir, "aorg.toml"));
            await File.WriteAllTextAsync(bundlePath, Signed("1.0.0", 1).ToManifestJson());
            await File.WriteAllTextAsync(keyPath, _key.ExportSubjectPublicKeyInfoPem());
            await File.WriteAllTextAsync(bindingsPath, "[ingress]\ninbox = \"off\"\n");
            var port = FreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                BundlePath = bundlePath, BindingsPath = bindingsPath, ProofTrustedKeyPaths = [keyPath], ProofReverify = false, MockTools = true,
                ClusterMode = "orleans", OrleansUseLocalhost = true, OrleansSiloPort = FreePort(), OrleansGatewayPort = FreePort(),
                Port = port, BindHost = "127.0.0.1", PodIp = "127.0.0.1"
            });
            await server.App.StartAsync();
            var grains = server.App.Services.GetRequiredService<IGrainFactory>();
            var grain = grains.GetGrain<IOrgActorGrain>("Desk::K");
            await Assert.ThrowsAsync<OrgBundleIntegrityException>(() => grains.GetGrain<IOrgActorGrain>("Desk::other").MigrateStateAsync(Unsigned("2.0.0", 2).ToManifestJson()));

            await server.App.Services.GetRequiredKeyedService<IGrainStorage>("AutoOrgStore").WriteStateAsync("orgActor", grain.GetGrainId(),
                new GrainState<OrleansActorRecord>(new OrleansActorRecord { ActiveBundleJson = Unsigned("2.0.0", 2).ToManifestJson() }));
            await grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey("PolicyDesk", "t1")).UpsertAsync(new PendingRoleTaskDto
            {
                TaskId = "t1", CorrelationId = "K", ActorName = "Desk", ActorKey = "K", KeyField = "id", RoleName = "Owner", TaskName = "Approve", RequestedAt = DateTimeOffset.UtcNow
            });

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            async Task<(HttpStatusCode Status, string? Code)> PostAsync(string path, object body)
            {
                var response = await http.PostAsync(path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
                return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            }
            Assert.Equal((HttpStatusCode.Conflict, "bundle_rejected"), await PostAsync("/v1/ingress/Desk/Charge", new { sender = "Client", payload = new { id = "K" } }));
            Assert.Equal((HttpStatusCode.Conflict, "bundle_rejected"), await PostAsync("/v1/role-tasks/t1/respond", new { response = new { approved = true } }));

            // The person's decision outlives the refusal, even if the deadline passed meanwhile and its reminder comes first.
            Assert.True(await grain.MigrateStateAsync(Signed("2.0.0", 2).ToManifestJson()));
            await grain.TriggerReminderForTestAsync("sla:Owner:Approve:K:");
            await grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey("PolicyDesk", "t1")).AsReference<IRemindable>().ReceiveReminder(OrgRoleTaskGrain.DeliverReminder, default);
            Assert.Equal("3", (await grain.InspectStateAsync()).FieldsJson["count"]);
            await server.App.StopAsync();
        }
        finally { Directory.Delete(dir, true); }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class RecordingEffectHost(ConcurrentQueue<string> delivered, Func<Exception?> lookupError) : IOrleansEffectHost
    {
        public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey, PreCommitEffect effect, CancellationToken ct = default)
            => lookupError() is { } error ? Task.FromException<object?>(error) : Task.FromResult<object?>("ok");

        public Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default)
        {
            delivered.Enqueue($"{item.Kind} {entityKey}");
            return Task.CompletedTask;
        }

        public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Errors.Enqueue(formatter(state, exception));
        }
        public void Dispose() { }
    }
}
