using System.Net;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.GitHubCopilot;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.OpenRouter;
using AutoOrg.Runtime.Vertex;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Tests;

/// <summary>Which model failures are retried, by whom, and what a redelivered agent message does after one.</summary>
public sealed class ModelFailureTests : IDisposable
{
    private const string Source = """
        org FailureOrg version "1.0.0"
          msg Ask(id: Id, body: Str)
          msg Question(id: Id, body: Str)
          msg Answer(id: Id, text: Str, score: Int)

          readonly tool Lookup { find(id: Id) -> Str }
          role Lead sla 1h timeout expire

          actor Desk[id: Id] {
            state { asked: Int = 0 }
            on a: Ask from Client {
              asked = asked + 1
              emit Question(a.id, a.body) -> Helper
            }
          }

          actor Inbox[id: Id] {
            state { answers: Int = 0 text: Str = "" score: Int = 0 }
            on a: Answer from Helper {
              answers = answers + 1
              text = a.text
              score = a.score
            }
          }

          agent Helper[id] {
            model "worker" turns 4
            tools Lookup
            receives Question
            emits Answer -> Inbox
            escalates Lead
            "Answer the question."
          }
        """;

    static ModelFailureTests()
    {
        // The stub ignores the signature, but the AWS SDK won't send a request without one.
        foreach (var name in new[] { "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY" })
            if (Environment.GetEnvironmentVariable(name) is null) Environment.SetEnvironmentVariable(name, "stub");
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("aorg-model-failures-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    public static TheoryData<string, string, int> Providers => new()
    {
        { "foundry", "chat_completions", 3 },
        { "foundry", "responses", 3 },
        { "openrouter", "chat_completions", 3 },
        { "github_copilot", "chat_completions", 3 },
        { "github_copilot", "responses", 3 },
        { "vertex", "generate_content", 3 },
        { "bedrock", "converse", 2 }
    };

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RateLimit_IsRetriedInTheTurn_AndThenLeftToTheBatch(string provider, string protocol, int retries)
    {
        using var server = new ModelServer(429);
        await using var engine = ProviderEngine(provider, protocol, server.Url);

        await Assert.ThrowsAnyAsync<Exception>(() => AskAsync(engine));

        Assert.Equal(retries, Count(engine, "MODEL_RATE_LIMIT_RETRY"));
        Assert.Equal(retries + 1, server.Calls);
        Assert.Contains(engine.FlightLog, e => e.EventKind == "MODEL_RATE_LIMIT_RETRY" && e.Detail.StartsWith("HTTP 429", StringComparison.Ordinal)
            && e.Detail.EndsWith($"(attempt {retries}/{retries})", StringComparison.Ordinal));
        Assert.Single(await PendingAsync(engine));
        Assert.Empty(engine.Escalations);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task BadRequest_EscalatesAtOnce(string provider, string protocol, int _)
    {
        using var server = new ModelServer(400);
        await using var engine = ProviderEngine(provider, protocol, server.Url);

        await AskAsync(engine);

        Assert.Equal(1, server.Calls);
        Assert.Equal(0, Count(engine, "MODEL_RATE_LIMIT_RETRY"));
        Assert.Empty(await PendingAsync(engine));
        Assert.StartsWith("Lead:c1:ModelError:", Assert.Single(engine.Escalations));
    }

    [Fact]
    public async Task RetriedCalls_DontUseTheAgentsTurns()
    {
        var find = Call("Lookup_find", ("id", "A"));
        var model = new ScriptedModel(Limit(), Limit(), find, find, Answer("first"), Limit(), Say("done"));
        await using var engine = ScriptedEngine(model);

        await AskAsync(engine);

        Assert.Equal("first", engine.GetActorState("Inbox", "A")!["text"]);
        Assert.Equal(3, Count(engine, "MODEL_RATE_LIMIT_RETRY"));
        Assert.Empty(engine.Escalations);
    }

    [Fact]
    public async Task ThreadSummaries_AreRetriedToo()
    {
        var model = new ScriptedModel(Answer("first"), Say("done"), Limit(), Say("the summary"), Answer("second"), Say("done"));
        await using var engine = ScriptedEngine(model, """
            [threads.compaction]
            strategy = "summarize"
            trigger_tokens = 1
            keep_last_turns = 1
            summarizer_tier = "worker"
            """);

        await AskAsync(engine);
        await AskAsync(engine, "ask-2");

        Assert.Equal(1, Count(engine, "MODEL_RATE_LIMIT_RETRY"));
        Assert.Equal("second", engine.GetActorState("Inbox", "A")!["text"]);
        Assert.Empty(engine.Escalations);
    }

    [Fact]
    public async Task Bedrock_ServerErrorsAreRetriedInTheTurnButNotByTheBatch()
    {
        using var server = new ModelServer(500);
        await using var engine = ProviderEngine("bedrock", "converse", server.Url);

        await AskAsync(engine);

        Assert.Equal(3, server.Calls);
        Assert.Equal(2, Count(engine, "MODEL_RATE_LIMIT_RETRY"));
        Assert.Single(engine.Escalations);
        Assert.Empty(await PendingAsync(engine));
    }

    [Fact]
    public async Task FailureAfterASandboxCall_EscalatesInsteadOfRunningTheTurnAgain()
    {
        var model = new ScriptedModel(Call("sandbox_list_files"), Fail());
        await using var engine = ScriptedEngine(model, $"""
            [sandboxes]
            backend = "local_dir"
            root_dir = '{Path.Combine(_dir, "sandboxes")}'

            [sandboxes.profiles.dev]
            egress = "deny_all"

            [agents.Helper]
            sandbox_profile = "dev"
            """);

        await AskAsync(engine);

        Assert.Equal("Lead:c1:ModelError:HttpRequestException", Assert.Single(engine.Escalations));
        Assert.Contains(engine.FlightLog, e => e.EventKind == "AGENT_ERROR" && e.Detail.Contains("toolCalls=1", StringComparison.Ordinal));
        Assert.Empty(await PendingAsync(engine));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedeliveryAfterAFailedDelivery_SendsTheSameMessagesWithoutRunningTheTurnAgain(bool modelFails)
    {
        var model = new ScriptedModel(Answer("first"), modelFails ? Fail() : Say("done"), Answer("second"), Say("done"));
        var actors = new FlakyActorStore("Inbox");
        await using (var engine = ScriptedEngine(model, JsonThreads(), actors))
        {
            await Assert.ThrowsAsync<IOException>(() => AskAsync(engine));
            Assert.Single(await PendingAsync(engine));
        }

        // The retry may well run in another process.
        await using var restarted = ScriptedEngine(model, JsonThreads(), actors);
        await restarted.RecoverPendingOutboxesAsync();

        Assert.Equal(2, model.Calls);
        Assert.Empty(await PendingAsync(restarted));
        var inbox = restarted.GetActorState("Inbox", "A")!;
        Assert.Equal((1, "first", 7), (inbox["answers"], inbox["text"], inbox["score"]));
        Assert.Contains(restarted.FlightLog, e => e.EventKind == "AGENT_DUPLICATE_IGNORED" && e.Detail.EndsWith("replayed=1", StringComparison.Ordinal));
        Assert.Empty(restarted.Escalations);
    }

    [Fact]
    public async Task RedeliveryAfterACap_SendsTheSameMessagesWithoutRunningTheTurnAgain()
    {
        var model = new ScriptedModel(Answer("first"), Call("Lookup_find", ("id", "A")), Call("Lookup_find", ("id", "A")), Call("Lookup_find", ("id", "A")));
        await using var engine = ScriptedEngine(model, actors: new FlakyActorStore("Inbox"));

        await Assert.ThrowsAsync<IOException>(() => AskAsync(engine));
        await engine.RecoverPendingOutboxesAsync();

        Assert.Equal(4, model.Calls);
        Assert.Equal("first", engine.GetActorState("Inbox", "A")!["text"]);
        Assert.Single(engine.Escalations);
    }

    [Fact]
    public async Task RedeliveryIsNotStoppedByTheStepTheTurnItselfUsed()
    {
        var model = new ScriptedModel(Answer("first"), Say("done"));
        await using var engine = ScriptedEngine(model, actors: new FlakyActorStore("Inbox"));
        engine.MaxAgentStepsPerCorrelation = 1;

        await Assert.ThrowsAsync<IOException>(() => AskAsync(engine));
        await engine.RecoverPendingOutboxesAsync();

        Assert.Equal("first", engine.GetActorState("Inbox", "A")!["text"]);
        Assert.Empty(engine.Escalations);
    }

    /// <summary>Stores that write the conversation and the processed list separately can stop in between.</summary>
    [Fact]
    public async Task CrashBetweenTheConversationAndTheProcessedList_KeepsTheTurn()
    {
        var model = new ScriptedModel(Answer("first"), Say("done"), Say("next"));
        var threads = new CrashingThreadStore(1);
        await using var engine = ScriptedEngine(model, threads: threads);

        await Assert.ThrowsAsync<IOException>(() => AskAsync(engine));
        Assert.Null(engine.GetActorState("Inbox", "A"));
        // The error looks temporary, but repeating the turn can cost tokens, so it doesn't get the long retry window.
        Assert.Equal(1, Assert.Single(await PendingAsync(engine)).LimitedAttempts);
        await engine.RecoverPendingOutboxesAsync();

        Assert.Equal(2, model.Calls);
        Assert.Equal("first", engine.GetActorState("Inbox", "A")!["text"]);

        // The next turn continues a conversation that has the first exchange exactly once.
        await AskAsync(engine, "ask-2", "again");
        Assert.Equal(1, model.LastRequest.Count(m => m.Role == ChatRole.User && m.Text.Contains("help", StringComparison.Ordinal)));

        // Neither message runs again, although the second turn replaced the conversation the first was found in.
        var calls = model.Calls;
        await engine.DispatchInternalOutboxEmitAsync("c1", "Desk", "Helper", "Question", Question(), model.FirstEnvelopeId(engine));
        Assert.Equal(calls, model.Calls);
    }

    [Fact]
    public async Task TwoCrashesInARow_KeepBothTurns()
    {
        var model = new ScriptedModel(Answer("first"), Say("done"), Answer("second"), Say("done"));
        // The second write lists the first turn again, before the second turn replaces the conversation.
        await using var engine = ScriptedEngine(model, threads: new CrashingThreadStore(1, 3));

        await Assert.ThrowsAsync<IOException>(() => AskAsync(engine));
        await Assert.ThrowsAsync<IOException>(() => AskAsync(engine, "ask-2"));
        await engine.RecoverPendingOutboxesAsync();

        Assert.Equal(4, model.Calls);
        Assert.Equal(2, engine.GetActorState("Inbox", "A")!["answers"]);
        Assert.Empty(await PendingAsync(engine));
    }

    [Fact]
    public async Task EnvelopeIdsSavedWithoutMessages_AreStillDuplicates()
    {
        var threads = new InMemoryAgentThreadStore();
        await threads.SaveAsync("__agent_processed__:Helper", "A", JsonSerializer.SerializeToElement(new[] { "old" }));
        var model = new ScriptedModel();
        await using var engine = ScriptedEngine(model, threads: threads);

        await engine.SubmitExternalAsync("c1", "Desk", "Helper", "Question", Question(), "old");

        Assert.Equal(0, model.Calls);
        Assert.Equal(1, Count(engine, "AGENT_DUPLICATE_IGNORED"));
    }

    /// <summary>The progress before the agent is lost, so the next attempt starts at the payment again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchThatIsGivenUp_EscalatesOnlyIfTheAgentFailedLast(bool paymentIsRefused)
    {
        const string source = """
            org PayingOrg version "1.0.0"
              msg Ask(id: Id)
              msg Question(id: Id)
              irreversible tool Bank { pay(id: Id) -> Str }
              role Lead sla 1h timeout expire
              actor Desk[id: Id] {
                state { asked: Int = 0 }
                on a: Ask from Client {
                  asked = asked + 1
                  call Bank.pay(a.id)
                  emit Question(a.id) -> Helper
                }
              }
              agent Helper[id] {
                model "worker" turns 4
                receives Question
                escalates Lead
                "Answer the question."
              }
            """;
        var bank = new BankTool();
        var config = Config("""
            [models.tiers.worker]
            provider = "openrouter"
            deployment = "scripted"
            """);
        await using var engine = new OrgFabricEngine(Bundle(source), ProofPolicy.UnsafeUnverified, config, [bank], new AutoRespondRoleTaskHandler(),
            actorStateStore: new StoreWithoutCheckpoints(), modelDrivers: [new ScriptedDriver(new ScriptedModel(Fail()))])
            { OnErrorLog = _ => { }, OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) };
        await Assert.ThrowsAnyAsync<Exception>(() => engine.SubmitExternalAsync("c1", "Client", "Desk", "Ask", new() { ["id"] = "A" }, "ask"));

        if (paymentIsRefused) bank.Refuses = true;
        else engine.OutboxRetry = engine.OutboxRetry with { Window = TimeSpan.Zero };
        await engine.RecoverPendingOutboxesAsync(isolateFailures: true);

        Assert.Single(await engine.ListDeadOutboxBatchesAsync());
        Assert.Equal(paymentIsRefused ? [] : ["Lead:c1:ModelError:OutboxRetryWindowException"], engine.Escalations);
    }

    /// <summary>Its first run may have called tools, although nothing about it could be saved.</summary>
    [Fact]
    public async Task ATurnThatWaitedForItsConversation_IsNotRepeatedAfterTheRetryWindow()
    {
        var model = new ScriptedModel(Limit(), Limit(), Limit(), Limit(), Answer("late"), Say("done"));
        var threads = new CrashingThreadStore();
        await using var engine = ScriptedEngine(model, threads: threads);
        await Assert.ThrowsAnyAsync<Exception>(() => AskAsync(engine));
        var calls = model.Calls;

        threads.OnLock = () => engine.OutboxRetry = engine.OutboxRetry with { Window = TimeSpan.Zero };
        await engine.RecoverPendingOutboxesAsync(isolateFailures: true);
        Assert.Equal(calls, model.Calls);
        Assert.True(Assert.Single(await engine.ListDeadOutboxBatchesAsync()).NeedsConfirmation);
    }

    private sealed class StoreWithoutCheckpoints() : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        public override Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
            => throw new IOException("store down");
    }

    private sealed class BankTool : IOrgToolAdapter
    {
        public string ToolName => "Bank";
        public bool Refuses { get; set; }
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => Refuses ? throw new HttpRequestException("refused", null, HttpStatusCode.BadRequest) : Task.FromResult<object?>("ok");
    }

    [Fact]
    public async Task HotSwapToAModelWithoutABinding_DoesNotFailAMessageTheAgentAlreadyHandled()
    {
        var model = new ScriptedModel(Answer("first"), Say("done"));
        await using var engine = ScriptedEngine(model);
        await engine.SubmitExternalAsync("c1", "Desk", "Helper", "Question", Question(), "before");

        engine.HotSwapBundle(Bundle(Source.Replace("model \"worker\"", "model \"unbound\"", StringComparison.Ordinal)));
        await engine.SubmitExternalAsync("c1", "Desk", "Helper", "Question", Question(), "before");

        Assert.Equal(1, Count(engine, "AGENT_DUPLICATE_IGNORED"));
        Assert.Equal(1, engine.GetActorState("Inbox", "A")!["answers"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.SubmitExternalAsync("c1", "Desk", "Helper", "Question", Question(), "after"));
    }

    private static Dictionary<string, object?> Question() => new() { ["id"] = "A", ["body"] = "help" };

    private static Task AskAsync(OrgFabricEngine engine, string envelopeId = "ask-1", string body = "help")
        => engine.SubmitExternalAsync("c1", "Client", "Desk", "Ask", new Dictionary<string, object?> { ["id"] = "A", ["body"] = body }, envelopeId);

    private static int Count(OrgFabricEngine engine, string kind) => engine.FlightLog.Count(e => e.EventKind == kind);

    private static async Task<List<ActorDeliveryBatch>> PendingAsync(OrgFabricEngine engine)
        => (await engine.ActorStore.LoadAllAsync(AorgParser.Parse(Source).Actors.ToDictionary(a => a.Name, StringComparer.Ordinal)))
            .SelectMany(e => e.PendingBatches).ToList();

    private static OrgBundle Bundle(string source) => OrgBundle.Build(AorgParser.Parse(source), source);

    private OrgFabricEngine ProviderEngine(string provider, string protocol, string url)
    {
        var config = Config($"""
            [models.tiers.worker]
            provider = "{provider}"
            protocol = "{protocol}"
            deployment = "stub-model"

            [{provider}]
            {(provider == "bedrock"
                ? $"region = \"us-east-1\"\nmax_retries = 2\nendpoint_url = \"{url}\""
                : $"api_key = \"test-key\"\nendpoint = \"{url}\"")}
            """);
        IOrgModelDriver driver = provider switch
        {
            "foundry" => new FoundryChatDriver(config),
            "openrouter" => new OpenRouterChatDriver(config),
            "github_copilot" => new GitHubCopilotChatDriver(config),
            "vertex" => new VertexChatDriver(config),
            _ => new BedrockChatDriver(config)
        };
        return Engine(config, driver);
    }

    private OrgFabricEngine ScriptedEngine(ScriptedModel model, string bindings = "", IActorStateStore? actors = null, IAgentThreadStore? threads = null)
        => Engine(Config("""
            [models.tiers.worker]
            provider = "openrouter"
            deployment = "scripted"

            """ + bindings), new ScriptedDriver(model), actors, threads);

    private static OrgFabricEngine Engine(OrgRuntimeConfig config, IOrgModelDriver driver, IActorStateStore? actors = null, IAgentThreadStore? threads = null)
        => new(Bundle(Source), ProofPolicy.UnsafeUnverified, config, [new LookupTool()], new AutoRespondRoleTaskHandler(),
            actorStateStore: actors, timeProvider: new FastTime(), modelDrivers: [driver], threadStore: threads) { OnErrorLog = _ => { }, OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) };

    private OrgRuntimeConfig Config(string toml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.toml");
        File.WriteAllText(path, toml);
        return OrgRuntimeConfig.FromBindingsFile(path, AorgParser.Parse(Source));
    }

    private string JsonThreads() => $"""
        [threads]
        backend = "json_dir"
        path = '{Path.Combine(_dir, "threads")}'
        """;

    private static Func<ChatResponse> Say(string text) => () => new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
    private static Func<ChatResponse> Limit() => () => throw new HttpRequestException("slow down", null, HttpStatusCode.TooManyRequests);
    private static Func<ChatResponse> Fail() => () => throw new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway);
    private static Func<ChatResponse> Answer(string text) => Call("emit_Answer_to_Inbox", ("id", "A"), ("text", text), ("score", 7));
    private static Func<ChatResponse> Call(string tool, params (string Name, object? Value)[] args)
        => () => new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args.ToDictionary(a => a.Name, a => a.Value))]));

    /// <summary>Plays one answer per call, across every engine that uses it.</summary>
    private sealed class ScriptedModel(params Func<ChatResponse>[] script) : IChatClient
    {
        public int Calls { get; private set; }
        public List<ChatMessage> LastRequest { get; private set; } = [];

        public string FirstEnvelopeId(OrgFabricEngine engine)
            => engine.FlightLog.First(e => e.EventKind == "AGENT_DUPLICATE_IGNORED").Detail.Split(' ')[0]["env=".Length..];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastRequest = messages.ToList();
            return Task.FromResult(script[Calls++]());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedDriver(ScriptedModel model) : IOrgModelDriver
    {
        public string Name => "openrouter";
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => model;
        public bool HandlesJudge(DecisionTierBinding tier) => false;
        public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request) => Task.FromResult(new PreparedModelAgent
        {
            Agent = new ChatClientAgent(request.Wrap(model), instructions: request.Instructions, name: request.Agent.Name, tools: request.Tools)
        });
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LookupTool : IOrgToolAdapter
    {
        public string ToolName => "Lookup";
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => Task.FromResult<object?>("found");
    }

    /// <summary>The first turn of <paramref name="actor"/> can't be opened.</summary>
    private sealed class FlakyActorStore(string actor) : ForwardingActorStateStore(new InMemoryActorStateStore())
    {
        private bool _failed;

        public override Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
        {
            if (_failed || actorName != actor) return base.OpenTurnAsync(actorName, key, ct);
            _failed = true;
            throw new IOException("The store is unavailable.");
        }
    }

    /// <summary>Loses the given writes of the processed list, counted from 1. Conversations are written.</summary>
    private sealed class CrashingThreadStore(params int[] lost) : IAgentThreadStore
    {
        private readonly InMemoryAgentThreadStore _inner = new();
        private int _writes;

        public Action? OnLock { get; set; }
        public string BackendDescription => "crashing";
        public Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
        {
            OnLock?.Invoke();
            return ((IAgentThreadStore)_inner).AcquireDistributedLockAsync(agentName, threadKey, ct);
        }
        public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.LoadAsync(agentName, threadKey, ct);
        public IReadOnlyList<string> ListThreadKeys(string agentName) => _inner.ListThreadKeys(agentName);
        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.DeleteAsync(agentName, threadKey, ct);

        public Task SaveAsync(string agentName, string threadKey, JsonElement serializedSession, CancellationToken ct = default)
        {
            if (agentName.StartsWith("__agent_processed__:", StringComparison.Ordinal) && lost.Contains(++_writes))
                throw new IOException("The process stopped.");
            return _inner.SaveAsync(agentName, threadKey, serializedSession, ct);
        }
    }

    /// <summary>Runs timers a thousand times faster, so retry delays don't slow the tests down.</summary>
    private sealed class FastTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, dueTime > TimeSpan.Zero ? dueTime / 1000 : dueTime, period);
    }

    /// <summary>A model endpoint that answers every call with one HTTP status.</summary>
    private sealed class ModelServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _calls;

        public ModelServer(int status)
        {
            Url = $"http://127.0.0.1:{GetFreePort()}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                    Interlocked.Increment(ref _calls);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                        $$$"""{"message":"stub","error":{"code":{{{status}}},"message":"stub","status":"STUB"}}"""));
                    context.Response.Close();
                }
            });
        }

        public string Url { get; }
        public int Calls => Volatile.Read(ref _calls);

        public void Dispose() => _listener.Close();
    }
}
