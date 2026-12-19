using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using AutoOrg.Cli;
using Xunit;

namespace AutoOrg.Tests;

public sealed class AorgLspServerTests
{
    private const string ValidSpec = """
        org LspDemo version "0.1.0"
        msg PayOrder(order_id: Id, amount_usd: Int)
        msg Paid(order_id: Id)

        irreversible tool PaymentApi {
          pay(order_id: Id, amount_usd: Int) -> Str
        }

        role Manager sla 4h timeout expire
        approval Review { prompt "Approve?" }

        actor OrderActor[order_id: Id] {
          state { paid = false }
          on p: PayOrder from Client {
            require !paid
            paid = true
            call PaymentApi.pay(order_id, p.amount_usd)
            emit Paid(order_id) -> External
          }
        }
        decision Route(n: Int) first { n > 0 => Accept else => Reject }
        msg Routed(result: RouteResult)
        """;

    private const string ViolatingSpec = """
        org BadDemo version "0.1.0"
        msg PayOrder(order_id: Id)
        irreversible tool PaymentApi {
          pay(order_id: Id) -> Str
        }
        role Manager
        agent RogueAgent[order_id] {
          model "m" turns 2
          tools PaymentApi
          receives PayOrder
          escalates Manager
          "test"
        }
        policy Controls {
          deny agent(*) -> tool(PaymentApi)
        }
        """;

    private static async Task SendFrameAsync(Stream s, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var hdr = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
        await s.WriteAsync(hdr);
        await s.WriteAsync(bytes);
        await s.FlushAsync();
    }

    private static async Task<JsonDocument> ReadFrameAsync(Stream s)
    {
        var hdr = new List<byte>();
        var b = new byte[1];
        while (true)
        {
            Assert.Equal(1, await s.ReadAsync(b));
            hdr.Add(b[0]);
            if (hdr.Count >= 4 && hdr[^4] == '\r' && hdr[^3] == '\n' && hdr[^2] == '\r' && hdr[^1] == '\n')
                break;
        }
        var len = int.Parse(Encoding.ASCII.GetString(hdr.ToArray()).Split("Content-Length:")[1].Trim());
        var body = new byte[len];
        int read = 0;
        while (read < len) read += await s.ReadAsync(body.AsMemory(read, len - read));
        return JsonDocument.Parse(body);
    }

    [Fact]
    public async Task LspServer_OnOpen_PublishesCounterexampleOnInvariant_AndGuardThatLetItThrough()
    {
        const string spec = """
            org GuardDemo version "1.0"
              msg Pay(id: Id, amount: Int)
              role Manager sla 1h timeout expire
              actor PayActor[id: Id] {
                state { paid: Bool = false  amount: Int = 0  approvals: Set<Str> = {} }
                on ev: Pay from Customer {
                  require ev.amount <= 500
                  amount = ev.amount
                  paid = true
                }
              }
              verify V {
                bounds { Id: {"T1"} amount: {50, 250} max_mailboxes: 3 max_agent_steps: 1 }
                input Customer: Pay -> PayActor
                invariant ManagerOver100: forall p in PayActor: (p.paid && p.amount > 100) implies (Manager in p.approvals)
                conservation Ledger: sum(PayActor.amount) == in_transit(Pay.amount)
              }
            """;
        var c2s = new Pipe();
        var s2c = new Pipe();
        var server = new AorgLspServer(c2s.Reader.AsStream(), s2c.Writer.AsStream());
        var runTask = Task.Run(() => server.RunAsync());
        var tx = c2s.Writer.AsStream();
        var rx = s2c.Reader.AsStream();
        const string uri = "file:///tmp/guard-demo.aorg";

        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        using (await ReadFrameAsync(rx)) { }
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, languageId = "aorg", version = 1, text = spec } }
        });
        using (var diag = await ReadFrameAsync(rx))
        {
            var diags = diag.RootElement.GetProperty("params").GetProperty("diagnostics").EnumerateArray().ToList();
            var hint = Assert.Single(diags, d => d.GetProperty("code").GetString() == "AORG_INDUCTION");
            Assert.Equal(3, hint.GetProperty("severity").GetInt32());
            Assert.Contains("V.Ledger was not checked", hint.GetProperty("message").GetString());
            var violation = Assert.Single(diags, d => d.GetProperty("code").GetString() == "AORG_VERIFY");
            Assert.Equal(1, violation.GetProperty("severity").GetInt32());
            Assert.Equal(14, violation.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
            Assert.Contains("PayActor[T1]", violation.GetProperty("message").GetString());
            var related = violation.GetProperty("relatedInformation").EnumerateArray().ToList();
            Assert.Equal(2, related.Count);
            Assert.Equal(5, related[1].GetProperty("location").GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

            var guard = Assert.Single(diags, d => d.GetProperty("code").GetString() == "AORG_VERIFY_GUARD");
            Assert.Equal(3, guard.GetProperty("severity").GetInt32());
            var start = guard.GetProperty("range").GetProperty("start");
            Assert.Equal((6, 6), (start.GetProperty("line").GetInt32(), start.GetProperty("character").GetInt32()));
            Assert.Contains("ev.amount=101", guard.GetProperty("message").GetString());
        }

        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "exit" });
        await runTask;
    }

    [Fact]
    public async Task LspServer_ReportsUncheckedConservationOnOpenAndEditWithoutModelChecking()
    {
        const string spec = """
            org Ledger
            actor A { state { x: Int = 0 } }
            verify V { conservation Balance: sum(A.x) == sum(A.x) }
            """;
        const string uri = "file:///tmp/editor-ledger.aorg";
        var c2s = new Pipe();
        var s2c = new Pipe();
        var server = new AorgLspServer(c2s.Reader.AsStream(), s2c.Writer.AsStream());
        var run = Task.Run(() => server.RunAsync());
        var tx = c2s.Writer.AsStream();
        var rx = s2c.Reader.AsStream();
        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { initializationOptions = new { verifyOnSave = false } } });
        using (await ReadFrameAsync(rx)) { }
        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, version = 1, text = spec } } });
        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "textDocument/didChange",
            @params = new { textDocument = new { uri, version = 2 },
                contentChanges = new[] { new { text = spec.Replace("Balance", "Edited") } } } });
        foreach (var name in new[] { "Balance", "Edited" })
        {
            using var frame = await ReadFrameAsync(rx);
            var diagnostics = frame.RootElement.GetProperty("params").GetProperty("diagnostics").EnumerateArray();
            var hint = Assert.Single(diagnostics, d => d.GetProperty("code").GetString() == "AORG_INDUCTION");
            Assert.Contains($"V.{name} was not checked", hint.GetProperty("message").GetString());
        }
        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "exit" });
        await run;
    }

    [Fact]
    public async Task LspServer_CapsTheModelCheckAtTheEditorBudget_EvenWhenTheSpecAllowsMore()
    {
        // `max_states` used to replace the editor budget, so this spec ran 300000 states inside the request loop.
        const string spec = """
            org BigSpace version "1.0"
              msg Add(id: Id, n: Int)
              actor A[id: Id] {
                state { c: Int = 0 }
                on m: Add from W { c = c + m.n }
              }
              verify V {
                bounds { Id: {"K1", "K2", "K3", "K4"} n: {1, 2, 3, 4, 5, 6, 7, 8, 9} max_world_inputs_per_key: 6 max_mailboxes: 6 max_states: 300000 symmetry_reduction: false partial_order_reduction: false }
                input W: Add -> A
                invariant Ok: forall a in A: a.c == a.c
              }
              verify Ledger { conservation Balanced: sum(A.c) == sum(A.c) }
            """;
        var c2s = new Pipe();
        var s2c = new Pipe();
        var server = new AorgLspServer(c2s.Reader.AsStream(), s2c.Writer.AsStream());
        var runTask = Task.Run(() => server.RunAsync());
        var tx = c2s.Writer.AsStream();
        var rx = s2c.Reader.AsStream();

        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        using (await ReadFrameAsync(rx)) { }
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = "file:///tmp/big.aorg", languageId = "aorg", version = 1, text = spec } }
        });
        using (var diag = await ReadFrameAsync(rx))
        {
            var diags = diag.RootElement.GetProperty("params").GetProperty("diagnostics").EnumerateArray().ToList();
            var limit = Assert.Single(diags, d => d.GetProperty("code").GetString() == "AORG_VERIFY_LIMIT");
            var message = limit.GetProperty("message").GetString();
            Assert.Contains($"truncated at {AorgLspServer.EditorMaxStates} states", message);
            Assert.Contains("max_states: 300000", message);
            Assert.Contains("aorg verify <spec.aorg> --backend induction", message);
        }

        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "exit" });
        await runTask;
    }

    [Fact]
    public async Task LspServer_Diagnostics_Definition_Hover_Outline_And_Completion_WorkEndToEnd()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var server = new AorgLspServer(c2s.Reader.AsStream(), s2c.Writer.AsStream());
        var runTask = Task.Run(() => server.RunAsync());

        var tx = c2s.Writer.AsStream();
        var rx = s2c.Reader.AsStream();
        const string uri = "file:///tmp/demo.aorg";

        // 1. Initialize
        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { } });
        using (var initResp = await ReadFrameAsync(rx))
        {
            Assert.True(initResp.RootElement.GetProperty("result").GetProperty("capabilities").GetProperty("definitionProvider").GetBoolean());
            Assert.True(initResp.RootElement.GetProperty("result").GetProperty("capabilities").GetProperty("documentFormattingProvider").GetBoolean());
        }

        // 2. didOpen valid spec -> 0 diagnostics
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, languageId = "aorg", version = 1, text = ValidSpec } }
        });
        using (var diag1 = await ReadFrameAsync(rx))
        {
            Assert.Equal("textDocument/publishDiagnostics", diag1.RootElement.GetProperty("method").GetString());
            Assert.Equal(0, diag1.RootElement.GetProperty("params").GetProperty("diagnostics").GetArrayLength());
        }

        // 3. Go-to-definition on `PaymentApi` in `call PaymentApi.pay(...)` (line 16, col 14)
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "textDocument/definition",
            @params = new { textDocument = new { uri }, position = new { line = 16, character = 14 } }
        });
        using (var defResp = await ReadFrameAsync(rx))
        {
            var startLine = defResp.RootElement.GetProperty("result").GetProperty("range").GetProperty("start").GetProperty("line").GetInt32();
            Assert.Equal(4, startLine); // `tool PaymentApi {`
        }
        var lastLine = ValidSpec.Count(c => c == '\n');
        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 8, method = "textDocument/definition",
            @params = new { textDocument = new { uri }, position = new { line = lastLine, character = 20 } } });
        using (var defResp = await ReadFrameAsync(rx))
        {
            var start = defResp.RootElement.GetProperty("result").GetProperty("range").GetProperty("start");
            Assert.Equal(lastLine - 1, start.GetProperty("line").GetInt32());
            Assert.Equal("decision ".Length, start.GetProperty("character").GetInt32());
        }

        // 4. Hover on `PaymentApi`
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "textDocument/hover",
            @params = new { textDocument = new { uri }, position = new { line = 16, character = 14 } }
        });
        using (var hoverResp = await ReadFrameAsync(rx))
        {
            var md = hoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString();
            Assert.Contains("PaymentApi", md);
            Assert.Contains("irreversible tool PaymentApi", md);
            Assert.Contains("pay(order_id: Id, amount_usd: Int) -> Str", md);
        }

        // 5. Document symbols + completions
        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 4, method = "textDocument/documentSymbol", @params = new { textDocument = new { uri } } });
        using (var symResp = await ReadFrameAsync(rx))
            Assert.True(symResp.RootElement.GetProperty("result").GetArrayLength() >= 5);

        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 5, method = "textDocument/completion", @params = new { textDocument = new { uri }, position = new { line = 1, character = 0 } } });
        using (var compResp = await ReadFrameAsync(rx))
        {
            var labels = compResp.RootElement.GetProperty("result").EnumerateArray().Select(x => x.GetProperty("label").GetString()).ToArray();
            Assert.Contains("PaymentApi", labels);
            Assert.Contains("Review", labels);
            Assert.Contains("approval", labels);
            Assert.Contains("match", labels);
            Assert.Contains("max_states", labels);
            Assert.DoesNotContain("role_task", labels);
            Assert.DoesNotContain("decide", labels);
        }

        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 7, method = "textDocument/formatting", @params = new { textDocument = new { uri } } });
        using (var formatResp = await ReadFrameAsync(rx))
        {
            var edit = Assert.Single(formatResp.RootElement.GetProperty("result").EnumerateArray());
            Assert.Equal(AorgFormatter.Format(ValidSpec), edit.GetProperty("newText").GetString());
            Assert.Equal(ValidSpec.Count(c => c == '\n'), edit.GetProperty("range").GetProperty("end").GetProperty("line").GetInt32());
        }

        // 6. didChange with policy violation -> live ERROR diagnostic
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            method = "textDocument/didChange",
            @params = new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = ViolatingSpec } } }
        });
        using (var diag2 = await ReadFrameAsync(rx))
        {
            var diags = diag2.RootElement.GetProperty("params").GetProperty("diagnostics");
            Assert.True(diags.GetArrayLength() >= 1);
            Assert.Equal(1, diags[0].GetProperty("severity").GetInt32());
        }

        // 7. Shutdown + exit
        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 6, method = "shutdown" });
        using (var _ = await ReadFrameAsync(rx)) { }
        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "exit" });
        await runTask;
    }

    [Fact]
    public async Task LspServer_InspectDocument_ReturnsTopology_InlayHints_And_CounterexampleTrace()
    {
        const string failingVerifySpec = """
            org BuggyPayout version "1.0.0"
                msg PayReq(id: Id, amount: Int)
                irreversible tool BankApi {
                    send(id: Id, amount: Int) -> Bool
                }
                actor Gate[id: Id] {
                    state { paid: Bool = false  amount: Int = 0 }
                    on ev: PayReq from Client {
                        require ev.amount <= 500
                        amount = ev.amount
                        paid = true
                        call BankApi.send(id, ev.amount)
                    }
                }
                verify NoPay {
                    bounds { Id: {"T1"} amount: {10, 250} max_mailboxes: 3 max_agent_steps: 1 }
                    input Client: PayReq -> Gate
                    for Gate { invariant NeverPaid: paid == false }
                }
            """;

        var c2s = new Pipe();
        var s2c = new Pipe();
        var server = new AorgLspServer(c2s.Reader.AsStream(), s2c.Writer.AsStream());
        var runTask = Task.Run(() => server.RunAsync());
        var tx = c2s.Writer.AsStream();
        var rx = s2c.Reader.AsStream();
        const string uri = "file:///tmp/buggy-payout.aorg";

        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { initializationOptions = new { verifyOnSave = true, documentStateNotifications = true } }
        });
        using (var _ = await ReadFrameAsync(rx)) { }

        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            method = "textDocument/didOpen",
            @params = new { textDocument = new { uri, languageId = "aorg", version = 1, text = failingVerifySpec } }
        });
        // Expect publishDiagnostics followed by aorg/documentState notification
        using (var diag = await ReadFrameAsync(rx))
            Assert.Equal("textDocument/publishDiagnostics", diag.RootElement.GetProperty("method").GetString());
        using (var pushed = await ReadFrameAsync(rx))
        {
            Assert.Equal("aorg/documentState", pushed.RootElement.GetProperty("method").GetString());
            var p = pushed.RootElement.GetProperty("params");
            Assert.Equal("BuggyPayout", p.GetProperty("orgName").GetString());
            Assert.True(p.GetProperty("topology").GetProperty("nodes").GetArrayLength() >= 2);
            Assert.True(p.GetProperty("inlayHints").GetArrayLength() >= 1);
            var ver = p.GetProperty("verifications")[0];
            Assert.False(ver.GetProperty("passed").GetBoolean());
            Assert.True(ver.GetProperty("trace").GetArrayLength() >= 1);
        }

        // Explicit aorg/inspectDocument request returns the same structured inspection
        await SendFrameAsync(tx, new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "aorg/inspectDocument",
            @params = new { textDocument = new { uri }, runModelCheck = true }
        });
        // Model check re-publishes diagnostics + documentState before response
        using (var _ = await ReadFrameAsync(rx)) { }
        using (var _ = await ReadFrameAsync(rx)) { }
        using (var resp = await ReadFrameAsync(rx))
        {
            var res = resp.RootElement.GetProperty("result");
            Assert.Equal("BuggyPayout", res.GetProperty("orgName").GetString());
            Assert.False(res.GetProperty("verifications")[0].GetProperty("passed").GetBoolean());
        }

        await SendFrameAsync(tx, new { jsonrpc = "2.0", id = 3, method = "shutdown" });
        using (var _ = await ReadFrameAsync(rx)) { }
        await SendFrameAsync(tx, new { jsonrpc = "2.0", method = "exit" });
        await runTask;
    }
}
