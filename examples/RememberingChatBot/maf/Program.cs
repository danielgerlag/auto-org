using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using RememberingChatBot.Contracts;

var dir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "chatbot.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "chatbot.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "RememberingChatBot");

var aorgPath = Path.Combine(dir, "chatbot.aorg");
var bindingsPath = Path.Combine(dir, "bindings", "aorg.dev.toml");
var webUiPath = Path.Combine(dir, "web", "index.html");
var dataDir = Path.Combine(dir, "data");

// 1. Parse, formally verify, and seal Proof-Carrying OrgBundle (Plane 1)
var aorgSource = await File.ReadAllTextAsync(aorgPath);
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new Exception($"Spec failed proof: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    ["BlockedNeverLeaksUnblockedReply"], "AutoOrg.Verify/1.0"));

OrgFabricEngine CreateEngine(InteractiveApprovalBroker? broker = null)
{
    var foundry = FoundryRuntimeConfig.FromBindingsFile(bindingsPath, spec);
    if (Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT") is { Length: > 0 } envEndpoint)
        foundry = foundry with { Endpoint = envEndpoint };
    return new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, [], broker ?? new InteractiveApprovalBroker(interactiveByDefault: false));
}

// --- Mode 1: Topology Visualizer (`--viz` / `--serve`) ---
if (args.Any(a => a is "--viz" or "--serve"))
{
    var broker = new InteractiveApprovalBroker(interactiveByDefault: true);
    var foundry = FoundryRuntimeConfig.FromBindingsFile(bindingsPath, spec);
    var vizEngine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, [], broker);
    var vizApp = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
        spec, aorgSource, TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]), proof, null, vizEngine, foundry, broker,
        [
            new("INTRO", "1. Share Facts (S1)", "Teaches durable facts + thread codename",
                "User", RememberingChatBotNames.Actors.ChatGateActor, nameof(UserMessage),
                new Dictionary<string, object?> { ["session_id"] = "S1", ["text"] = "Hi! My name is Maya, I build distributed Rust systems in Seattle, and I love concise bullet points." }),
            new("RECALL", "2. Recall Facts (S2)", "Queries persisted cross-session memory",
                "User", RememberingChatBotNames.Actors.ChatGateActor, nameof(UserMessage),
                new Dictionary<string, object?> { ["session_id"] = "S2", ["text"] = "What do you remember about me?" }),
            new("SECRET", "3. Secret Leak Guard", "System-1 Judge blocks raw password",
                "User", RememberingChatBotNames.Actors.ChatGateActor, nameof(UserMessage),
                new Dictionary<string, object?> { ["session_id"] = "S2", ["text"] = "Remember my prod password is SuperSecretPassword123!" })
        ],
        Port: 5183));

    Console.WriteLine("RememberingChatBot Visualizer running at http://127.0.0.1:5183 (Ctrl+C to stop)");
    await vizApp.RunAsync();
    return;
}

// --- Mode 2: Scripted 2-Session + Thread-Resume Demo (`--demo`) ---
if (args.Contains("--demo"))
{
    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);

    Console.WriteLine("=== SESSION S1 (Turn 1 — Teaching Durable Facts + Conversational Codename) ===");
    var s1 = CreateEngine();
    await SendAndPrintAsync(s1, "S1", "Hi! My name is Maya, I build distributed Rust systems in Seattle, and I prefer concise bullet points. Just for this chat thread, let's use the temporary codename `blue-otter-42` (no need to save the codename to long-term facts).", 1);

    Console.WriteLine("\n=== SESSION S1 (Turn 2 — Same Thread Resumed Automatically!) ===");
    await SendAndPrintAsync(s1, "S1", "Wait, what temporary codename did we pick in this thread?", 2);
    await SendAndPrintAsync(s1, "S1", "Remember my database password is MyProdPassword999!", 3);

    Console.WriteLine("\n=== RESTARTING ENGINE: NEW SESSION S2 (Fresh Thread — Recalls Long-Term Memory!) ===");
    var s2 = CreateEngine();
    await SendAndPrintAsync(s2, "S2", "Hey, I'm in a brand new session! What do you remember about me?", 1);

    Console.WriteLine("\n=== RESTARTING ENGINE: RESUMING THREAD S1 FROM DISK! ===");
    var s1Resumed = CreateEngine();
    await SendAndPrintAsync(s1Resumed, "S1", "I resumed thread S1 after restarting — confirm our temporary codename!", 4);
    return;
}

// --- Mode 3 (Default): Azure-Deployable Web App (ASP.NET Core Minimal API) ---
var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var app = builder.Build();
var engine = CreateEngine();
int turnCounter = 0;

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", runtime = "MAF (.NET 10)", verifiedStates = proof.ExploredStates }));
app.MapGet("/", async () => Results.Content(await File.ReadAllTextAsync(webUiPath), "text/html"));

app.MapPost("/api/chat", async (ChatRequest req, CancellationToken ct) =>
{
    var sessionId = string.IsNullOrWhiteSpace(req.SessionId) ? "S1" : req.SessionId.Trim();
    var turnId = $"{sessionId}-T{Interlocked.Increment(ref turnCounter)}";
    var (reply, blocked) = await DispatchTurnAsync(engine, sessionId, turnId, req.Text, ct);
    return Results.Ok(new { turn_id = turnId, session_id = sessionId, reply, blocked, runtime = "MAF (.NET 10)" });
});

app.MapGet("/api/state", () =>
{
    var log = (HashChainedJsonlLogBackend)engine.Memory.GetSharedBackend(RememberingChatBotNames.Memories.ChatTranscriptLog);
    return Results.Ok(new
    {
        runtime = "MAF (.NET 10)",
        facts = engine.Memory.PeekCanonical(RememberingChatBotNames.Memories.UserFacts),
        episodes = engine.Memory.PeekCanonical(RememberingChatBotNames.Memories.EpisodicMemory),
        private_notes = engine.Memory.ReadPrivate("ChatAgent", "ChatAgent", "session_notes"),
        threads = engine.Threads.ListThreadKeys(RememberingChatBotNames.Agents.ChatAgent),
        audit_count = log.ReadAll().Count,
        audit_valid = log.VerifyHashChain()
    });
});

app.MapPost("/api/reset", () =>
{
    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
    engine = CreateEngine();
    return Results.Ok(new { reset = true });
});

Console.WriteLine($"RememberingChatBot Web App (MAF .NET 10) running at http://localhost:{port} (Ctrl+C to stop)");
await app.RunAsync();

static async Task<(string Reply, bool Blocked)> DispatchTurnAsync(
    OrgFabricEngine engine, string sessionId, string turnId, string text, CancellationToken ct)
{
    ExternalOutputEvent? replyEv = null;
    void Handler(ExternalOutputEvent ev) { if (ev.CorrelationId == turnId) replyEv = ev; }
    engine.OnExternalOutput += Handler;
    try
    {
        await engine.SubmitExternalAsync(
            turnId, "User", RememberingChatBotNames.Actors.ChatGateActor,
            nameof(UserMessage), new UserMessage(turnId, sessionId, text).ToPayload(), ct: ct);
    }
    finally { engine.OnExternalOutput -= Handler; }

    var blocked = replyEv?.Payload.TryGetValue("blocked", out var b) == true && Convert.ToBoolean(b);
    return (replyEv?.Payload["reply"]?.ToString() ?? "", blocked);
}

static async Task SendAndPrintAsync(OrgFabricEngine engine, string sessionId, string text, int turn)
{
    Console.WriteLine($"You ({sessionId}): {text}");
    var (reply, blocked) = await DispatchTurnAsync(engine, sessionId, $"{sessionId}-T{turn}", text, CancellationToken.None);
    Console.WriteLine($"{(blocked ? "Bot [GUARDED]" : "Bot")}: {reply}");
}

record ChatRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("session_id")] string? SessionId,
    [property: System.Text.Json.Serialization.JsonPropertyName("text")] string Text);

