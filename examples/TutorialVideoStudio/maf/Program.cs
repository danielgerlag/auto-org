using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AutoOrg.Core;
using AutoOrg.Verify;
using TutorialVideoStudio;
using TutorialVideoStudio.Contracts;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

var exampleDir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "video-studio.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "video-studio.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "TutorialVideoStudio");
var repoRoot = Path.GetFullPath(Path.Combine(exampleDir, "..", ".."));
var webUiPath = Path.Combine(exampleDir, "web", "index.html");

// 1. Parse (resolving `import "../../libs/playwright/playwright.aorg"` + skills), formally verify, and seal Proof-Carrying OrgBundle (Plane 1)
var aorgPath = Path.Combine(exampleDir, "video-studio.aorg");
var aorgSource = await File.ReadAllTextAsync(aorgPath);
var spec = AorgParser.ParseFile(aorgPath);
var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
if (!proof.Passed) throw new Exception($"Proof failed: {proof.ViolatedProperty}");

var bundle = OrgBundle.Build(spec, aorgSource, new ProofAttestation(
    "dev_bfs", true, proof.ExploredStates, proof.TransitionsExplored,
    ["NeverPublishWithoutProducerAndQA"], "AutoOrg.Verify/1.0"));

// 2. Wire Plane 3 Studio Tools (WebDocs crawler, StudioWorkspace, ffmpeg VideoCompositor)
var mgr = new StudioWorkspaceManager(repoRoot, exampleDir);
IOrgToolAdapter[] tools =
[
    TypedContractBridge.AdaptTool<IWebDocsTool>(new WebDocsTool(mgr)),
    TypedContractBridge.AdaptTool<IStudioWorkspaceTool>(new StudioWorkspaceTool(mgr)),
    TypedContractBridge.AdaptTool<IVideoCompositorTool>(new VideoCompositorTool(mgr))
];

var bindingsFile = Path.Combine(exampleDir, "bindings", "aorg.dev.toml");
var bindingsArg = Array.IndexOf(args, "--bindings");
if (bindingsArg >= 0)
{
    if (bindingsArg + 1 == args.Length || args[bindingsArg + 1].StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException("--bindings requires a TOML file path.");
    bindingsFile = Path.GetFullPath(args[bindingsArg + 1]);
}
var config = OrgRuntimeConfig.FromBindingsFile(bindingsFile, spec);
var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, tools, new AutoRespondRoleTaskHandler());

engine.Memory.SeedCanonical(TutorialVideoStudioNames.Memories.StyleGuide,
    "Visual palette: deep navy #0b101d background, cyan #38bdf8 accents, emerald #34d399 verified badges, purple #a78bfa agent nodes, crisp sans typography.",
    "Voiceover tone: clear, developer-focused, energetic, zero markdown punctuation read aloud.");

// 3. Interactive Producer Web App (ASP.NET Core Minimal API + Live SSE)
var port = Environment.GetEnvironmentVariable("PORT") ?? "8084";
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));

var app = builder.Build();
var subscribers = new ConcurrentDictionary<Guid, Channel<string>>();
var stages = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
var pendingPrompts = new ConcurrentDictionary<string, object?>(StringComparer.Ordinal);
var activities = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
var busyProjects = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

void Broadcast(object payload)
{
    var json = JsonSerializer.Serialize(payload);
    foreach (var ch in subscribers.Values) ch.Writer.TryWrite(json);
}

mgr.OnActivity = (pid, message, artifact) =>
{
    activities[pid] = message;
    busyProjects[pid] = true;
    Broadcast(new { type = "activity", project_id = pid, message, artifact });
};

engine.OnSignal += sig =>
{
    if (sig.Type == "flight" && sig.Data is FlightEvent fe)
    {
        if (fe.EventKind is "MAX_TURNS_ESCALATE" or "ESCALATE")
        {
            busyProjects[sig.CorrelationId] = false;
            activities[sig.CorrelationId] = fe.Detail;
        }
        Broadcast(new { type = "flight", project_id = sig.CorrelationId, event_kind = fe.EventKind, principal = fe.Principal, detail = fe.Detail });
    }
};

engine.OnExternalOutput += ev =>
{
    var pid = ev.CorrelationId;
    if (ev.MsgType == nameof(StageUpdate))
    {
        var st = ev.Payload["stage"]?.ToString() ?? "";
        var detail = ev.Payload["detail"]?.ToString() ?? "";
        stages[pid] = st;
        if (st is "Rendering" or "QA" or "Published" or "RevisingScript")
            pendingPrompts.TryRemove(pid, out _);
        busyProjects[pid] = st is not ("AwaitingScriptApproval" or "Published");
        if (!string.IsNullOrWhiteSpace(detail)) activities[pid] = detail;
        Broadcast(new { type = "stage", project_id = pid, stage = st, detail });
    }
    else if (ev.MsgType == nameof(UserPromptRequired))
    {
        var prompt = new
        {
            prompt_kind = ev.Payload["prompt_kind"]?.ToString(),
            question = ev.Payload["question"]?.ToString(),
            summary = ev.Payload["summary"]?.ToString(),
            payload_hash = ev.Payload["payload_hash"]?.ToString()
        };
        pendingPrompts[pid] = prompt;
        busyProjects[pid] = false;
        activities[pid] = $"Waiting for Producer ({prompt.prompt_kind})";
        Broadcast(new { type = "prompt", project_id = pid, prompt.prompt_kind, prompt.question, prompt.summary, prompt.payload_hash });
    }
    else if (ev.MsgType == nameof(VideoPublished))
    {
        stages[pid] = "Published";
        pendingPrompts.TryRemove(pid, out _);
        busyProjects[pid] = false;
        activities[pid] = "Video published and ready to play!";
        Broadcast(new { type = "published", project_id = pid, assets_hash = ev.Payload["assets_hash"]?.ToString() });
    }
};

app.Lifetime.ApplicationStopping.Register(() =>
{
    foreach (var ch in subscribers.Values) ch.Writer.TryComplete();
});

void RunInBackground(string projectId, Func<CancellationToken, Task> work)
{
    busyProjects[projectId] = true;
    _ = Task.Run(async () =>
    {
        try { await work(app.Lifetime.ApplicationStopping); }
        catch (OperationCanceledException) { busyProjects[projectId] = false; }
        catch (Exception ex)
        {
            busyProjects[projectId] = false;
            activities[projectId] = ex.Message;
            Broadcast(new { type = "error", project_id = projectId, error = ex.Message });
        }
    });
}

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", runtime = "MAF (.NET 10)", verifiedStates = proof.ExploredStates }));
app.MapGet("/", async () => Results.Content(await File.ReadAllTextAsync(webUiPath), "text/html"));

app.MapGet("/api/stream", async (HttpContext ctx) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    var id = Guid.NewGuid();
    var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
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

app.MapPost("/api/projects", (StartProjectRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.TutorialUrl))
        return Results.BadRequest(new { error = "tutorial_url is required" });

    var pid = string.IsNullOrWhiteSpace(req.ProjectId) ? $"vid-{DateTimeOffset.UtcNow:HHmmss}" : req.ProjectId.Trim();
    var minSec = Math.Clamp(req.MinDurationSec ?? 40, 15, 600);
    var maxSec = Math.Clamp(req.MaxDurationSec ?? 75, minSec + 5, 900);
    if (!string.IsNullOrWhiteSpace(req.TtsBackend) || !string.IsNullOrWhiteSpace(req.TtsVoice))
        mgr.VoiceOverrides[pid] = (req.TtsBackend ?? "", req.TtsVoice ?? "");

    stages[pid] = "Research";
    RunInBackground(pid, ct => engine.SubmitExternalAsync(
        pid, "Creator", TutorialVideoStudioNames.Actors.StudioPipelineActor, nameof(StartProject),
        new StartProject(pid, req.TutorialUrl.Trim(), req.AppUrl?.Trim() ?? "", minSec, maxSec, req.Notes?.Trim() ?? "").ToPayload(), ct: ct));

    return Results.Accepted($"/api/projects/{pid}", new { project_id = pid, tutorial_url = req.TutorialUrl.Trim(), min_duration_sec = minSec, max_duration_sec = maxSec });
});

app.MapGet("/api/projects/{id}", (string id) =>
{
    var wdir = mgr.GetWorkDir(id);
    var resPath = Path.Combine(wdir, "research.md");
    var scrPath = Path.Combine(wdir, "script.json");
    var mp4Path = mgr.GetFinalMp4Path(id);

    object scriptObj = Array.Empty<object>();
    if (File.Exists(scrPath))
    {
        try { scriptObj = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(scrPath)); } catch { }
    }

    object clipsObj = new { };
    if (Directory.Exists(Path.Combine(wdir, "clips")))
    {
        try { clipsObj = JsonSerializer.Deserialize<JsonElement>(mgr.RunMediaScript(id, "inspect-clips", "--work-dir", wdir)); } catch { }
    }

    var curStage = stages.GetValueOrDefault(id, "Idle");
    return Results.Ok(new
    {
        project_id = id,
        runtime = "MAF (.NET 10)",
        stage = curStage,
        busy = busyProjects.GetValueOrDefault(id, false),
        activity = activities.GetValueOrDefault(id, ""),
        pending_prompt = pendingPrompts.GetValueOrDefault(id),
        research = File.Exists(resPath) ? File.ReadAllText(resPath) : "",
        script = scriptObj,
        clips = clipsObj,
        video_ready = (curStage is "Published" or "Idle") && File.Exists(mp4Path)
    });
});

app.MapPost("/api/projects/{id}/reply", (string id, ReplyRequest req) =>
{
    pendingPrompts.TryRemove(id, out _);
    RunInBackground(id, ct => engine.SubmitExternalAsync(
        id, "Producer", TutorialVideoStudioNames.Actors.StudioPipelineActor, nameof(UserAnswer),
        new UserAnswer(id, req.Answer).ToPayload(), ct: ct));
    return Results.Accepted(value: new { ok = true });
});

app.MapPost("/api/projects/{id}/revise", (string id, ReviseRequest req) =>
{
    pendingPrompts.TryRemove(id, out _);
    RunInBackground(id, ct => engine.SubmitExternalAsync(
        id, "Producer", TutorialVideoStudioNames.Actors.StudioPipelineActor, nameof(ScriptRevisionRequested),
        new ScriptRevisionRequested(id, req.Feedback).ToPayload(), ct: ct));
    return Results.Accepted(value: new { ok = true });
});

app.MapPost("/api/projects/{id}/approve", (string id, ApproveRequest req) =>
{
    pendingPrompts.TryRemove(id, out _);
    RunInBackground(id, ct => engine.SubmitExternalAsync(
        id, "Producer", TutorialVideoStudioNames.Actors.StudioPipelineActor, nameof(ScriptApproved),
        new ScriptApproved(id, "Producer", req.ScriptHash).ToPayload(), ct: ct));
    return Results.Accepted(value: new { ok = true });
});

app.MapGet("/api/projects/{id}/video", (string id) =>
{
    var mp4 = mgr.GetFinalMp4Path(id);
    return File.Exists(mp4)
        ? Results.File(mp4, "video/mp4", enableRangeProcessing: true)
        : Results.NotFound(new { error = "Video not rendered yet" });
});

Console.WriteLine($"TutorialVideoStudio Web App (MAF .NET 10) running at http://localhost:{port} (Ctrl+C to stop)");
await app.RunAsync();

record StartProjectRequest(
    [property: JsonPropertyName("project_id")] string? ProjectId,
    [property: JsonPropertyName("tutorial_url")] string TutorialUrl,
    [property: JsonPropertyName("app_url")] string? AppUrl,
    [property: JsonPropertyName("min_duration_sec")] int? MinDurationSec,
    [property: JsonPropertyName("max_duration_sec")] int? MaxDurationSec,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("tts_backend")] string? TtsBackend,
    [property: JsonPropertyName("tts_voice")] string? TtsVoice);

record ReplyRequest([property: JsonPropertyName("answer")] string Answer);
record ReviseRequest([property: JsonPropertyName("feedback")] string Feedback);
record ApproveRequest([property: JsonPropertyName("script_hash")] string ScriptHash);
