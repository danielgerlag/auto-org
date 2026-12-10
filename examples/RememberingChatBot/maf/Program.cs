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
var dataDir = Path.Combine(dir, "data");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

// 1. Parse, formally verify, and seal Proof-Carrying OrgBundle (Plane 1)
var aorgSource = await File.ReadAllTextAsync(aorgPath, cts.Token);
var spec = AorgParser.Parse(aorgSource);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new Exception($"Spec failed proof: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    ["BlockedNeverLeaksUnblockedReply"], "AutoOrg.Verify/1.0"));

OrgFabricEngine CreateSessionEngine(InteractiveApprovalBroker? broker = null)
{
    var foundry = FoundryRuntimeConfig.FromBindingsFile(bindingsPath, spec);
    return new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, [], broker ?? new InteractiveApprovalBroker(interactiveByDefault: false));
}

// --- Mode 1: Interactive Browser Visualizer (`--serve`) ---
if (args.Any(a => a is "--serve" or "--ui"))
{
    var broker = new InteractiveApprovalBroker(interactiveByDefault: true);
    var foundry = FoundryRuntimeConfig.FromBindingsFile(bindingsPath, spec);
    var vizEngine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, foundry, [], broker);
    var app = AutoOrgVisualizerHost.BuildApp(new VisualizerOptions(
        spec, aorgSource, TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]), proof, null, vizEngine, foundry, broker,
        [
            new("INTRO", "1. Share Facts (Session 1)", "Teaches the bot your name, stack & style (persisted to JSON KV + Foundry vectors)",
                "User", RememberingChatBotNames.Actors.ChatGateActor, nameof(UserMessage),
                new Dictionary<string, object?> { ["session_id"] = "S1", ["text"] = "Hi! My name is Maya, I build distributed Rust systems in Seattle, and I love concise bullet points." }),
            new("RECALL", "2. Recall Facts (Session 2)", "Queries persisted cross-session UserFacts & EpisodicMemory",
                "User", RememberingChatBotNames.Actors.ChatGateActor, nameof(UserMessage),
                new Dictionary<string, object?> { ["session_id"] = "S2", ["text"] = "What do you remember about me and how should you format replies?" }),
            new("SECRET", "3. Secret Leak Guard", "System-1 Judge blocks raw API key before it reaches memory or LLM!",
                "User", RememberingChatBotNames.Actors.ChatGateActor, nameof(UserMessage),
                new Dictionary<string, object?> { ["session_id"] = "S2", ["text"] = "Remember my prod password is SuperSecretPassword123! and sk-live-9988776655" })
        ],
        Port: 5183));

    using var reg = cts.Token.Register(() => app.Lifetime.StopApplication());
    Console.WriteLine("RememberingChatBot Visualizer running at http://127.0.0.1:5183 (Ctrl+C to stop)");
    await app.RunAsync();
    return;
}

// --- Mode 2: Scripted 2-Session + Thread-Resume Proof Demo (`--demo`) ---
if (args.Contains("--demo"))
{
    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);

    Console.WriteLine("=== SESSION S1 (Turn 1 — Teaching Durable Facts + Conversational Codename) ===");
    var s1 = CreateSessionEngine();
    await SendAndPrintAsync(s1, "S1", "Hi! My name is Maya, I build distributed Rust systems in Seattle, and I prefer concise bullet points. Just for this chat thread, let's use the temporary codename `blue-otter-42` (no need to save the codename to long-term facts).", cts.Token, 1);

    Console.WriteLine("\n=== SESSION S1 (Turn 2 — Same Thread Resumed Automatically!) ===");
    await SendAndPrintAsync(s1, "S1", "Wait, what temporary codename did we pick in this thread?", cts.Token, 2);
    await SendAndPrintAsync(s1, "S1", "Remember my database password is MyProdPassword999!", cts.Token, 3);

    Console.WriteLine("\n=== RESTARTING ENGINE: NEW SESSION S2 (Fresh Thread — Recalls Long-Term Memory!) ===");
    var s2 = CreateSessionEngine();
    await SendAndPrintAsync(s2, "S2", "Hey, I'm in a brand new session! What do you remember about me?", cts.Token, 1);

    Console.WriteLine("\n=== RESTARTING ENGINE: RESUMING THREAD S1 FROM DISK! ===");
    var s1Resumed = CreateSessionEngine();
    await SendAndPrintAsync(s1Resumed, "S1", "I resumed thread S1 after restarting — confirm our temporary codename!", cts.Token, 4);

    PrintStoredMemories(s1Resumed);
    return;
}

// --- Mode 3: Default Interactive Cross-Session Chat App ---
var sessionId = $"S-{DateTimeOffset.UtcNow:HHmmss}";
var engine = CreateSessionEngine();

Console.WriteLine("==========================================================================");
Console.WriteLine($"  RememberingChatBot (auto-org v1) | Active Thread: {sessionId}");
Console.WriteLine($"  Verified ({proof.ExploredStates} states) | Persistent data: {dataDir}");
Console.WriteLine("  Commands: /memories  /threads  /resume <id>  /new  /reset  /quit");
Console.WriteLine("==========================================================================");
var existingFacts = engine.Memory.PeekCanonical(RememberingChatBotNames.Memories.UserFacts);
var existingThreads = engine.Threads.ListThreadKeys(RememberingChatBotNames.Agents.ChatAgent);
if (existingFacts.Count > 0 || existingThreads.Count > 0)
    Console.WriteLine($"  [Loaded {existingFacts.Count} user fact(s) and {existingThreads.Count} saved thread(s): {string.Join(", ", existingThreads)}]");

int turn = 0;
while (!cts.IsCancellationRequested)
{
    Console.Write($"\n[{sessionId}] You > ");
    var line = Console.ReadLine();
    if (line is null) break;
    line = line.Trim();
    if (line.Length == 0) continue;

    if (line.Equals("/quit", StringComparison.OrdinalIgnoreCase) || line.Equals("/exit", StringComparison.OrdinalIgnoreCase))
        break;

    if (line.Equals("/memories", StringComparison.OrdinalIgnoreCase))
    {
        PrintStoredMemories(engine);
        continue;
    }

    if (line.Equals("/threads", StringComparison.OrdinalIgnoreCase))
    {
        var keys = engine.Threads.ListThreadKeys(RememberingChatBotNames.Agents.ChatAgent);
        Console.WriteLine($"  Saved conversation threads ({engine.Threads.BackendDescription}): [{string.Join(", ", keys)}]");
        continue;
    }

    if (line.StartsWith("/resume ", StringComparison.OrdinalIgnoreCase))
    {
        var target = line["/resume ".Length..].Trim();
        if (target.Length > 0)
        {
            sessionId = target;
            Console.WriteLine($"  [Switched active conversation thread -> `{sessionId}` (will resume persisted AgentSession)]");
        }
        continue;
    }

    if (line.Equals("/new", StringComparison.OrdinalIgnoreCase))
    {
        sessionId = $"S-{DateTimeOffset.UtcNow:HHmmss}";
        engine = CreateSessionEngine(); // Brand-new engine instance reloading persisted disk memory!
        Console.WriteLine($"  [Started fresh conversation thread `{sessionId}` — long-term memory stays loaded from disk!]");
        continue;
    }

    if (line.Equals("/reset", StringComparison.OrdinalIgnoreCase))
    {
        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        sessionId = $"S-{DateTimeOffset.UtcNow:HHmmss}";
        engine = CreateSessionEngine();
        Console.WriteLine("  [Cleared all persisted memories and started fresh!]");
        continue;
    }

    try
    {
        await SendAndPrintAsync(engine, sessionId, line, cts.Token, ++turn);
    }
    catch (OperationCanceledException)
    {
        break;
    }
}

Console.WriteLine("\nGoodbye — your memories remain saved on disk for next time!");

static async Task SendAndPrintAsync(OrgFabricEngine engine, string sessionId, string text, CancellationToken ct, int turnNum = 0)
{
    var turnId = $"{sessionId}-T{(turnNum > 0 ? turnNum : Random.Shared.Next(100, 999))}";
    Console.WriteLine($"You ({sessionId}): {text}");

    ExternalOutputEvent? replyEv = null;
    void Handler(ExternalOutputEvent ev) { if (ev.CorrelationId == turnId) replyEv = ev; }

    engine.OnExternalOutput += Handler;
    try
    {
        await engine.SubmitExternalAsync(
            correlationId: turnId,
            externalSender: "User",
            target: RememberingChatBotNames.Actors.ChatGateActor,
            msgType: nameof(UserMessage),
            payload: new UserMessage(turnId, sessionId, text).ToPayload(),
            ct: ct);
    }
    finally
    {
        engine.OnExternalOutput -= Handler;
    }

    if (replyEv is not null)
    {
        var blocked = replyEv.Payload.TryGetValue("blocked", out var b) && Convert.ToBoolean(b);
        var tag = blocked ? "Bot [GUARDED]" : "Bot";
        Console.WriteLine($"{tag}: {replyEv.Payload["reply"]}");
    }
}

static void PrintStoredMemories(OrgFabricEngine engine)
{
    Console.WriteLine("\n--- Persisted Cross-Session Memories ---");
    Console.WriteLine("  UserFacts (JSON KV):");
    foreach (var f in engine.Memory.PeekCanonical(RememberingChatBotNames.Memories.UserFacts))
        Console.WriteLine($"    • {f}");
    Console.WriteLine("  EpisodicMemory (Foundry text-embedding-3-small Vectors):");
    foreach (var e in engine.Memory.PeekCanonical(RememberingChatBotNames.Memories.EpisodicMemory))
        Console.WriteLine($"    • {e}");
    Console.WriteLine("  ChatAgent Private Notes:");
    foreach (var p in engine.Memory.ReadPrivate("ChatAgent", "ChatAgent", "session_notes"))
        Console.WriteLine($"    • {p}");
    var log = (HashChainedJsonlLogBackend)engine.Memory.GetSharedBackend(RememberingChatBotNames.Memories.ChatTranscriptLog);
    Console.WriteLine($"  Transcript AuditLog: {log.ReadAll().Count} entries | SHA-256 chain valid={log.VerifyHashChain()}");
    var savedThreads = engine.Threads.ListThreadKeys(RememberingChatBotNames.Agents.ChatAgent);
    Console.WriteLine($"  Persisted MAF AgentSessions ({engine.Threads.BackendDescription}): [{string.Join(", ", savedThreads)}]");
}

