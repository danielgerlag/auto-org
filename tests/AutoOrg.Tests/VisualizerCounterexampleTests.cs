using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using AutoOrg.Visualizer;

namespace AutoOrg.Tests;

public sealed class VisualizerCounterexampleTests
{
    private const string FailingSpec = """
        org GuardDemo version "1.0" {
          msg Pay(id: Id, amount: Int)
          role Manager { sla: 1h on_timeout -> default_reject }
          actor PayActor keyed_by(id: Id) {
            state { paid: Bool = false  amount: Int = 0  approvals: Set<Str> = {} }
            on ev: Pay from Customer {
              require ev.amount <= 500
              amount = ev.amount
              paid = true
            }
          }
          verify V {
            bounds { Id: {"T1"} amount: {50, 250} MaxMailboxes: {3} MaxAgentSteps: {1} }
            world_emit Customer : Pay -> PayActor
            invariant ManagerOver100: always forall p in PayActor: (p.paid && p.amount > 100) implies (Manager in p.approvals)
          }
        }
        """;

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    [Fact]
    public async Task Bootstrap_ExposesAnimatableCounterexample_WithStateDiffsGuardsNodesAndViolation()
    {
        var spec = AorgParser.Parse(FailingSpec);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);

        var bundle = OrgBundle.Build(spec, FailingSpec, new ProofAttestation("dev_bfs", false, report.ExploredStates, report.TransitionsExplored, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveApprovalBroker(new AutoApproveHumanHandler(), interactiveByDefault: false);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], broker);

        var port = GetFreePort();
        var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, FailingSpec, "", report, null, engine, cfg, broker, [], port));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var boot = JsonDocument.Parse(await http.GetStringAsync("/api/bootstrap")).RootElement;

            var verification = boot.GetProperty("topology").GetProperty("verification");
            Assert.False(verification.GetProperty("passed").GetBoolean());
            Assert.Equal("ManagerOver100", verification.GetProperty("violatedProperty").GetString());

            var cx = boot.GetProperty("counterexample");
            var trace = cx.GetProperty("report").GetProperty("counterexampleTrace").EnumerateArray().ToList();
            Assert.NotEmpty(trace);
            foreach (var step in trace)
            {
                Assert.Equal(JsonValueKind.Object, step.GetProperty("state").ValueKind);
                Assert.Equal(JsonValueKind.Array, step.GetProperty("changes").ValueKind);
                Assert.Equal(JsonValueKind.Array, step.GetProperty("guards").ValueKind);
                Assert.True(step.TryGetProperty("node", out _));
            }
            AssertEventsRoundTrip(trace, report.CounterexampleTrace!);
            Assert.Contains(trace, s => s.GetProperty("changes").EnumerateArray()
                .Any(c => c.GetProperty("path").GetString() == "PayActor[T1].paid" && c.GetProperty("after").GetString() == "true"));
            Assert.Contains(trace, s => s.GetProperty("node").GetString() == "PayActor"
                && s.GetProperty("guards").EnumerateArray().Any(g => g.GetProperty("kind").GetString() == "require" && g.GetProperty("passed").GetBoolean()));

            Assert.Equal(JsonValueKind.Object, cx.GetProperty("initialState").GetProperty("actors").ValueKind);
            var violation = cx.GetProperty("violation");
            Assert.Equal("PayActor[T1]", violation.GetProperty("instance").GetString());
            Assert.Equal("ManagerOver100", violation.GetProperty("property").GetString());

            var ui = await http.GetStringAsync("/");
            Assert.Contains("id=\"pane-counterexample\"", ui);
            Assert.Contains("renderCounterexamplePlayer", ui);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>
    /// Every step's structured event is serialized with its type and values (it used to be written as `{}`), and reads
    /// back to the same event.
    /// </summary>
    private static void AssertEventsRoundTrip(IReadOnlyList<JsonElement> trace, IReadOnlyList<VerificationStep> steps)
    {
        Assert.Equal(steps.Count, trace.Count);
        for (int i = 0; i < steps.Count; i++)
        {
            var expected = steps[i].Event;
            Assert.NotNull(expected);
            var json = trace[i].GetProperty("event");
            Assert.True(json.TryGetProperty("type", out _), json.GetRawText());
            var readBack = JsonSerializer.Deserialize<TraceEvent>(json.GetRawText());
            Assert.Equal(expected.GetType(), readBack!.GetType());
            Assert.Equal(TraceEventJson.Write(expected).ToJsonString(), TraceEventJson.Write(readBack).ToJsonString());
        }
    }

    [Fact]
    public void TraceJson_WritesEachStepsEvent_SoItReadsBack()
    {
        var spec = AorgParser.Parse(FailingSpec);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);
        var path = Path.Combine(Path.GetTempPath(), $"aorg-trace-{Guid.NewGuid():N}.json");
        try
        {
            AutoOrg.Cli.CounterexampleRenderer.WriteTraceJson(path, report, null, null);
            var trace = JsonDocument.Parse(File.ReadAllText(path)).RootElement
                .GetProperty("report").GetProperty("counterexampleTrace").EnumerateArray().ToList();
            AssertEventsRoundTrip(trace, report.CounterexampleTrace!);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BuildCounterexamplePayload_IsNullForPassingOrMissingReports()
    {
        var spec = AorgParser.Parse(FailingSpec);
        var passed = new VerificationReport("V", true, 1, 0, 0, null, null, null);
        Assert.Null(AutoOrgVisualizerHost.BuildCounterexamplePayload(spec, null, null));
        Assert.Null(AutoOrgVisualizerHost.BuildCounterexamplePayload(spec, passed, null));
    }

    [Fact]
    public void UiHtml_HasTracePlayer_AndPythonCopyIsByteIdentical()
    {
        var root = FindRepoRoot();
        var dotnetUi = File.ReadAllBytes(Path.Combine(root, "src", "core", "AutoOrg.Visualizer", "ui.html"));
        var pythonUi = File.ReadAllBytes(Path.Combine(root, "src", "python", "autoorg-core", "autoorg_core", "viz_ui.html"));
        Assert.Equal(dotnetUi, pythonUi);

        var html = System.Text.Encoding.UTF8.GetString(dotnetUi);
        foreach (var marker in new[] { "data-tab=\"counterexample\"", "id=\"cx-play\"", "id=\"cx-scrub\"", "Why it was allowed", "cxAnimateGraph", ".pill.fail" })
            Assert.Contains(marker, html);
    }
}
