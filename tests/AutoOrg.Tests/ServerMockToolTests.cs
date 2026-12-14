using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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
}
