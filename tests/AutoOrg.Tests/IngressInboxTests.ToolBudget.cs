using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using Microsoft.Extensions.DependencyInjection;
using Orleans;

namespace AutoOrg.Tests;

public sealed partial class IngressInboxTests
{
    private static string ToolAdmissionSpec => Path.Combine(RepoRoot(), "tests", "fixtures", "budget", "tool-admission.aorg");

    private static async Task<InboxEntry> RunBudgetedTurnAsync(IngressInbox inbox, string key)
    {
        var env = new OrgEnvelope("budget-entry", "budget-run", "Client", "Desk", "Start",
            new Dictionary<string, object?> { ["id"] = key });
        var admission = await inbox.AdmitAsync(new IngressSubmission(env, InboxEntryCodec.Sha256Hex("body"), "ingress"));
        var entry = Assert.IsType<InboxEntry>(await inbox.WaitForTerminalAsync(env.EnvelopeId, TimeSpan.FromSeconds(15)));
        Assert.Equal(false, (await inbox.ReceiptAsync(entry, admission.ReceiptId))["outputsComplete"]);
        return entry;
    }

    [Fact]
    public async Task Rendezvous_CompletedLanePreservesOwnerToolBudgetRefusal()
    {
        var dir = Directory.CreateTempSubdirectory("autoorg-rendezvous-budget-");
        try
        {
            var bindings = Path.Combine(dir.FullName, "bindings.toml");
            await File.WriteAllTextAsync(bindings, "[ingress]\ninbox = \"on\"\nlane_release = \"completed\"\n");
            int ingressPort = GetFreePort(), ownerPort = GetFreePort();
            var ring = new[] { new ClusterPeer("ingress", $"http://127.0.0.1:{ingressPort}"), new ClusterPeer("owner", $"http://127.0.0.1:{ownerPort}") };
            AutoOrgServerOptions Node(string id, int port) => new()
            {
                SpecPath = ToolAdmissionSpec, BindingsPath = bindings, MockTools = true, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                ClusterMode = "rendezvous", BindHost = "127.0.0.1", Port = port, PodIp = id, PodName = id, StaticPeers = ring
            };
            await using var ingress = await ApplianceHostBuilder.BuildAsync(Node("ingress", ingressPort));
            await using var owner = await ApplianceHostBuilder.BuildAsync(Node("owner", ownerPort));
            await ingress.App.StartAsync();
            await owner.App.StartAsync();
            var key = Enumerable.Range(1, 100).Select(i => $"k-{i}").First(k => OrgClusterRouter.PickOwner("Desk", k, ring).PeerId == "owner");
            var receipt = await RunBudgetedTurnAsync(ingress.Inbox!, key);
            Assert.Equal((InboxStatus.Failed, InboxOutcome.BudgetExceeded, false), (receipt.Status, receipt.Outcome, receipt.OutputsComplete));
            Assert.Equal(true, owner.Engine!.GetActorState("Desk", key)!["started"]);
            Assert.Equal(1, Assert.Single(await owner.Engine.ListDeadOutboxBatchesAsync()).Batch.DeliveredThrough);
            await ingress.App.StopAsync();
            await owner.App.StopAsync();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Orleans_HandoffReportsIncompleteOutputsAfterToolBudgetDenial()
    {
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = ToolAdmissionSpec, MockTools = true, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
            ClusterMode = "orleans", OrleansUseLocalhost = true, Port = GetFreePort(), BindHost = "127.0.0.1", PodIp = "127.0.0.1",
            OrleansSiloPort = GetFreePort(), OrleansGatewayPort = GetFreePort()
        });
        await server.App.StartAsync();
        var receipt = await RunBudgetedTurnAsync(server.Inbox!, "A");
        Assert.Equal((InboxStatus.Completed, InboxOutcome.Committed, false), (receipt.Status, receipt.Outcome, receipt.OutputsComplete));
        var grain = server.App.Services.GetRequiredService<IGrainFactory>().GetGrain<IOrgActorGrain>("Desk::A");
        var state = await grain.InspectStateAsync();
        Assert.Contains("budget-entry", state.ProcessedEnvelopeIds);
        Assert.Empty(state.PendingOutbox);
        Assert.Equal(2, state.DeadOutbox.Count);
        Assert.Contains("Budget", state.DeadOutbox[0].LastError);
        Assert.Equal(0.60, server.Engine!.Budgets.GetSnapshot("budget-run").TotalUsd);

        // An operator can queue the turn's remaining effects again. The budget still refuses them.
        using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.First()) };
        Task<HttpResponseMessage> RequeueAsync(object item) => http.PostAsync($"/v1/state/Desk/A/outbox/dead/{item}/requeue", null);
        using var requeued = await RequeueAsync(state.DeadOutbox[1].ItemId);
        Assert.Equal((200, 2), ((int)requeued.StatusCode, System.Text.Json.JsonDocument.Parse(await requeued.Content.ReadAsStringAsync()).RootElement.GetProperty("items").GetInt32()));
        foreach (var unknown in new object[] { Guid.NewGuid(), Guid.Empty, "nope" })
        {
            using var missing = await RequeueAsync(unknown);
            Assert.Equal(404, (int)missing.StatusCode);
        }
        using var stopped = await http.PostAsync($"/v1/state/Desk/A/outbox/retrying/{state.DeadOutbox[1].ItemId}/stop", null);
        Assert.Equal(409, (int)stopped.StatusCode);
        await server.App.StopAsync();
    }
}
