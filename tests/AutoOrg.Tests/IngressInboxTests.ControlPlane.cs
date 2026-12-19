using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Durable ingress inbox in `--mode api`: per-org inboxes, receipts, pause buffering, upgrades, and deletion.</summary>
public sealed partial class IngressInboxTests
{
    private const string CpSource = """
        org CpInboxOrg version "1.0.0" {
          msg Kick(id: Id, n: Int)
          msg Work(id: Id, n: Int)
          msg Done(id: Id, n: Int)
          tool SlowApi {
            effect: read_only
            op wait(id: Id) -> Str
          }
          actor Front keyed_by(id: Id) {
            state {
              last: Int = 0
              ordered: Int = 0
            }
            on k: Kick from Client {
              if k.n == last + 1 {
                ordered = ordered + 1
              }
              last = k.n
              emit Done(k.id, k.n) -> External
            }
          }
          stateless actor Relay {
            on k: Kick from Client {
              emit Work(k.id, k.n) -> Slow
            }
          }
          actor Slow keyed_by(id: Id) {
            state { done: Int = 0 }
            on w: Work from Relay | Client {
              let ok = call SlowApi.wait(w.id)
              done = done + 1
              emit Done(w.id, w.n) -> External
            }
          }
        }
        """;

    /// <summary>A law-only (hot-swappable) upgrade that removes the `Relay` target.</summary>
    private static readonly string CpSourceWithoutRelay = CpSource
        .Remove(CpSource.IndexOf("  stateless actor Relay", StringComparison.Ordinal),
            CpSource.IndexOf("  actor Slow", StringComparison.Ordinal) - CpSource.IndexOf("  stateless actor Relay", StringComparison.Ordinal))
        .Replace("version \"1.0.0\"", "version \"1.1.0\"")
        .Replace("on w: Work from Relay | Client", "on w: Work from Client");

    /// <summary>Delivers registry writes but never notifies (every NOTIFY dropped), so only fencing and polling see them.</summary>
    private sealed class SilentRegistry(InMemoryOrgRegistryStore inner) : IOrgRegistryStore
    {
        public string BackendDescription => inner.BackendDescription;
        public Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default) => inner.GetAsync(orgId, ct);
        public Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default) => inner.GetHistoryAsync(orgId, ct);
        public Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default) => inner.SaveAsync(record, action, ct);
        public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => inner.DeleteAsync(orgId, ct);
        public void Dispose() { }
    }

    /// <summary>Never notifies; while <see cref="Frozen"/> is set, <c>ListAsync</c> answers that stale snapshot.</summary>
    private sealed class StaleListRegistry(InMemoryOrgRegistryStore inner) : IOrgRegistryStore
    {
        private int _lists;
        public bool SupportsConditionalDelete => true;
        public bool SupportsAtomicConservationSave { get; init; }
        public Func<OrgDeploymentRecord, Task>? BeforeDelete { get; set; }
        public async Task<bool> DeleteIfCurrentAsync(OrgDeploymentRecord expected, CancellationToken ct = default)
        {
            if (BeforeDelete is not null) await BeforeDelete(expected);
            return await inner.DeleteIfCurrentAsync(expected, ct);
        }
        public IReadOnlyList<OrgDeploymentRecord>? Frozen { get; set; }
        public int Lists => Volatile.Read(ref _lists);
        public string BackendDescription => inner.BackendDescription;
        public Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _lists);
            return Frozen is { } frozen ? Task.FromResult(frozen) : inner.ListAsync(ct);
        }
        public Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default) => inner.GetAsync(orgId, ct);
        public Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default) => inner.GetHistoryAsync(orgId, ct);
        public Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default) => inner.SaveAsync(record, action, ct);
        public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => inner.DeleteAsync(orgId, ct);
        public void Dispose() { }
    }

    [Fact]
    public async Task ApiMode_BindingChangeAppliesNewSlaToRetainedTasks()
    {
        await using var cp = await StartControlPlane("");
        const string source = """
            org DeskOrg version "1.0.0" {
              role Desk { }
              msg Ping(id: Id)
              actor Probe keyed_by(id: Id) {
                state { seen: Bool = false }
                on p: Ping from Client { seen = true }
              }
            }
            """;
        const string bindings = "[actors]\nbackend = \"json_dir\"\npath = \"tasks\"\n";
        using var first = await cp.Admin.PostAsync("/v1/orgs/desk/deploy", Json(new { aorgSource = source, bindingsToml = bindings }));
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var store = new JsonFileDeferredRoleTaskStore(Path.Combine(cp.Dir, "tasks"));
        var requested = DateTimeOffset.UtcNow;
        await store.UpsertAsync(new DeferredRoleTaskRecord("task", "desk", "c", "Probe", "k", "id", "Desk",
            "Review", "hash", new Dictionary<string, object?>(), null, new Dictionary<string, object?>(), requested), default);
        using var second = await cp.Admin.PostAsync("/v1/orgs/desk/deploy", Json(new
        {
            aorgSource = source.Replace("role Desk { }", "role Desk { sla: 10m on_timeout -> expire }"),
            bindingsToml = bindings + "\n[server]\nrole_task_mode = \"deferred\"\n"
        }));
        Assert.True(second.IsSuccessStatusCode, await second.Content.ReadAsStringAsync());
        Assert.Equal(requested.AddMinutes(10), Assert.Single(await store.ListAsync("desk", default)).ExpiresAt);
    }

    private sealed class ControlPlane : IAsyncDisposable
    {
        public required BuiltApplianceServer Server { get; init; }
        public required HttpClient Http { get; init; }
        public required HttpClient Admin { get; init; }
        public required string Dir { get; init; }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            Admin.Dispose();
            try { await Server.App.StopAsync(); } catch { }
            await Server.DisposeAsync();
            try { Directory.Delete(Dir, true); } catch { }
        }

        public async Task DeployAsync(string orgId, string source)
            => (await Admin.PostAsync($"/v1/orgs/{orgId}/deploy", Json(new { aorgSource = source }))).EnsureSuccessStatusCode();

        public Task<HttpResponseMessage> KickAsync(string orgId, string target, string envelopeId, string key, int n, string? prefer = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/v1/orgs/{orgId}/ingress/{target}/Kick")
            {
                Content = Json(new { sender = "Client", correlationId = $"c-{envelopeId}", envelopeId, payload = new { id = key, n } })
            };
            if (prefer is not null) req.Headers.Add("Prefer", prefer);
            return Http.SendAsync(req);
        }

        public async Task<JsonElement> ReceiptAsync(string orgId, string receiptId, double wait = 10)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"/v1/orgs/{orgId}/inbox/{receiptId}");
            req.Headers.Add("Prefer", $"wait={wait}");
            var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            return await Body(resp);
        }

        public async Task<JsonElement> FieldsAsync(string orgId, string actor, string key)
            => (await Body(await Admin.GetAsync($"/v1/orgs/{orgId}/state/{actor}/{key}"))).GetProperty("fields");
    }

    private static async Task<ControlPlane> StartControlPlane(string toml, bool mockTools = true, IOrgRegistryStore? registry = null,
        IInboxStore? inboxStore = null)
    {
        const string adminKey = "cp-inbox-admin";
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var tomlPath = Path.Combine(dir, "server.toml");
        await File.WriteAllTextAsync(tomlPath, $"[server]\nadmin_api_key = \"{adminKey}\"\n\n" + toml);
        var port = GetFreePort();
        var admin = GetFreePort();
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", BindingsPath = tomlPath, MockTools = mockTools, BindHost = "127.0.0.1", Port = port, AdminPort = admin,
            RegistryStoreOverride = registry, InboxStoreOverride = inboxStore
        });
        await server.App.StartAsync();
        var adminHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{admin}"), Timeout = TimeSpan.FromSeconds(30) };
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
        return new ControlPlane
        {
            Server = server,
            Dir = dir,
            Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) },
            Admin = adminHttp
        };
    }

    /// <summary>
    /// Registry incarnations survive compatible saves. Incompatible conservation deployments require a new org ID.
    /// </summary>
    internal static async Task AssertIncarnations(IOrgRegistryStore registry, string orgId)
    {
        var record = new OrgDeploymentRecord(orgId, 0, "active", "N", "1.0.0", "c", "l", "{}", "", null, DateTimeOffset.UtcNow);
        var first = await registry.SaveAsync(record, "deploy");
        Assert.StartsWith(orgId + "#", first.InboxScope);
        Assert.Equal(first.Incarnation, (await registry.GetAsync(orgId))!.Incarnation);
        var paused = await registry.SaveAsync(first with { Status = "paused", Incarnation = "forged" }, "pause");
        Assert.Equal((2L, first.Incarnation), (paused.Generation, paused.Incarnation));
        Assert.Equal(first.Incarnation, (await registry.ListAsync()).Single(r => r.OrgId == orgId).Incarnation);
        Assert.True(await registry.DeleteAsync(orgId));
        var redeployed = await registry.SaveAsync(record, "deploy");
        Assert.NotEqual(first.Incarnation, redeployed.Incarnation);
        Assert.Equal(redeployed.Incarnation, (await registry.GetAsync(orgId))!.Incarnation);
        var conservation = record with { ConservationStoreId = "store", ConservationInboxLocator = "actors:postgres", ContractSha256 = "other" };
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(conservation, "deploy"));
        Assert.Equal(redeployed.InboxScope, (await registry.GetAsync(orgId))!.InboxScope);
        Assert.Equal(redeployed.Generation, (await registry.GetAsync(orgId))!.Generation);
        Assert.True(await registry.DeleteAsync(orgId));
        var isolated = await registry.SaveAsync(conservation, "deploy");
        Assert.NotEqual(redeployed.Incarnation, isolated.Incarnation);
        var restored = (await registry.GetAsync(orgId))!;
        Assert.True(restored.RequiresFreshState);
        Assert.Equal(conservation.ConservationInboxLocator, restored.ConservationInboxLocator);
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(restored with { ConservationInboxLocator = "none" }, "deploy"));
        var held = await registry.SaveAsync(restored with { Status = "paused" }, "pause");
        Assert.Equal(isolated.Incarnation, held.Incarnation);
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.DeleteIfCurrentAsync(restored));
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(record, "deploy"));
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(conservation with { ContractSha256 = "different" }, "deploy"));
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(held with { ConservationStoreId = "moved" }, "upgrade:MigrateInPlace"));
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(restored, "resume"));
        Assert.Equal(held.Generation, (await registry.GetAsync(orgId))!.Generation);
        Assert.True(await registry.DeleteAsync(orgId));
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(held, "resume"));
        var replacement = await registry.SaveAsync(conservation, "deploy");
        Assert.Equal(restored.Generation, replacement.Generation);
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.DeleteIfCurrentAsync(restored));
        await Assert.ThrowsAsync<DeploymentConflictException>(() => registry.SaveAsync(restored with { Status = "paused" }, "pause"));
        Assert.Equal(replacement.Incarnation, (await registry.GetAsync(orgId))!.Incarnation);
        Assert.True(await registry.DeleteIfCurrentAsync(replacement));
        var back = await registry.SaveAsync(record, "deploy");
        Assert.NotEqual(isolated.Incarnation, back.Incarnation);
        Assert.NotEqual(redeployed.Incarnation, back.Incarnation);
    }

    [Fact]
    public async Task ApiMode_OrdinaryDeleteCannotRemoveANewConservationIncarnation()
    {
        using var inner = new InMemoryOrgRegistryStore();
        var registry = new StaleListRegistry(inner);
        await using var cp = await StartControlPlane("", registry: registry);
        await cp.DeployAsync("replace", CpSource);
        var original = (await inner.GetAsync("replace"))!;
        registry.BeforeDelete = async expected =>
        {
            Assert.Equal(original.Incarnation, expected.Incarnation);
            Assert.True(await inner.DeleteAsync("replace"));
            await inner.SaveAsync(original with { ConservationStoreId = "new-store" }, "deploy");
        };
        using var response = await cp.Admin.DeleteAsync("/v1/orgs/replace");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var replacement = (await inner.GetAsync("replace"))!;
        Assert.Equal(original.Generation, replacement.Generation);
        Assert.NotEqual(original.Incarnation, replacement.Incarnation);
        Assert.True(replacement.RequiresFreshState);
    }

    [SmtSolverFact]
    public async Task ApiMode_LegacyRegistryCanServeOrdinaryButNotConservationDeployments()
    {
        using var inner = new InMemoryOrgRegistryStore();
        await using var cp = await StartControlPlane("", registry: new SilentRegistry(inner));
        const string source = """
            org Ledger {
              msg Add(n: Int)
              actor A { state { x: Int = 0 } on m: Add from W { require m.n > 0 x = x + m.n } }
              verify V { conservation Balanced: sum(A.x) == sum(A.x) }
            }
            """;
        var spec = AorgParser.Parse(source);
        var bundleJson = AutoOrg.Verify.ProofCertifier.Seal(spec, source,
            AutoOrg.Verify.ProofCertifier.Certify(spec, "induction").Certificate!).ToManifestJson();
        using var rejected = await cp.Admin.PostAsync("/v1/orgs/legacy/deploy", Json(new { bundleJson }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Contains("conditional deletion", await rejected.Content.ReadAsStringAsync());
        Assert.Null(await inner.GetAsync("legacy"));
        await cp.DeployAsync("legacy", CpSource);
        (await cp.Admin.DeleteAsync("/v1/orgs/legacy")).EnsureSuccessStatusCode();
        Assert.Null(await inner.GetAsync("legacy"));

        foreach (var atomic in new[] { false, true })
        {
            var adapter = new StaleListRegistry(inner) { SupportsAtomicConservationSave = atomic };
            await using var custom = await StartControlPlane("", registry: adapter);
            using var response = await custom.Admin.PostAsync("/v1/orgs/custom/deploy", Json(new { bundleJson }));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Contains(atomic ? "distributed turn locking" : "atomic save compatibility", await response.Content.ReadAsStringAsync());
            Assert.Null(await inner.GetAsync("custom"));
        }
    }

    [Fact]
    public async Task ApiMode_JsonRegistryInstancesSerializeConservationChanges()
    {
        var dir = Directory.CreateTempSubdirectory("registry-writers-");
        try
        {
            using var first = new JsonDirOrgRegistryStore(dir.FullName);
            using var second = new JsonDirOrgRegistryStore(dir.FullName);
            var record = new OrgDeploymentRecord("org", 0, "active", "N", "1", "contract", "law", "{}", "", null,
                DateTimeOffset.UtcNow) { ConservationStoreId = "one" };
            async Task<bool> Attempt(Func<Task> change)
            {
                try { await change(); return true; }
                catch (DeploymentConflictException) { return false; }
            }
            var competing = await Task.WhenAll(
                Attempt(() => first.SaveAsync(record, "deploy")),
                Attempt(() => second.SaveAsync(record with { ConservationStoreId = "two" }, "deploy")));
            Assert.Single(competing, succeeded => succeeded);
            var saved = (await first.GetAsync("org"))!;
            var paused = saved with { Status = "paused" };
            var updates = await Task.WhenAll(
                Attempt(() => first.SaveAsync(paused, "pause")),
                Attempt(() => second.DeleteIfCurrentAsync(saved)));
            Assert.Single(updates, succeeded => succeeded);
            Assert.Equal(updates[0] ? "paused" : null, (await first.GetAsync("org"))?.Status);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RegistryStores_AssignAnIncarnationAtFirstDeploy_AndANewOneAfterDelete()
    {
        await AssertIncarnations(new InMemoryOrgRegistryStore(), "org-i");
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-registry-{Guid.NewGuid():N}");
        try
        {
            using var jsonDir = new JsonDirOrgRegistryStore(dir);
            await AssertIncarnations(jsonDir, "org-i");

            // A record written before incarnations existed keeps the bare org id as its scope, across later saves.
            await File.WriteAllTextAsync(Path.Combine(dir, "org-legacy.org.json"), """
                {"Current":{"OrgId":"org-legacy","Generation":3,"Status":"active","OrgName":"N","OrgVersion":"1.0.0","ContractSha256":"c","LawSha256":"l","BundleJson":"{}","RawAorgSource":"","BindingsToml":null,"UpdatedAt":"2026-01-01T00:00:00+00:00","UpgradePolicyName":"MigrateInPlace"},"History":[]}
                """);
            var legacy = (await jsonDir.GetAsync("org-legacy"))!;
            Assert.Equal(("org-legacy", (string?)null), (legacy.InboxScope, legacy.Incarnation));
            Assert.Equal("org-legacy", (await jsonDir.SaveAsync(legacy with { Status = "paused" }, "pause")).InboxScope);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task NamespacedInboxStore_PinsEveryOperationToItsOrg()
    {
        var shared = new InMemoryInboxStore();
        var a = new NamespacedInboxStore("org-a", shared);
        var b = new NamespacedInboxStore("org-b", shared);
        var wakeups = new List<string>();
        await b.StartWakeupListenerAsync(wakeups.Add);

        var admitted = await a.TryAdmitAsync(InboxStoreContract.Entry("org-b", "e1", "L"), new InboxLimits(10, 10));
        Assert.Equal("org-a", admitted.Entry!.Scope);
        Assert.Equal("e1", (await a.GetAsync("org-b", "e1"))!.EnvelopeId);
        Assert.Null(await b.GetAsync("org-a", "e1"));
        Assert.Null(await b.FindByReceiptAsync("org-a", IngressInbox.HashReceipt("rcpt_e1")));
        Assert.Empty(await b.ClaimLaneHeadsAsync("org-a", "o", 10, TimeSpan.FromSeconds(30)));
        Assert.Empty(wakeups);
        Assert.Equal(InboxAdmitDecision.Admitted, (await b.TryAdmitAsync(InboxStoreContract.Entry("org-b", "e1", "L", body: "other"), new InboxLimits(10, 10))).Decision);
        Assert.Equal(["org-b"], wakeups);

        var claim = Assert.Single(await a.ClaimLaneHeadsAsync("org-b", "o", 10, TimeSpan.FromSeconds(30)));
        Assert.Equal("org-a", claim.Scope);
        Assert.True(await a.TransitionAsync(claim with { Scope = "org-b" }, new InboxTransition.Complete(InboxOutcome.Committed, "pod", TimeSpan.FromHours(1))));
        Assert.Equal(InboxStatus.Queued, (await b.GetAsync("org-b", "e1"))!.Status);

        Assert.Equal(1, await b.DeleteScopeAsync("org-a"));
        Assert.Null(await shared.GetAsync("org-b", "e1"));
        Assert.Equal(InboxStatus.Completed, (await shared.GetAsync("org-a", "e1"))!.Status);
    }

    [Fact]
    public async Task ApiMode_SyncAndAsyncReceipts_AreScopedToTheirOrg()
    {
        await using var cp = await StartControlPlane("[ingress]\ninbox = \"on\"\n");
        await cp.DeployAsync("org-a", CpSource);
        await cp.DeployAsync("org-b", CpSource);

        var sync = await cp.KickAsync("org-a", "Front", "env-1", "K", 1);
        Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        var syncBody = await Body(sync);
        Assert.Equal(("completed", "committed"), (syncBody.GetProperty("status").GetString(), syncBody.GetProperty("outcome").GetString()));
        Assert.Equal(("org-a", 1), (syncBody.GetProperty("orgId").GetString(), syncBody.GetProperty("generation").GetInt32()));
        Assert.Equal("Done", syncBody.GetProperty("externalOutputs")[0].GetProperty("msgType").GetString());
        var syncReceipt = syncBody.GetProperty("receiptId").GetString()!;

        var accepted = await cp.KickAsync("org-a", "Front", "env-2", "K", 2, prefer: "respond-async");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var receiptId = (await Body(accepted)).GetProperty("receiptId").GetString()!;
        Assert.Equal($"/v1/orgs/org-a/inbox/{receiptId}", accepted.Headers.Location!.OriginalString);
        var receipt = await cp.ReceiptAsync("org-a", receiptId);
        Assert.Equal(("completed", "committed"), (receipt.GetProperty("status").GetString(), receipt.GetProperty("outcome").GetString()));
        Assert.Equal(2, receipt.GetProperty("externalOutputs")[0].GetProperty("payload").GetProperty("n").GetInt32());

        // Another org's route never finds the receipt, and the same envelope id there is a separate admission.
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Http.GetAsync($"/v1/orgs/org-b/inbox/{receiptId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Http.GetAsync($"/v1/orgs/org-b/inbox/{syncReceipt}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Http.GetAsync($"/v1/orgs/org-missing/inbox/{receiptId}")).StatusCode);
        var other = await cp.KickAsync("org-b", "Front", "env-1", "K", 7);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.False(other.Headers.Contains("X-AutoOrg-Idempotent-Replay"));
        Assert.NotEqual(syncReceipt, (await Body(other)).GetProperty("receiptId").GetString());
        Assert.Equal(7, (await cp.FieldsAsync("org-b", "Front", "K")).GetProperty("last").GetInt32());
        Assert.Equal(2, (await cp.FieldsAsync("org-a", "Front", "K")).GetProperty("last").GetInt32());

        var replay = await cp.KickAsync("org-a", "Front", "env-1", "K", 1);
        Assert.Equal("true", replay.Headers.GetValues("X-AutoOrg-Idempotent-Replay").Single());
        var conflict = await cp.KickAsync("org-a", "Front", "env-1", "K", 9);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("idempotency_conflict", (await Body(conflict)).GetProperty("code").GetString());

        // Admin endpoints exist per org on the admin port only.
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Http.GetAsync("/v1/orgs/org-a/inbox/stats")).StatusCode);
        var stats = await Body(await cp.Admin.GetAsync("/v1/orgs/org-a/inbox/stats"));
        Assert.Equal("org-a", stats.GetProperty("scope").GetString());
        Assert.True(stats.GetProperty("dispatcherRunning").GetBoolean());
        var listed = await Body(await cp.Admin.GetAsync("/v1/orgs/org-b/inbox?status=completed"));
        Assert.Equal(["env-1"], listed.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("envelopeId").GetString()));
        var health = (await Body(await cp.Http.GetAsync("/healthz"))).GetProperty("ingress").GetProperty("inbox");
        Assert.True(health.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, health.GetProperty("dispatchersRunning").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApiMode_PausedOrg_BuffersOrRejects_ResumeDrainsInLaneOrder(bool acceptWhilePaused)
    {
        await using var cp = await StartControlPlane($"[ingress]\ninbox = \"on\"\naccept_while_paused = {(acceptWhilePaused ? "true" : "false")}\n");
        await cp.DeployAsync("org-p", CpSource);
        (await cp.Admin.PostAsync("/v1/orgs/org-p/pause", null)).EnsureSuccessStatusCode();

        if (!acceptWhilePaused)
        {
            var rejected = await cp.KickAsync("org-p", "Front", "env-p1", "K", 1);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
            Assert.Contains("paused", await rejected.Content.ReadAsStringAsync());
            return;
        }

        // A paused org admits and answers at once (sync callers too): nothing drains until it resumes.
        var receipts = new List<string>();
        for (var n = 1; n <= 3; n++)
        {
            var resp = await cp.KickAsync("org-p", "Front", $"env-p{n}", "K", n);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            var body = await Body(resp);
            Assert.Equal(n - 1, body.GetProperty("lanePosition").GetInt64());
            receipts.Add(body.GetProperty("receiptId").GetString()!);
        }
        await Task.Delay(600);
        Assert.Equal("queued", (await cp.ReceiptAsync("org-p", receipts[0], wait: 0)).GetProperty("status").GetString());
        var paused = await Body(await cp.Admin.GetAsync("/v1/orgs/org-p/inbox/stats"));
        Assert.Equal(3, paused.GetProperty("depth").GetInt64());
        Assert.True(paused.GetProperty("dispatcherPaused").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Admin.GetAsync("/v1/orgs/org-p/state/Front/K")).StatusCode);

        (await cp.Admin.PostAsync("/v1/orgs/org-p/resume", null)).EnsureSuccessStatusCode();
        foreach (var r in receipts)
            Assert.Equal("completed", (await cp.ReceiptAsync("org-p", r)).GetProperty("status").GetString());
        var fields = await cp.FieldsAsync("org-p", "Front", "K");
        Assert.Equal((3, 3), (fields.GetProperty("last").GetInt32(), fields.GetProperty("ordered").GetInt32()));
    }

    [Fact]
    public async Task ApiMode_DeletePurgesTheScope_AndAnUpgradeThatRemovesTheTargetFailsQueuedEntries()
    {
        await using var cp = await StartControlPlane("[ingress]\ninbox = \"on\"\naccept_while_paused = true\n");
        await cp.DeployAsync("org-d", CpSource);
        (await cp.Admin.PostAsync("/v1/orgs/org-d/pause", null)).EnsureSuccessStatusCode();
        var queued = await Body(await cp.KickAsync("org-d", "Front", "env-d1", "K", 1));
        Assert.Equal("queued", queued.GetProperty("status").GetString());

        (await cp.Admin.DeleteAsync("/v1/orgs/org-d")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Http.GetAsync($"/v1/orgs/org-d/inbox/{queued.GetProperty("receiptId").GetString()}")).StatusCode);
        // A new org with the same id starts empty: the old envelope id is neither a duplicate nor a conflict.
        await cp.DeployAsync("org-d", CpSource);
        var fresh = await cp.KickAsync("org-d", "Front", "env-d1", "K", 5);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.False(fresh.Headers.Contains("X-AutoOrg-Idempotent-Replay"));
        Assert.Equal(5, (await cp.FieldsAsync("org-d", "Front", "K")).GetProperty("last").GetInt32());

        // Queued for Relay while paused; a hot-swap upgrade removes Relay; resuming fails the entry instead of running it.
        (await cp.Admin.PostAsync("/v1/orgs/org-d/pause", null)).EnsureSuccessStatusCode();
        var relay = await Body(await cp.KickAsync("org-d", "Relay", "env-r1", "K", 1));
        var upgrade = await cp.Admin.PostAsync("/v1/orgs/org-d/upgrade", Json(new { aorgSource = CpSourceWithoutRelay }));
        Assert.Equal(HttpStatusCode.OK, upgrade.StatusCode);
        (await cp.Admin.PostAsync("/v1/orgs/org-d/resume", null)).EnsureSuccessStatusCode();
        var failed = await cp.ReceiptAsync("org-d", relay.GetProperty("receiptId").GetString()!);
        Assert.Equal(("failed", "target_removed"), (failed.GetProperty("status").GetString(), failed.GetProperty("outcome").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Admin.GetAsync("/v1/orgs/org-d/state/Slow/K")).StatusCode);
    }

    /// <summary>
    /// `Relay` runs one entry at a time and its first entry is blocked on a tool, so the second waits unclaimed. The
    /// registry then moves to a generation without `Relay`, and no NOTIFY arrives. The claim fence must see the newer
    /// generation before claiming, re-mount, and fail the entry as `target_removed` instead of running it on the stale bundle.
    /// </summary>
    [Fact]
    public async Task ApiMode_ClaimFence_NeverClaimsAgainstAStaleGeneration()
    {
        await using var tool = new BlockingHttpTool();
        var registry = new InMemoryOrgRegistryStore();
        await using var cp = await StartControlPlane(
            "[ingress]\ninbox = \"on\"\n\n[ingress.targets.Relay]\nmax_concurrency = 1\n" + tool.Bindings,
            mockTools: false, registry: new SilentRegistry(registry));
        await cp.DeployAsync("org-f", CpSource);

        var first = await Body(await cp.KickAsync("org-f", "Relay", "env-f1", "K1", 1, prefer: "respond-async"));
        await Eventually(() => tool.Entered == 1, "the first Relay entry to block on the tool");
        var second = await Body(await cp.KickAsync("org-f", "Relay", "env-f2", "K2", 2, prefer: "respond-async"));
        Assert.Equal("queued", second.GetProperty("status").GetString());

        var current = (await registry.GetAsync("org-f"))!;
        var next = OrgBundle.Build(AorgParser.Parse(CpSourceWithoutRelay), CpSourceWithoutRelay, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        await registry.SaveAsync(current with
        {
            OrgVersion = next.Spec.Version, ContractSha256 = next.ContractSha256, LawSha256 = next.LawSha256, BundleJson = next.ToManifestJson()
        }, "upgrade:MigrateInPlace");
        tool.Release.TrySetResult();

        // No request may touch the org meanwhile: every org endpoint re-syncs it, which would hide a missing fence.
        // Running the queued entry on the stale bundle would call the tool a second time.
        await Task.Delay(1500);
        Assert.Equal(1, tool.Entered);
        Assert.Equal("completed", (await cp.ReceiptAsync("org-f", first.GetProperty("receiptId").GetString()!)).GetProperty("status").GetString());
        var fenced = await cp.ReceiptAsync("org-f", second.GetProperty("receiptId").GetString()!);
        Assert.Equal(("failed", "target_removed"), (fenced.GetProperty("status").GetString(), fenced.GetProperty("outcome").GetString()));
        Assert.Equal(1, (await cp.FieldsAsync("org-f", "Slow", "K1")).GetProperty("done").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Admin.GetAsync("/v1/orgs/org-f/state/Slow/K2")).StatusCode);
    }

    /// <summary>A document store whose whole-scope scans (a purge) fail while <see cref="FailPurges"/> is set.</summary>
    private sealed class FailingDeletesDocs(IInboxDocumentStore inner) : IInboxDocumentStore
    {
        public volatile bool FailPurges;
        public Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default) => inner.ReadAsync(pk, id, ct);
        public Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery query, CancellationToken ct = default)
            => FailPurges && query.PkPrefix is not null ? throw new IOException("store unavailable") : inner.QueryAsync(query, ct);
        public Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default) => inner.TryBatchAsync(pk, ops, ct);
    }

    [Fact]
    public async Task ApiMode_RedeployAfterDelete_NeverSeesOldEntries_EvenWhenThePurgeFailed_AndThePurgeIsRetried()
    {
        var docs = new FailingDeletesDocs(new InMemoryInboxDocumentStore());
        var shared = new DocumentInboxStore(docs);
        var registry = new InMemoryOrgRegistryStore();
        await using var cp = await StartControlPlane("[ingress]\ninbox = \"on\"\naccept_while_paused = true\n", registry: registry, inboxStore: shared);
        await cp.DeployAsync("org-r", CpSource);
        var old = (await registry.GetAsync("org-r"))!.InboxScope;
        (await cp.Admin.PostAsync("/v1/orgs/org-r/pause", null)).EnsureSuccessStatusCode();
        Assert.Equal("queued", (await Body(await cp.KickAsync("org-r", "Front", "env-r1", "OLD", 1))).GetProperty("status").GetString());

        docs.FailPurges = true;
        (await cp.Admin.DeleteAsync("/v1/orgs/org-r")).EnsureSuccessStatusCode();
        Assert.Equal(InboxStatus.Queued, (await shared.GetAsync(old, "env-r1"))!.Status);

        // The redeploy is a new incarnation: the old envelope id is a new admission, and the old entry never runs.
        await cp.DeployAsync("org-r", CpSource);
        Assert.NotEqual(old, (await registry.GetAsync("org-r"))!.InboxScope);
        var fresh = await cp.KickAsync("org-r", "Front", "env-r1", "NEW", 5);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.False(fresh.Headers.Contains("X-AutoOrg-Idempotent-Replay"));
        Assert.Equal(5, (await cp.FieldsAsync("org-r", "Front", "NEW")).GetProperty("last").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Admin.GetAsync("/v1/orgs/org-r/state/Front/OLD")).StatusCode);

        // The reconciliation loop retries the old incarnation's purge until the store accepts it; the new one is untouched.
        docs.FailPurges = false;
        await EventuallyAsync(async () => await shared.GetAsync(old, "env-r1") is null, "the failed purge to be retried", timeoutMs: 15_000);
        Assert.Equal(InboxStatus.Completed, (await shared.GetAsync((await registry.GetAsync("org-r"))!.InboxScope, "env-r1"))!.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await cp.Admin.GetAsync("/v1/orgs/org-r/state/Front/OLD")).StatusCode);
    }

    /// <summary>Never notifies; while <see cref="Hidden"/> is set, reads answer as if the org were deleted (a read that predates a redeploy).</summary>
    private sealed class LaggingRegistry(InMemoryOrgRegistryStore inner) : IOrgRegistryStore
    {
        public volatile bool Hidden;
        public string BackendDescription => inner.BackendDescription;
        public async Task<IReadOnlyList<OrgDeploymentRecord>> ListAsync(CancellationToken ct = default) => Hidden ? [] : await inner.ListAsync(ct);
        public async Task<OrgDeploymentRecord?> GetAsync(string orgId, CancellationToken ct = default) => Hidden ? null : await inner.GetAsync(orgId, ct);
        public Task<IReadOnlyList<OrgDeploymentHistoryEntry>> GetHistoryAsync(string orgId, CancellationToken ct = default) => inner.GetHistoryAsync(orgId, ct);
        public Task<OrgDeploymentRecord> SaveAsync(OrgDeploymentRecord record, string action, CancellationToken ct = default) => inner.SaveAsync(record, action, ct);
        public Task<bool> DeleteAsync(string orgId, CancellationToken ct = default) => inner.DeleteAsync(orgId, ct);
        public void Dispose() { }
    }

    /// <summary>
    /// Replica B never hears of the delete and redeploy that happen on A (NOTIFYs dropped), and its catch-up read of the
    /// registry still sees the org deleted (it predates the redeploy). B purges the incarnation it had mounted, which must
    /// leave the entries queued in the redeployed incarnation alone; then B mounts the new incarnation.
    /// </summary>
    [Fact]
    public async Task ApiMode_StaleReplicaPurge_AfterARedeployElsewhere_LeavesTheNewIncarnationIntact()
    {
        var registry = new InMemoryOrgRegistryStore();
        var shared = new DocumentInboxStore(new InMemoryInboxDocumentStore());
        const string toml = "[ingress]\ninbox = \"on\"\naccept_while_paused = true\n";
        var lagging = new LaggingRegistry(registry);
        await using var a = await StartControlPlane(toml, registry: new SilentRegistry(registry), inboxStore: shared);
        await using var b = await StartControlPlane(toml, registry: lagging, inboxStore: shared);
        await a.DeployAsync("org-x", CpSource);
        (await a.Admin.PostAsync("/v1/orgs/org-x/pause", null)).EnsureSuccessStatusCode();
        Assert.Equal("queued", (await Body(await b.KickAsync("org-x", "Front", "env-x1", "OLD", 1))).GetProperty("status").GetString());

        (await a.Admin.DeleteAsync("/v1/orgs/org-x")).EnsureSuccessStatusCode();
        await a.DeployAsync("org-x", CpSource);
        (await a.Admin.PostAsync("/v1/orgs/org-x/pause", null)).EnsureSuccessStatusCode();
        var kept = await Body(await a.KickAsync("org-x", "Front", "env-x2", "NEW", 1));
        Assert.Equal("queued", kept.GetProperty("status").GetString());

        // B syncs on this request against its stale read: the org looks deleted, so B purges the incarnation it mounted.
        lagging.Hidden = true;
        Assert.Equal(HttpStatusCode.NotFound, (await b.KickAsync("org-x", "Front", "env-x3", "NEW", 2)).StatusCode);
        lagging.Hidden = false;
        var receipt = kept.GetProperty("receiptId").GetString()!;
        Assert.Equal("queued", (await a.ReceiptAsync("org-x", receipt, wait: 0)).GetProperty("status").GetString());
        Assert.Equal("queued", (await Body(await b.KickAsync("org-x", "Front", "env-x3", "NEW", 2))).GetProperty("status").GetString());
        Assert.Equal("queued", (await a.ReceiptAsync("org-x", receipt, wait: 0)).GetProperty("status").GetString());

        (await a.Admin.PostAsync("/v1/orgs/org-x/resume", null)).EnsureSuccessStatusCode();
        Assert.Equal("completed", (await a.ReceiptAsync("org-x", receipt)).GetProperty("status").GetString());
        await EventuallyAsync(async () => (await a.Admin.GetAsync("/v1/orgs/org-x/state/Front/NEW")).IsSuccessStatusCode
            && (await a.FieldsAsync("org-x", "Front", "NEW")).GetProperty("last").GetInt32() == 2, "both new entries to run", timeoutMs: 15_000);
        Assert.Equal(2, (await a.FieldsAsync("org-x", "Front", "NEW")).GetProperty("ordered").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await a.Admin.GetAsync("/v1/orgs/org-x/state/Front/OLD")).StatusCode);
    }

    /// <summary>
    /// The 5 s reconciliation pass lists the registry, then sweeps mounts missing from that list. An org deployed after
    /// the list was read (here: a list frozen before the deploy) is live, so its queued entries must survive the sweep;
    /// an org really gone from the registry is still unmounted and its scope purged.
    /// </summary>
    [Fact]
    public async Task ApiMode_ReconcileSweep_PurgesOnlyOrgsTheRegistryConfirmsDeleted()
    {
        var inner = new InMemoryOrgRegistryStore();
        var registry = new StaleListRegistry(inner) { Frozen = [] };
        await using var cp = await StartControlPlane("[ingress]\ninbox = \"on\"\naccept_while_paused = true\n", registry: registry);
        await cp.DeployAsync("org-n", CpSource);
        (await cp.Admin.PostAsync("/v1/orgs/org-n/pause", null)).EnsureSuccessStatusCode();
        var queued = await Body(await cp.KickAsync("org-n", "Front", "env-n1", "K", 1));
        Assert.Equal("queued", queued.GetProperty("status").GetString());

        // Two list calls after the admission: the pass that read the stale list has finished its sweep.
        var lists = registry.Lists;
        await Eventually(() => registry.Lists >= lists + 2, "two reconciliation passes", timeoutMs: 15_000);
        var receiptId = queued.GetProperty("receiptId").GetString()!;
        Assert.Equal("queued", (await cp.ReceiptAsync("org-n", receiptId, wait: 0)).GetProperty("status").GetString());
        (await cp.Admin.PostAsync("/v1/orgs/org-n/resume", null)).EnsureSuccessStatusCode();
        Assert.Equal("completed", (await cp.ReceiptAsync("org-n", receiptId)).GetProperty("status").GetString());

        // Deleted behind the pod's back (no NOTIFY, no DELETE on this pod): the sweep unmounts and purges it.
        (await cp.Admin.PostAsync("/v1/orgs/org-n/pause", null)).EnsureSuccessStatusCode();
        var stale = await Body(await cp.KickAsync("org-n", "Front", "env-n2", "K", 2));
        Assert.Equal("queued", stale.GetProperty("status").GetString());
        registry.Frozen = null;
        Assert.True(await inner.DeleteAsync("org-n"));
        await EventuallyAsync(async () => (await Body(await cp.Http.GetAsync("/healthz"))).GetProperty("mountedOrgs").GetInt32() == 0,
            "the sweep to unmount the deleted org", timeoutMs: 15_000);
        await cp.DeployAsync("org-n", CpSource);
        var fresh = await cp.KickAsync("org-n", "Front", "env-n2", "K", 2);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.False(fresh.Headers.Contains("X-AutoOrg-Idempotent-Replay"));
    }
}
