using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using SocialGraph.Contracts;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

FoundryModelDriver.Register();

var dir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "social.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "social.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "SocialGraph");

var aorgPath = Path.Combine(dir, "social.aorg");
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
    ["BoundedChatterStorm", "NeverTalksToSelf"], "AutoOrg.Verify/1.0"));

// 2. Host `extern fn pick_next_friend` implementing random traversal over the social graph!
var externs = new SocialGraphExterns();

OrgFabricEngine CreateEngine()
{
    var foundry = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);
    if (Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT") is { Length: > 0 } envEndpoint)
        foundry = foundry.WithProviderValue("foundry", "endpoint", envEndpoint);
    return new OrgFabricEngine(
        bundle, ProofPolicy.DevBfs, foundry, [],
        new AutoApproveHumanHandler(),
        externDispatcher: externs);
}

// --- Mode 1: Scripted 1-round CLI demo (`--demo`) ---
if (args.Contains("--demo"))
{
    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
    var demoEngine = CreateEngine();
    demoEngine.OnExternalOutput += ev =>
    {
        var p = ev.Payload;
        Console.WriteLine($"  [hop {p["hop"]}] {p["speaker"]} -> {p["listener"]}: {p["text"]}");
    };
    Console.WriteLine("=== SocialGraph Demo (MAF .NET 10) ===");
    await demoEngine.SubmitExternalAsync(
        "E-DEMO-1", "User", SocialGraphNames.Actors.SocialRouterActor,
        nameof(UserPrompt), new UserPrompt("E-DEMO-1", "Alice", "Hey Alice, I heard you invented a solar-powered espresso drone!").ToPayload());
    return;
}

// --- Mode 2 (Default): Live Interactive Social Graph Web App ---
var port = Environment.GetEnvironmentVariable("PORT") ?? "8082";
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));

var app = builder.Build();
var subscribers = new ConcurrentDictionary<Guid, Channel<string>>();
var engine = CreateEngine();
int eventCounter = 0;

void WireStream(OrgFabricEngine eng)
{
    eng.OnExternalOutput += ev =>
    {
        var json = JsonSerializer.Serialize(new
        {
            event_id = ev.CorrelationId,
            speaker = ev.Payload["speaker"]?.ToString(),
            listener = ev.Payload["listener"]?.ToString(),
            text = ev.Payload["text"]?.ToString(),
            hop = Convert.ToInt32(ev.Payload["hop"])
        });
        foreach (var ch in subscribers.Values) ch.Writer.TryWrite(json);
    };
}
WireStream(engine);

app.Lifetime.ApplicationStopping.Register(() =>
{
    foreach (var ch in subscribers.Values) ch.Writer.TryComplete();
});

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", runtime = "MAF (.NET 10)", verifiedStates = proof.ExploredStates }));
app.MapGet("/", async () => Results.Content(await File.ReadAllTextAsync(webUiPath), "text/html"));

app.MapGet("/api/stream", async (HttpContext ctx) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    var id = Guid.NewGuid();
    var ch = Channel.CreateUnbounded<string>();
    subscribers[id] = ch;
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
    try
    {
        await foreach (var msg in ch.Reader.ReadAllAsync(linked.Token))
        {
            await ctx.Response.WriteAsync($"data: {msg}\n\n", linked.Token);
            await ctx.Response.Body.FlushAsync(linked.Token);
        }
    }
    catch (OperationCanceledException) { }
    finally { subscribers.TryRemove(id, out _); }
});

app.MapPost("/api/talk", async (TalkRequest req, CancellationToken ct) =>
{
    var eventId = $"E-{Interlocked.Increment(ref eventCounter)}";
    var target = string.IsNullOrWhiteSpace(req.TargetAgent) ? "Random" : req.TargetAgent.Trim();
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
    await engine.SubmitExternalAsync(
        eventId, "User", SocialGraphNames.Actors.SocialRouterActor,
        nameof(UserPrompt), new UserPrompt(eventId, target, req.Text).ToPayload(), ct: linked.Token);

    var turns = engine.GetExternalOutputs(eventId).Select(e => e.Payload).ToList();
    return Results.Ok(new { event_id = eventId, runtime = "MAF (.NET 10)", turns });
});

app.MapGet("/api/state", () =>
{
    var log = (HashChainedJsonlLogBackend)engine.Memory.GetSharedBackend(SocialGraphNames.Memories.ChatterLog);
    return Results.Ok(new
    {
        runtime = "MAF (.NET 10)",
        town_square = engine.Memory.PeekCanonical(SocialGraphNames.Memories.TownSquare),
        diaries = new Dictionary<string, IReadOnlyList<string>>
        {
            ["Alice"] = engine.Memory.ReadPrivate("Alice", "Alice", "diary"),
            ["Bob"] = engine.Memory.ReadPrivate("Bob", "Bob", "diary"),
            ["Cara"] = engine.Memory.ReadPrivate("Cara", "Cara", "diary"),
            ["Dan"] = engine.Memory.ReadPrivate("Dan", "Dan", "diary"),
        },
        audit_count = log.ReadAll().Count,
        audit_valid = log.VerifyHashChain()
    });
});

app.MapPost("/api/reset", () =>
{
    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
    engine = CreateEngine();
    WireStream(engine);
    return Results.Ok(new { reset = true });
});

Console.WriteLine($"SocialGraph Web App (MAF .NET 10) running at http://localhost:{port} (Ctrl+C to stop)");
await app.RunAsync();

sealed class SocialGraphExterns : IOrgExternDispatcher
{
    private static readonly string[] Agents = ["Alice", "Bob", "Cara", "Dan"];
    private static readonly Dictionary<string, string[]> Neighbors = new(StringComparer.Ordinal)
    {
        ["Alice"] = ["Bob", "Cara", "Dan"],
        ["Bob"] = ["Alice", "Cara", "Dan"],
        ["Cara"] = ["Alice", "Bob", "Dan"],
        ["Dan"] = ["Alice", "Bob", "Cara"],
    };

    public Task<object?> InvokeAsync(string fnName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        if (fnName != "pick_next_friend") throw new KeyNotFoundException(fnName);
        var speaker = args["speaker"]?.ToString() ?? "";
        var preferred = args["preferred"]?.ToString() ?? "";

        if (speaker == "User")
        {
            var chosen = Agents.Contains(preferred) ? preferred : Agents[Random.Shared.Next(Agents.Length)];
            return Task.FromResult<object?>(chosen);
        }

        var pool = Neighbors.TryGetValue(speaker, out var n) ? n : Agents.Where(a => a != speaker).ToArray();
        // Honor preferred neighbor ~50% of the time, otherwise pick randomly across the social graph!
        var next = pool.Contains(preferred) && Random.Shared.NextDouble() < 0.5
            ? preferred
            : pool[Random.Shared.Next(pool.Length)];
        return Task.FromResult<object?>(next);
    }
}

record TalkRequest(
    [property: JsonPropertyName("target_agent")] string? TargetAgent,
    [property: JsonPropertyName("text")] string Text);
