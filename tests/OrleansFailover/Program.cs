using System.Net;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using StackExchange.Redis;

const string source = """
    org Recovery version "1.0"
      msg Start(id: Id)
      msg Tick(id: Id)
      irreversible tool Bank { pay(id: Id) -> Str notify(id: Id) -> Str }
      actor Desk[id: Id] {
        state { count: Int = 0 }
        on s: Start from Client {
          count = count + 1
          call Bank.pay(s.id)
          call Bank.notify(s.id)
        }
      }
      actor Alarm[id: Id] {
        state { hits: Int = 0 }
        on s: Start from Client { reminder wake after 1m }
        on reminder wake { hits = hits + 1 emit Tick(id) -> External }
      }
    """;
var owner = args[0] == "owner";
var scope = args[1];
var connection = Environment.GetEnvironmentVariable("AUTOORG_ORLEANS_REDIS")!;
var config = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(),
    DeliveryBinding: new DeliveryBindingEntry(FailureBackoffMinSeconds: 30, FailureBackoffMaxSeconds: 30));
var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
var recorder = new Recorder(args[0]);
using var host = Host.CreateDefaultBuilder()
    .UseOrleans(silo =>
    {
        silo.Configure<ClusterOptions>(o => o.ClusterId = o.ServiceId = scope);
        silo.ConfigureEndpoints(IPAddress.Loopback, int.Parse(args[2]), int.Parse(args[3]));
        silo.Configure<ClusterMembershipOptions>(o =>
        {
            o.NumVotesForDeathDeclaration = 1;
            o.ProbeTimeout = TimeSpan.FromSeconds(2);
            o.NumMissedProbesLimit = 2;
            o.TableRefreshTimeout = TimeSpan.FromSeconds(3);
        });
        silo.UseRedisClustering(o => o.ConfigurationOptions = ConfigurationOptions.Parse(connection));
        silo.AddRedisGrainStorage("AutoOrgStore", o => o.ConfigurationOptions = ConfigurationOptions.Parse(connection));
        silo.UseRedisReminderService(o => o.ConfigurationOptions = ConfigurationOptions.Parse(connection));
    })
    .ConfigureServices(services =>
    {
        services.AddOrgActorGrains(new OrleansActorSettings(bundle, config, ProofPolicy.UnsafeUnverified, ProofTrustOptions.None));
        services.AddSingleton<IOrleansEffectHost>(recorder);
        services.AddSingleton<IOrleansRoleTaskDeliverer>(recorder);
    }).Build();
await host.StartAsync();
var grains = host.Services.GetRequiredService<IGrainFactory>();
var desk = grains.GetGrain<IOrgActorGrain>("Desk::one");
var alarm = grains.GetGrain<IOrgActorGrain>("Alarm::one");
var gate = grains.GetGrain<IOrgRoleTaskGrain>(OrgRoleTaskShards.TaskKey(scope, "gate"));
var shard = grains.GetGrain<IOrgRoleTaskShardGrain>(OrgRoleTaskShards.ShardKeyFor(scope, "gate"));
var management = grains.GetGrain<IManagementGrain>(0);
async Task<int> Silos() => (await management.GetDetailedHosts(onlyActive: true)).Count(h => h.Status == SiloStatus.Active);
static OrleansEnvelopeDto Start(string actor) => new()
{
    Sender = "Client", Target = actor, CorrelationId = "one", EnvelopeId = actor + "-start", MsgType = "Start",
    PayloadJson = new() { ["id"] = "\"one\"" }
};
if (owner)
{
    // Seed on the sole silo, before a second placement is possible.
    if (await Silos() != 1) throw new Exception("Expected a fresh one-silo cluster.");
    await alarm.CommitEnvelopeAsync(Start("Alarm"));
    await alarm.FlushPendingOutboxAsync();
    await gate.UpsertAsync(new() { TaskId = "gate", RoleName = "Owner", TaskName = "Approve",
        CorrelationId = "one", RequestedAt = DateTimeOffset.UtcNow });
    if (await gate.TryClaimAsync("approved", "reviewer") is null) throw new Exception("Decision was not persisted.");
    await desk.ReceiveEnvelopeAsync(Start("Desk"));
    OrleansActorRecord snapshot;
    do
    {
        await Task.Delay(100);
        snapshot = await desk.InspectStateAsync();
    } while (snapshot.PendingOutbox.FirstOrDefault()?.NextAttemptAtUtc is null);
    File.WriteAllText("pending.tmp", JsonSerializer.Serialize(snapshot));
    File.Move("pending.tmp", "pending.json");
    await Task.Delay(Timeout.Infinite);
}
else
{
    while (await Silos() != 2) await Task.Delay(200);
    File.WriteAllText("joined", Environment.ProcessId.ToString());
    // The supervisor waits for the three real reminder callbacks before allowing
    // any inspection call, since inspection itself could reactivate a grain.
    await Console.In.ReadLineAsync();
    while (await Silos() != 1) await Task.Delay(200);
    var after = await desk.InspectStateAsync();
    var fired = await alarm.InspectStateAsync();
    File.WriteAllText("recovered.json", JsonSerializer.Serialize(new { after, fired }));
    if (after.FieldsJson["count"] != "1" || after.PendingOutbox.Count + after.DeadOutbox.Count != 0 ||
        !after.ProcessedEnvelopeIds.Contains("Desk-start")) throw new Exception("Tool turn did not drain exactly once.");
    if (fired.FieldsJson["hits"] != "1" || fired.ProcessedEnvelopeIds.Count(x => x.StartsWith("rem_wake_")) != 1)
        throw new Exception("Reminder transition count changed.");
    if (await gate.FindAsync() is not null || await gate.GetPendingAsync() is not null ||
        (await shard.ListIdsAsync()).Contains("gate") || await gate.TryClaimAsync("rejected", "other") is not null)
        throw new Exception("Decision remained visible or was claimed twice.");
    await host.StopAsync();
}

sealed class Recorder(string silo) : IOrleansEffectHost, IOrleansRoleTaskDeliverer
{
    private readonly object _sync = new();
    private void Observe(string kind, string key)
    {
        lock (_sync)
        {
            // Both processes share this disposable receiver. A timed-out payment
            // can be attempted twice, but its execution key applies only once.
            var file = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(key))) + ".applied";
            bool applied;
            try
            {
                using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                stream.Write(System.Text.Encoding.UTF8.GetBytes(kind));
                applied = true;
            }
            catch (IOException) when (File.Exists(file) && File.ReadAllText(file) == kind)
            {
                applied = false;
            }
            var line = new { silo, pid = Environment.ProcessId, kind, key, applied, at = DateTimeOffset.UtcNow };
            File.AppendAllText(silo + ".jsonl", JsonSerializer.Serialize(line) + "\n");
        }
    }

    public Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey,
        PendingOutboxItemDto item, CancellationToken ct)
    {
        Observe(item.OpOrMsgType, item.IdempotencyKey);
        if (silo == "owner" && item.OpOrMsgType == "pay") throw new TimeoutException("Lost tool response");
        return Task.CompletedTask;
    }

    public Task DeliverResponseAsync(PendingRoleTaskDto task, CancellationToken ct)
    {
        if (task.ClaimedResponseJson != "approved" || task.ClaimedPrincipalId != "reviewer")
            throw new Exception("Wrong decision");
        Observe("approval", task.TaskId);
        return Task.CompletedTask;
    }

    public Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, string entityKey,
        PreCommitEffect effect, CancellationToken ct) => throw new NotSupportedException();
    public Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey,
        string roleName, string outcome, CancellationToken ct) => throw new NotSupportedException();
}
