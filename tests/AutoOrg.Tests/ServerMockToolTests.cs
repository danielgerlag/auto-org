using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;

namespace AutoOrg.Tests;

public sealed class ServerMockToolTests
{
    private const string TypedToolSpec = """
        org MockTypedTools version "1.0.0" {
          msg StockCheck(order_id: Id, sku: Str, qty: Int)
          msg StockChecked(order_id: Id, available: Int, in_stock: Bool)

          tool StockLookup {
            effect: read_only
            op check_stock(sku: Str) -> Int
          }

          actor OrderActor keyed_by(order_id: Id) {
            state {
              checked: Bool = false
              available: Int = 0
            }

            on s: StockCheck from Clerk {
              require !checked
              checked = true
              let avail = call StockLookup.check_stock(s.sku)
              available = avail + 1
              emit StockChecked(order_id, available, avail >= s.qty) -> External
            }
          }
        }
        """;

    [Fact]
    public async Task MockTools_ReturnTypedDefault_ForTypedToolOps()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-mocktyped-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "typed.aorg");
            await File.WriteAllTextAsync(specPath, TypedToolSpec);

            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();

            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindHost = "127.0.0.1", Port = port, MockTools = true
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var resp = await http.PostAsync("/v1/ingress/OrderActor/StockCheck", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "O1", sender = "Clerk", envelopeId = "e1", payload = new { order_id = "O1", sku = "CLOUD-PRO", qty = 4 } }),
                Encoding.UTF8, "application/json"));
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.StatusCode == HttpStatusCode.OK, body);

            using var doc = JsonDocument.Parse(body);
            var output = Assert.Single(doc.RootElement.GetProperty("externalOutputs").EnumerateArray());
            Assert.Equal("StockChecked", output.GetProperty("msgType").GetString());
            var payload = output.GetProperty("payload");
            Assert.Equal(1, payload.GetProperty("available").GetInt32());
            Assert.False(payload.GetProperty("in_stock").GetBoolean());

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private const string ExternSpec = """
        org MockExternContract version "1.0.0" {
          msg Refund(order_id: Id, amount: Int)
          msg Refunded(order_id: Id, amount: Int)

          extern fn refund_cap(amount: Int) -> Int
            ensures result >= 10

          actor RefundActor keyed_by(order_id: Id) {
            state {
              done: Bool = false
            }

            on r: Refund from Clerk {
              require !done
              done = true
              let cap = extern refund_cap(r.amount)
              emit Refunded(order_id, cap) -> External
            }
          }
        }
        """;

    [Fact]
    public async Task MockTools_UnboundExtern_ReturnsValueSatisfyingEnsures()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-mockextern-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "extern.aorg");
            await File.WriteAllTextAsync(specPath, ExternSpec);

            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();

            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindHost = "127.0.0.1", Port = port, MockTools = true
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var resp = await http.PostAsync("/v1/ingress/RefundActor/Refund", new StringContent(
                JsonSerializer.Serialize(new { correlationId = "R1", sender = "Clerk", envelopeId = "e1", payload = new { order_id = "R1", amount = 120 } }),
                Encoding.UTF8, "application/json"));
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.StatusCode == HttpStatusCode.OK, body);

            using var doc = JsonDocument.Parse(body);
            var output = Assert.Single(doc.RootElement.GetProperty("externalOutputs").EnumerateArray());
            Assert.True(output.GetProperty("payload").GetProperty("amount").GetInt32() >= 10, body);

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task MockToolAdapter_RecordsCallsByDefault_AndSkipsRecordingWhenDisabled()
    {
        var decl = new ToolDecl("StockLookup", EffectKind.ReadOnly,
            [new ToolOpDecl("check_stock", [new FieldDecl("sku", "Str")], "Int")]);
        var ctx = new OrgCallContext("c1", "OrderActor");
        var args = new Dictionary<string, object?> { ["sku"] = "A" };

        var recording = new RecordingMockToolAdapter(decl);
        var silent = new RecordingMockToolAdapter(decl, recordCalls: false);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(0, await recording.InvokeAsync("check_stock", ctx, args));
            Assert.Equal(0, await silent.InvokeAsync("check_stock", ctx, args));
        }

        Assert.True(recording.RecordsCalls);
        Assert.Equal(3, recording.Calls.Count);
        Assert.False(silent.RecordsCalls);
        Assert.Empty(silent.Calls);
    }

    private sealed class MutableSpecSource(OrgSpec spec) : IOrgSpecSource
    {
        public OrgSpec CurrentSpec { get; set; } = spec;
    }

    [Fact]
    public async Task MockExternDispatcher_FollowsSpecSource_OnEachInvocation()
    {
        var v1 = AorgParser.Parse(ExternSpec);
        var v2 = AorgParser.Parse(ExternSpec.Replace("ensures result >= 10", "ensures result >= 50"));
        Assert.Equal(OrgBundle.ComputeHashes(v1).ContractSha256, OrgBundle.ComputeHashes(v2).ContractSha256);

        var source = new MutableSpecSource(v1);
        var mock = new ContractSatisfyingMockExternDispatcher(source);
        var ctx = new OrgCallContext("R1", "RefundActor");
        var args = new Dictionary<string, object?> { ["amount"] = 120 };

        Assert.True(Convert.ToInt32(await mock.InvokeAsync("refund_cap", ctx, args)) >= 10);
        source.CurrentSpec = v2;
        Assert.True(Convert.ToInt32(await mock.InvokeAsync("refund_cap", ctx, args)) >= 50);
    }

    [Fact]
    public async Task ApplianceReload_TightenedExternEnsures_MockUsesReloadedSpec()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-mockreload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "extern.aorg");
            await File.WriteAllTextAsync(specPath, ExternSpec);

            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();

            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, BindHost = "127.0.0.1", Port = port, MockTools = true
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            Assert.True(await RefundAsync(http, "/v1/ingress/RefundActor/Refund", "R1") >= 10);

            await File.WriteAllTextAsync(specPath, ExternSpec.Replace("ensures result >= 10", "ensures result >= 50"));
            var (reloaded, detail) = await srv.TryReloadSpecAsync!(CancellationToken.None);
            Assert.True(reloaded, detail);

            Assert.True(await RefundAsync(http, "/v1/ingress/RefundActor/Refund", "R2") >= 50);

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ApiModeUpgrade_TightenedExternEnsures_MockUsesUpgradedSpec()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-mockupgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();

            await using var srv = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", RegistryDir = tmpDir, BindHost = "127.0.0.1", Port = port, MockTools = true
            });
            await srv.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var dep = await http.PostAsync("/v1/orgs/refunds/deploy",
                new StringContent(JsonSerializer.Serialize(new { aorgSource = ExternSpec }), Encoding.UTF8, "application/json"));
            var depBody = await dep.Content.ReadAsStringAsync();
            Assert.True(dep.IsSuccessStatusCode, depBody);

            Assert.True(await RefundAsync(http, "/v1/orgs/refunds/ingress/RefundActor/Refund", "R1") >= 10);

            var upg = await http.PostAsync("/v1/orgs/refunds/upgrade", new StringContent(
                JsonSerializer.Serialize(new { aorgSource = ExternSpec.Replace("ensures result >= 10", "ensures result >= 50"), policy = "migrate_in_place" }),
                Encoding.UTF8, "application/json"));
            var upgBody = await upg.Content.ReadAsStringAsync();
            Assert.True(upg.IsSuccessStatusCode, upgBody);

            Assert.True(await RefundAsync(http, "/v1/orgs/refunds/ingress/RefundActor/Refund", "R2") >= 50);

            await srv.App.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static async Task<int> RefundAsync(HttpClient http, string path, string orderId)
    {
        var resp = await http.PostAsync(path, new StringContent(
            JsonSerializer.Serialize(new { correlationId = orderId, sender = "Clerk", envelopeId = $"e-{orderId}", payload = new { order_id = orderId, amount = 120 } }),
            Encoding.UTF8, "application/json"));
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var output = Assert.Single(doc.RootElement.GetProperty("externalOutputs").EnumerateArray());
        return output.GetProperty("payload").GetProperty("amount").GetInt32();
    }
}
