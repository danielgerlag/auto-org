using System.Net;
using System.Net.Http.Json;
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
    public async Task PendingApprovals_RequiresReadAccessAndMatchesBootstrap()
    {
        var spec = AorgParser.Parse(FailingSpec);
        var bundle = OrgBundle.Build(spec, FailingSpec, new ProofAttestation("dev_bfs", false, 0, 0, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveRoleTaskBroker();
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], broker);
        var port = GetFreePort();
        await using var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, FailingSpec, "", null, null, engine, cfg, broker, [], port,
            AuthorizeRead: ctx => ctx.Request.Headers.ContainsKey("X-Reader")));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        const string path = "/api/role-tasks/pending";
        var decision = broker.AssignRoleTaskAsync(new RoleTaskRequest(
            "c1", "PayActor", "Manager", "Approve", "hash", new Dictionary<string, object?> { ["amount"] = 250 }, null, "T1", "id", "gate1"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(path)).StatusCode);
        http.DefaultRequestHeaders.Add("X-Reader", "yes");
        var boot = await http.GetFromJsonAsync<JsonElement>("/api/bootstrap");
        var queue = await http.GetFromJsonAsync<JsonElement>(path);
        Assert.Single(queue.EnumerateObject());
        Assert.True(JsonElement.DeepEquals(boot.GetProperty("pendingRoleTasks"), queue.GetProperty("pending")));
        var request = Assert.Single(queue.GetProperty("pending").EnumerateArray());
        Assert.True(broker.TryResolve(request.GetProperty("taskId").GetString()!, new Dictionary<string, object?> { ["approved"] = true }, "reader", "ok"));
        await decision;
        Assert.Empty((await http.GetFromJsonAsync<JsonElement>(path)).GetProperty("pending").EnumerateArray());
    }

    [Fact]
    public async Task MemoryCuration_RejectsShiftedProposalsWithoutMutatingTheReplacement()
    {
        var source = FailingSpec.Replace("msg Pay", "memory Notes: kv Internal\n  msg Pay");
        var spec = AorgParser.Parse(source);
        var bundle = OrgBundle.Build(spec, source, new ProofAttestation("dev_bfs", false, 0, 0, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveRoleTaskBroker(new AutoRespondRoleTaskHandler(), interactiveByDefault: false);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], broker);
        var backend = engine.Memory.GetSharedBackend("Notes");
        backend.Propose("first", "A");
        backend.Propose("same", "B");
        backend.Propose("same", "C");
        var port = GetFreePort();
        await using var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, source, "", null, null, engine, cfg, broker, [], port,
            AllowAnonymousLocalDevelopment: true));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var boot = await http.GetFromJsonAsync<JsonElement>("/api/bootstrap");
        var notes = boot.GetProperty("memories").GetProperty("Notes");
        var expectedProposal = notes.GetProperty("staged")[1];
        const string path = "/api/memory/Notes/curate";
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync(path, new { action = "discard", index = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(path, new { index = 1, expectedProposal })).StatusCode);
        Assert.True(notes.GetProperty("conditionalCuration").GetBoolean());
        foreach (object? index in new object?[] { null, -1, "0", 0.5 })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(path, new { index, expectedProposal })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(path, new { expectedProposal })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(path, new { index = 0, expectedProposal = (object?)null })).StatusCode);
        Assert.Empty(backend.ReadAll());
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync(path, new { index = 0, expectedProposal })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(path, new { action = "discard", index = 0, expectedProposal })).StatusCode);
        Assert.Equal("same", Assert.Single(backend.ReadAll()));
        Assert.Equal(("C", "same"), Assert.Single(backend.PeekStaged()));
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync(path, new { action = "discard", index = 0, expectedProposal = notes.GetProperty("staged")[2] })).StatusCode);
        Assert.Empty(backend.PeekStaged());
    }

    [Fact]
    public async Task Bootstrap_UsesExternalRoutesAndDropsStartupPresetsAfterUpgrade()
    {
        const string source = """
            org Orders version "1.0"
              enum Priority { Low, High }
              msg Submit(orderId: Id, priority: Priority)
              msg Review(ticket: Id)
              msg Internal(orderId: Id)
              agent Reviewer { receives Review }
              actor OrdersActor[orderId: Id] {
                state { count: Int = 0 }
                on ev: Internal from Reviewer { count = 0 }
                on ev: Submit from Customer | Reviewer | Partner { count = 1 }
              }
            """;
        var spec = AorgParser.Parse(source);
        var proof = new ProofAttestation("dev_bfs", false, 0, 0, [], "test");
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveRoleTaskBroker(new AutoRespondRoleTaskHandler(), interactiveByDefault: false);
        await using var engine = new OrgFabricEngine(OrgBundle.Build(spec, source, proof), ProofPolicy.UnsafeUnverified, cfg, [], broker);
        var preset = new VisualizerScenario("review", "Review", "", "Partner", "Reviewer", "Review", new Dictionary<string, object?>());
        var port = GetFreePort();
        await using var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, source, "", null, null, engine, cfg, broker, [preset], port,
            AllowAnonymousLocalDevelopment: true));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var initial = await http.GetFromJsonAsync<JsonElement>("/api/bootstrap");
        Assert.Equal("Review", initial.GetProperty("defaultEntry").GetProperty("msgType").GetString());
        Assert.Single(initial.GetProperty("scenarios").EnumerateArray());

        var next = source.Replace("count = 1", "count = 2");
        await engine.UpgradeBundleAsync(OrgBundle.Build(AorgParser.Parse(next), next, proof));
        var boot = await http.GetFromJsonAsync<JsonElement>("/api/bootstrap");
        Assert.Empty(boot.GetProperty("scenarios").EnumerateArray());
        Assert.Equal("orderId", boot.GetProperty("defaultEntry").GetProperty("idField").GetString());
        var schema = boot.GetProperty("dispatchSchema");
        var routes = schema.GetProperty("routes").EnumerateArray().Select(r => (
            r.GetProperty("externalSender").GetString(), r.GetProperty("targetActor").GetString(), r.GetProperty("msgType").GetString()));
        Assert.Equal([("Customer", "OrdersActor", "Submit"), ("Partner", "OrdersActor", "Submit"), ("*", "Reviewer", "Review")], routes);
        var messages = schema.GetProperty("messages");
        Assert.Equal(["Submit", "Review"], messages.EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        var priority = messages[0].GetProperty("fields")[1];
        Assert.Equal("priority", priority.GetProperty("name").GetString());
        Assert.Equal("Priority", priority.GetProperty("typeName").GetString());
        var choices = Assert.Single(schema.GetProperty("enums").EnumerateArray());
        Assert.Equal("Priority", choices.GetProperty("name").GetString());
        Assert.Equal(["Low", "High"], choices.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
        using var dispatch = await http.PostAsJsonAsync("/api/dispatch", new { payload = new { orderId = "O1", priority = "Low" } });
        Assert.Equal(HttpStatusCode.Accepted, dispatch.StatusCode);
        Assert.Equal("O1", (await dispatch.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Bootstrap_ReportsCertificateClaimsWithoutEnvelopeOrProofDetails()
    {
        var source = FailingSpec.Replace("p.amount > 100", "p.amount > 500");
        var spec = AorgParser.Parse(source);
        var cert = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(spec, "bfs").Certificate);
        var attestation = ProofAttestation.FromCertificate(cert, new DsseEnvelope("test", "opaque-payload", []));
        var bundle = OrgBundle.Build(spec, source, attestation);
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveRoleTaskBroker(new AutoRespondRoleTaskHandler(), interactiveByDefault: false);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], broker);
        var port = GetFreePort();
        await using var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, source, "", null, null, engine, cfg, broker, [], port,
            AllowAnonymousLocalDevelopment: true));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var boot = await http.GetFromJsonAsync<JsonElement>("/api/bootstrap");
        var claim = boot.GetProperty("bundle").GetProperty("attestation");
        Assert.Equal(attestation.VerifierVersion, claim.GetProperty("verifierVersion").GetString());
        var summary = claim.GetProperty("certificate");
        Assert.Equal(cert.Engine, summary.GetProperty("engine").GetString());
        Assert.Equal(cert.Coverage.PropertiesChecked, summary.GetProperty("coverage").GetProperty("propertiesChecked").GetInt32());
        Assert.False(summary.TryGetProperty("bounds", out _));
        Assert.False(claim.TryGetProperty("envelope", out _));
        Assert.True(claim.GetProperty("envelopePresent").GetBoolean());
        Assert.False(claim.TryGetProperty("trusted", out _));
        Assert.Equal(JsonValueKind.Null, boot.GetProperty("topology").GetProperty("verification").ValueKind);
    }

    [Fact]
    public async Task Bootstrap_ExposesAnimatableCounterexample_WithStateDiffsGuardsNodesAndViolation()
    {
        var spec = AorgParser.Parse(FailingSpec);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.False(report.Passed);

        var bundle = OrgBundle.Build(spec, FailingSpec, new ProofAttestation("dev_bfs", false, report.ExploredStates, report.TransitionsExplored, [], "test"));
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        var broker = new InteractiveRoleTaskBroker(new AutoRespondRoleTaskHandler(), interactiveByDefault: false);
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified, cfg, [], broker);

        var port = GetFreePort();
        var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
            spec, FailingSpec, "", report, null, engine, cfg, broker, [], port,
            AllowAnonymousLocalDevelopment: true));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var discovery = JsonDocument.Parse(await http.GetStringAsync("/mission/discovery"));
            var info = discovery.RootElement;
            Assert.Equal(1, info.GetProperty("protocolVersion").GetInt32());
            Assert.Equal("visualizer", info.GetProperty("mode").GetString());
            Assert.Contains(info.GetProperty("capabilities").EnumerateArray(), cap => cap.GetString() == "bootstrap");
            Assert.Contains(info.GetProperty("capabilities").EnumerateArray(), cap => cap.GetString() == "roleTaskQueue");
            Assert.Contains(info.GetProperty("capabilities").EnumerateArray(), cap => cap.GetString() == "stream");
            var node = info.GetProperty("node");
            Assert.True(node.GetProperty("workingSetBytes").GetInt64() > 0);
            Assert.True(node.GetProperty("uptimeSeconds").GetDouble() > 0);
            Assert.True(node.GetProperty("cpuSeconds").GetDouble() >= 0);
            Assert.Equal(Environment.ProcessorCount, node.GetProperty("processors").GetInt32());
            Assert.Contains("Mission Control", await http.GetStringAsync("/mission"));
            using var script = await http.GetAsync("/mission/api.js");
            Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
            using var stylesheet = await http.GetAsync("/mission/style.css");
            Assert.Equal("text/css", stylesheet.Content.Headers.ContentType?.MediaType);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/mission/ui.html")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/mission/missing.js")).StatusCode);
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
