using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// A named <c>sandbox_workspace</c> has one user at a time, and bindings whose locks could deadlock are refused. The Python
/// runtime has the same rules (<c>test_shared_workspace_lock.py</c>).
/// </summary>
public sealed class SharedWorkspaceLockTests : IDisposable
{
    internal const string Source = """
        org SharedWorkspace version "1.0.0"
          msg Build(id: Id)
          msg Review(id: Id)
          msg Check(id: Id)
          readonly tool Shell { run(id: Id) -> Str }
          readonly tool Other { run(id: Id) -> Str }
          role Owner sla 1h timeout expire
          agent Builder[id] {
            model "m" turns 2
            receives Build
            tools Shell
            escalates Owner
            "Build."
          }
          agent Reviewer[id] {
            model "m" turns 2
            receives Review
            escalates Owner
            "Review."
          }
          agent Scout {
            model "m" turns 2
            receives Review
            tools Shell
            escalates Owner
            "Scout."
          }
          actor Gate[id: Id] {
            state { n: Int = 0 }
            on c: Check from Client { let seen = call Shell.run(c.id) n = n + 1 }
          }
        """;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly Dictionary<string, string> Shared = new() { ["Builder"] = "repo", ["Reviewer"] = "repo" };

    private readonly string _root = Directory.CreateTempSubdirectory("aorg-ws-").FullName;
    private readonly RecordingThreadStore _threads = new();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("in_memory", "Reviewer", "Review")]
    [InlineData("in_memory", "Gate", "Check")]
    [InlineData("json_dir", "Reviewer", "Review")]
    [InlineData("json_dir", "Gate", "Check")]
    public async Task OneProcessNeedsNoSharedDatabaseToTakeTurns(string store, string target, string msgType)
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var engine = Engine(Bindings(Shared, store: store), async shell =>
        {
            if (shell.AgentName != "Builder") return;
            entered.SetResult();
            await release.Task;
        }, threads: null);

        var building = Submit(engine, "Builder", "Build");
        await entered.Task.WaitAsync(Limit);
        var other = Submit(engine, target, msgType, "e2", "other");
        var finishedWhileHeld = await Task.WhenAny(other, Task.Delay(300)) == other;
        release.SetResult();
        await building.WaitAsync(Limit);
        await other.WaitAsync(Limit);

        Assert.False(finishedWhileHeld);
    }

    [Theory]
    [InlineData("Reviewer", "Builder", "repo", "entity", "Builder -> Reviewer -> Builder")]
    [InlineData("repo", "Builder", "Reviewer", "entity", "Builder -> Reviewer -> Builder")]
    // A thread key can be "default" too, which is the key of every tool with a shared scope.
    [InlineData("repo", "Builder", "Reviewer", "shared", "Builder -> Reviewer -> Builder")]
    // Two turns can have each other's thread key as their correlation.
    [InlineData("repo", null, "repo", "correlation", "repo -> repo")]
    public void BindingsWhoseLocksFormACircleAreRefused(string builder, string? reviewer, string tool, string scope, string cycle)
    {
        var agents = new Dictionary<string, string> { ["Builder"] = builder };
        if (reviewer is not null) agents["Reviewer"] = reviewer;

        var refused = Assert.Throws<OrgBindingsValidationException>(() => Config(Bindings(agents, tool, scope)));
        Assert.Contains(cycle, refused.Message);

        // What the message advises is accepted.
        Assert.Contains("sandbox_scope = \"entity\"", refused.Message);
        Config(Bindings(agents.ToDictionary(a => a.Key, _ => "repo"), "repo", "entity"));
    }

    [Theory]
    [InlineData("Scout", "Builder", "Builder -> Scout -> Builder")]
    // One turn's correlation can be another's envelope id.
    [InlineData("repo", "Scout", "Scout -> Scout")]
    public void AnAgentWithoutAConversationCanBePartOfACircle(string builder, string scout, string cycle)
    {
        var refused = Assert.Throws<OrgBindingsValidationException>(
            () => Config(Bindings(new() { ["Builder"] = builder, ["Scout"] = scout })));
        Assert.Contains(cycle, refused.Message);
    }

    [Theory]
    [InlineData("__tool__")]
    [InlineData("__agent_processed__:Scout")]
    [InlineData("Builder:part")]
    public void AWorkspaceNameThatCanEqualAnotherLockIsRefused(string workspace)
    {
        var refused = Assert.Throws<OrgBindingsValidationException>(() => Config(Bindings(new() { ["Builder"] = workspace })));
        Assert.Contains("is not allowed", refused.Message);
    }

    [Fact]
    public void AnEngineChecksABindingThatNoFileWasReadFor()
    {
        var config = Config(Bindings(Shared)) with
        {
            AgentSandboxBindings = new Dictionary<string, AgentSandboxBindingEntry>
            {
                ["Builder"] = new("dev", "Reviewer"),
                ["Reviewer"] = new("dev", "Builder")
            }
        };
        var refused = Assert.Throws<OrgBindingsValidationException>(() => Engine(config));
        Assert.Contains("Builder -> Reviewer -> Builder", refused.Message);
    }

    [Fact]
    public async Task AnUpgradeWhoseLocksFormACircleIsRefused()
    {
        var (before, next) = (WithTools(), WithTools(("Builder", "Shell")));
        await using var engine = Engine(Bindings(new() { ["Builder"] = "repo", ["Reviewer"] = "Builder" }, "Reviewer"), bundle: before);

        var refused = Assert.Throws<OrgBindingsValidationException>(() => engine.HotSwapBundle(next));
        Assert.Contains("Builder -> Reviewer -> Builder", refused.Message);
        Assert.Same(before, engine.ActiveBundle);
    }

    [Fact]
    public async Task AnUpgradeIsRefusedWhenRunningTurnsCouldLockTheOtherWayRound()
    {
        // Builder's turns lock left, then right. After the upgrade, Reviewer's lock right, then left. Each bundle is fine alone.
        var bindings = Bindings(new() { ["Builder"] = "left", ["Reviewer"] = "right" }, "right", otherWorkspace: "left");
        var (old, next) = (WithTools(("Builder", "Shell")), WithTools(("Reviewer", "Other")));
        await using (Engine(bindings, bundle: next)) { }
        await using var engine = Engine(bindings, bundle: old);

        var refused = Assert.Throws<OrgBindingsValidationException>(() => engine.HotSwapBundle(next));
        Assert.Contains("left -> right -> left", refused.Message);
        Assert.Same(old, engine.ActiveBundle);
    }

    [Fact]
    public async Task AServerRefusesTheUpgradeBeforeItRegistersTheBundle()
    {
        await using var server = await StartServerAsync(
            Bindings(new() { ["Builder"] = "left", ["Reviewer"] = "right" }, "right", otherWorkspace: "left"));

        var deployed = await PostAsync(server, "deploy", WithTools(("Builder", "Shell")));
        Assert.True(deployed.Status == HttpStatusCode.OK, deployed.Body);
        var before = await server.Http.GetStringAsync(OrgPath);
        var refused = await PostAsync(server, "upgrade", WithTools(("Reviewer", "Other")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.Contains("in a circle", refused.Body);
        Assert.Equal(before, await server.Http.GetStringAsync(OrgPath));
    }

    [Fact]
    public async Task AServerChecksItsOwnBindingsBeforeItRegistersAnOrganizationThatUsesThem()
    {
        // The defaults form a circle for this organization. Its own bindings don't.
        await using var server = await StartServerAsync(Bindings(new() { ["Builder"] = "Reviewer", ["Reviewer"] = "Builder" }));

        var refused = await PostAsync(server, "deploy", Bundle);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.Contains("in a circle", refused.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync(OrgPath)).StatusCode);

        var deployed = await PostAsync(server, "deploy", Bundle, Bindings(Shared));
        Assert.True(deployed.Status == HttpStatusCode.OK, deployed.Body);
        var before = await server.Http.GetStringAsync(OrgPath);
        refused = await PostAsync(server, "upgrade", WithTools(("Builder", "Shell")), bindingsToml: "");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.Contains("in a circle", refused.Body);
        Assert.Equal(before, await server.Http.GetStringAsync(OrgPath));
    }

    private const string OrgPath = "/v1/orgs/shared";

    private sealed record Server(BuiltApplianceServer Built, HttpClient Http) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Built.App.StopAsync();
            await Built.DisposeAsync();
        }
    }

    private async Task<Server> StartServerAsync(string bindingsToml)
    {
        var bindings = Path.Combine(_root, "bindings.toml");
        await File.WriteAllTextAsync(bindings, bindingsToml);
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var built = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", RegistryDir = Path.Combine(_root, "registry"), BindingsPath = bindings, BindHost = "127.0.0.1", Port = port
        });
        await built.App.StartAsync();
        return new Server(built, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(Server server, string action, OrgBundle bundle, string? bindingsToml = null)
    {
        using var response = await server.Http.PostAsJsonAsync($"{OrgPath}/{action}", new { bundleJson = bundle.ToManifestJson(), bindingsToml });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("repo", "repo", "entity", "+Builder/k +repo/k -repo/k -Builder/k")]
    // The tool joins a workspace named after the agent, whose conversation lock the turn already holds.
    [InlineData(null, "Builder", "entity", "+Builder/k -Builder/k")]
    [InlineData("repo", "Builder", "entity", "+Builder/k +repo/k -repo/k -Builder/k")]
    [InlineData("repo", "other", "entity", "+Builder/k +repo/k +other/k -other/k -repo/k -Builder/k")]
    [InlineData("repo", "repo", "shared", "+Builder/k +repo/k +repo/default -repo/default -repo/k -Builder/k")]
    public async Task AnAgentsToolDoesNotWaitForALockItsTurnHolds(string? builder, string tool, string scope, string locks)
    {
        var agents = new Dictionary<string, string> { ["Reviewer"] = "repo" };
        if (builder is not null) agents["Builder"] = builder;
        var outputs = new List<string?>();
        await using var engine = Engine(Bindings(agents, tool, scope), CallShell(outputs));

        await Submit(engine, "Builder", "Build").WaitAsync(Limit);

        Assert.Contains("git version", Assert.Single(outputs));
        Assert.Equal(locks, string.Join(' ', _threads.Log));
    }

    [Fact]
    public async Task ASandboxToolDoesNotWaitForALockItsTurnHolds()
    {
        AgentSandboxFactory.Register("locks_each_command", context => new LocksEachCommandProvider(context));
        var outputs = new List<string?>();
        await using var engine = Engine(
            Bindings(Shared).Replace("\"local_dir\"", "\"locks_each_command\""), CallTool(outputs, "sandbox_exec", "command", "ls"));

        await Submit(engine, "Builder", "Build").WaitAsync(Limit);

        Assert.Contains("ran ls", Assert.Single(outputs));
        Assert.Equal("+Builder/k +repo/k -repo/k -Builder/k", string.Join(' ', _threads.Log));
    }

    /// <summary>Takes the workspace lock for each command, as Kubernetes sandboxes do to record their activity.</summary>
    private sealed class LocksEachCommandProvider(SandboxProviderContext context) : SandboxProviderBase(context)
    {
        public override string BackendName => "locks_each_command";
        public override string BackendDescription => BackendName;
        private protected override Task<SandboxAcquireResult> AcquireUnderGateAsync(
            string agentName, string threadKey, SandboxProfileEntry profile, CancellationToken ct)
        {
            var lease = BuildLease(agentName, threadKey, profile, "h", "s", null, 0, new Dictionary<string, string>());
            return Task.FromResult(new SandboxAcquireResult(new Sandbox(this, profile, lease), lease, true, false));
        }
        internal override Task DestroyBackendAsync(SandboxLeaseRef lease, bool purgeWorkspace, CancellationToken ct) => Task.CompletedTask;
        public override Task<int> ReapIdleAsync(TimeSpan idleTtl, bool snapshotOnIdle, CancellationToken ct = default) => Task.FromResult(0);

        private sealed class Sandbox(LocksEachCommandProvider provider, SandboxProfileEntry profile, SandboxLeaseRef lease)
            : ShellSandbox(provider, profile, [], lease, null)
        {
            public override async Task<SandboxExecResult> ExecAsync(SandboxExecRequest request, CancellationToken ct = default)
            {
                await using var ownership = await provider.LockOwnershipAsync(AgentName, ThreadKey, ct);
                return new SandboxExecResult(0, $"ran {request.Command}", "", 0);
            }
            public override Task<SandboxLeaseRef> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(CurrentLease);
        }
    }

    internal static Func<AgentCapabilityShell, Task> CallShell(List<string?> outputs) => CallTool(outputs, "Shell_run", "id", "k");

    /// <summary>Calls the tool from a thread with none of the turn's context, as a driver with its own callback loop does.</summary>
    private static Func<AgentCapabilityShell, Task> CallTool(List<string?> outputs, string name, string argument, string value) => async shell =>
    {
        Task<object?> call;
        using (ExecutionContext.SuppressFlow())
            call = Task.Run(async () => await shell.BoundTools.OfType<AIFunction>().Single(t => t.Name == name)
                .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { [argument] = value })));
        outputs.Add((await call)?.ToString());
    };

    internal static Task Submit(OrgFabricEngine engine, string target, string msgType, string envelopeId = "e1", string corr = "corr")
        => engine.SubmitExternalAsync(corr, "Client", target, msgType, new Dictionary<string, object?> { ["id"] = "k" }, envelopeId);

    /// <summary>The organization with exactly these agents allowed to call one tool each.</summary>
    internal static OrgBundle WithTools(params (string Agent, string Tool)[] tools)
    {
        var lines = Source.Split('\n').Where(line => line.Trim() != "tools Shell").SelectMany(line =>
        {
            var use = tools.FirstOrDefault(t => line.TrimStart().StartsWith($"agent {t.Agent}", StringComparison.Ordinal));
            return use.Tool is null ? [line] : new[] { line, $"    tools {use.Tool}" };
        });
        var source = string.Join('\n', lines);
        return Build(source);
    }

    private string Bindings(
        Dictionary<string, string> agents, string tool = "repo", string scope = "entity", string otherWorkspace = "repo", string store = "in_memory")
        => BindingsToml(_root, agents, tool, scope, otherWorkspace, store);

    internal static string BindingsToml(
        string root, Dictionary<string, string> agents, string tool = "repo", string scope = "entity", string otherWorkspace = "repo", string store = "in_memory")
    {
        root = root.Replace('\\', '/');
        return $"""
            [models.tiers.m]
            provider = "foundry"
            deployment = "m"
            [threads]
            backend = "{store}"
            path = "{root}/threads"
            [sandboxes]
            backend = "local_dir"
            root_dir = "{root}/sandboxes"
            trust_local_exec = true
            [sandboxes.profiles.dev]
            egress = "allow_all"
            {string.Join('\n', agents.Select(a => $"[agents.{a.Key}]\nsandbox_profile = \"dev\"\nsandbox_workspace = \"{a.Value}\""))}
            [tools.Shell]
            backend = "cli"
            command = "git"
            sandbox_profile = "dev"
            sandbox_workspace = "{tool}"
            sandbox_scope = "{scope}"
            subcommand.run = "--version"
            [tools.Other]
            backend = "cli"
            command = "git"
            sandbox_profile = "dev"
            sandbox_workspace = "{otherWorkspace}"
            subcommand.run = "--version"
            """;
    }

    private static OrgRuntimeConfig Config(string toml, OrgBundle? bundle = null)
        => OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(toml), (bundle ?? Bundle).Spec, null);

    internal static OrgBundle Bundle { get; } = Build(Source);

    private static OrgBundle Build(string source)
        => OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    private OrgFabricEngine Engine(string toml, OrgBundle? bundle = null) => Engine(Config(toml, bundle), bundle: bundle);

    private OrgFabricEngine Engine(string toml, Func<AgentCapabilityShell, Task> during) => Engine(toml, during, _threads);

    private static OrgFabricEngine Engine(string toml, Func<AgentCapabilityShell, Task> during, IAgentThreadStore? threads)
        => CreateEngine(Config(toml), Bundle, during, threads);

    private OrgFabricEngine Engine(OrgRuntimeConfig config, OrgBundle? bundle = null)
        => CreateEngine(config, bundle ?? Bundle, _ => Task.CompletedTask, _threads);

    /// <param name="during">Runs as the agents' model run.</param>
    internal static OrgFabricEngine CreateEngine(
        OrgRuntimeConfig config, OrgBundle bundle, Func<AgentCapabilityShell, Task> during, IAgentThreadStore? threads)
    {
        var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler(), threadStore: threads) { OnErrorLog = _ => { } };
        foreach (var agent in bundle.Spec.Agents)
            engine.RegisterExternalAgent(agent.Name, shell => new ChatClientAgent(new Client(() => during(shell)), name: shell.AgentName));
        return engine;
    }

    private sealed class Client(Func<Task> during) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await during();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Its locks are not reentrant, as when each one opens its own database session.</summary>
    private sealed class RecordingThreadStore : IAgentThreadStore
    {
        private readonly InMemoryAgentThreadStore _inner = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
        public ConcurrentQueue<string> Log { get; } = new();
        public string BackendDescription => "recording";
        public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.LoadAsync(agentName, threadKey, ct);
        public Task SaveAsync(string agentName, string threadKey, JsonElement session, CancellationToken ct = default) => _inner.SaveAsync(agentName, threadKey, session, ct);
        public IReadOnlyList<string> ListThreadKeys(string agentName) => _inner.ListThreadKeys(agentName);
        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.DeleteAsync(agentName, threadKey, ct);

        public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
        {
            var name = $"{agentName}/{threadKey}";
            var gate = _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(3), ct)) throw new TimeoutException($"deadlock on {name}");
            Log.Enqueue($"+{name}");
            return new Releaser(() => { Log.Enqueue($"-{name}"); gate.Release(); });
        }

        private sealed class Releaser(Action release) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
        }
    }
}
