using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using TutorialVideoStudio.Contracts;

namespace TutorialVideoStudio;

public sealed class StudioWorkspaceManager(string repoRoot, string exampleDir)
{
    public string RepoRoot => repoRoot;
    public string OutputDir { get; } = Path.Combine(exampleDir, "output");
    public string RecorderScript { get; } = Path.Combine(exampleDir, "recorder", "studio_media.py");
    public string PythonBin { get; } = File.Exists(Path.Combine(repoRoot, "src", "langgraph", ".venv", "bin", "python"))
        ? Path.Combine(repoRoot, "src", "langgraph", ".venv", "bin", "python")
        : "python3";

    public ConcurrentDictionary<string, (string Backend, string Voice)> VoiceOverrides { get; } = new(StringComparer.Ordinal);
    public Action<string, string, string?>? OnActivity { get; set; }

    public void EmitActivity(string projectId, string message, string? artifact = null)
        => OnActivity?.Invoke(projectId, message, artifact);

    public string GetWorkDir(string correlationId)
    {
        var safe = new string(correlationId.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        var d = Path.Combine(exampleDir, "output", "work", safe);
        Directory.CreateDirectory(d);
        return d;
    }

    public string GetFinalMp4Path(string projectId)
    {
        var safe = new string(projectId.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        return Path.Combine(OutputDir, $"{safe}.mp4");
    }

    public string RunMediaScript(string? projectId, params string[] args)
    {
        var psi = new ProcessStartInfo(PythonBin)
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (projectId is not null && VoiceOverrides.TryGetValue(projectId, out var vo))
        {
            if (!string.IsNullOrWhiteSpace(vo.Backend)) psi.Environment["TTS_BACKEND"] = vo.Backend;
            if (!string.IsNullOrWhiteSpace(vo.Voice))
            {
                var backend = vo.Backend.Trim().ToLowerInvariant().Replace('-', '_');
                if (backend is "" or "auto" or "foundry")
                    psi.Environment["FOUNDRY_TTS_VOICE"] = vo.Voice;
                else if (backend is "macos_say" or "say")
                    psi.Environment["MACOS_SAY_VOICE"] = vo.Voice;
            }
        }
        psi.ArgumentList.Add(RecorderScript);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(240_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"studio_media.py timed out on {args[0]}");
        }
        Task.WaitAll(outTask, errTask);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"studio_media.py {args[0]} failed: {errTask.Result}");
        return outTask.Result.Trim();
    }
}

public sealed class WebDocsTool(StudioWorkspaceManager mgr) : IWebDocsTool
{
    public Task<string> FetchPageAsync(OrgCallContext ctx, string url, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, $"Fetching documentation page: {url}");
        return Task.FromResult(mgr.RunMediaScript(null, "fetch-page", "--url", url));
    }

    public Task<string> ListLinksAsync(OrgCallContext ctx, string url, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, $"Discovering adjacent links on {url}");
        return Task.FromResult(mgr.RunMediaScript(null, "list-links", "--url", url));
    }
}

public sealed class StudioWorkspaceTool(StudioWorkspaceManager mgr) : IStudioWorkspaceTool
{
    public Task<string> WriteResearchAsync(OrgCallContext ctx, string markdown, CancellationToken ct = default)
    {
        var p = Path.Combine(mgr.GetWorkDir(ctx.CorrelationId), "research.md");
        File.WriteAllText(p, markdown);
        mgr.EmitActivity(ctx.CorrelationId, $"Saved research brief ({markdown.Length} chars)", "research");
        return Task.FromResult($"Saved research ({markdown.Length} chars)");
    }

    public Task<string> ReadResearchAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        var p = Path.Combine(mgr.GetWorkDir(ctx.CorrelationId), "research.md");
        return Task.FromResult(File.Exists(p) ? File.ReadAllText(p) : "");
    }

    public Task<string> WriteScriptAsync(OrgCallContext ctx, string jsonContent, CancellationToken ct = default)
    {
        using (var scriptDoc = JsonDocument.Parse(jsonContent))
        {
            if (scriptDoc.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("script JSON must be an array", nameof(jsonContent));
        }
        var p = Path.Combine(mgr.GetWorkDir(ctx.CorrelationId), "script.json");
        File.WriteAllText(p, jsonContent);
        var hashJson = mgr.RunMediaScript(ctx.CorrelationId, "compute-script-hash", "--work-dir", mgr.GetWorkDir(ctx.CorrelationId));
        using var hashDoc = JsonDocument.Parse(hashJson);
        var scriptHash = hashDoc.RootElement.GetProperty("script_hash").GetString()!;
        mgr.EmitActivity(ctx.CorrelationId, $"Saved script draft ({jsonContent.Length} chars)", "script");
        return Task.FromResult(JsonSerializer.Serialize(new { saved_chars = jsonContent.Length, script_hash = scriptHash }));
    }

    public Task<string> ReadScriptAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        var p = Path.Combine(mgr.GetWorkDir(ctx.CorrelationId), "script.json");
        return Task.FromResult(File.Exists(p) ? File.ReadAllText(p) : "[]");
    }

    public Task<string> RenderVoiceoverAsync(OrgCallContext ctx, string sceneId, string narrationText, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, $"Synthesizing voiceover for {sceneId}…");
        var wdir = mgr.GetWorkDir(ctx.CorrelationId);
        var tmp = Path.Combine(wdir, $"{sceneId}.narration.txt");
        File.WriteAllText(tmp, narrationText);
        var res = mgr.RunMediaScript(ctx.CorrelationId, "render-voiceover", "--work-dir", wdir, "--scene-id", sceneId, "--text-file", tmp);
        mgr.EmitActivity(ctx.CorrelationId, $"Voiceover ready for {sceneId} — preparing visuals…");
        return Task.FromResult(res);
    }

    public Task<string> RecordAnimatedDiagramAsync(OrgCallContext ctx, string sceneId, string htmlContent, double durationSec, string caption, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, $"Recording animated diagram for {sceneId} ({durationSec:0.0}s) in Chrome…");
        var wdir = mgr.GetWorkDir(ctx.CorrelationId);
        var tmp = Path.Combine(wdir, $"{sceneId}.input.html");
        File.WriteAllText(tmp, htmlContent);
        var res = mgr.RunMediaScript(ctx.CorrelationId, "record-diagram", "--work-dir", wdir, "--scene-id", sceneId, "--html-file", tmp,
            "--duration", durationSec.ToString(System.Globalization.CultureInfo.InvariantCulture), "--caption", caption);
        mgr.EmitActivity(ctx.CorrelationId, $"Rendered clip {sceneId}", "clip");
        return Task.FromResult(res);
    }

    public Task<string> RecordScreenDemoAsync(OrgCallContext ctx, string sceneId, string targetUrl, string actionsJson, double durationSec, string caption, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, $"Recording screen demo for {sceneId} ({targetUrl}, {durationSec:0.0}s)…");
        var wdir = mgr.GetWorkDir(ctx.CorrelationId);
        var tmp = Path.Combine(wdir, $"{sceneId}.actions.json");
        File.WriteAllText(tmp, actionsJson);
        var res = mgr.RunMediaScript(ctx.CorrelationId, "record-screen", "--work-dir", wdir, "--scene-id", sceneId, "--app-url", targetUrl,
            "--actions-file", tmp, "--duration", durationSec.ToString(System.Globalization.CultureInfo.InvariantCulture), "--caption", caption);
        mgr.EmitActivity(ctx.CorrelationId, $"Rendered screen demo clip {sceneId}", "clip");
        return Task.FromResult(res);
    }

    public Task<string> MuxVideoClipAsync(OrgCallContext ctx, string sceneId, string videoPath, double durationSec, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, $"Muxing recorded Playwright video with voiceover for {sceneId}…");
        var wdir = mgr.GetWorkDir(ctx.CorrelationId);
        var res = mgr.RunMediaScript(ctx.CorrelationId, "mux-clip", "--work-dir", wdir, "--scene-id", sceneId, "--video-path", videoPath,
            "--duration", durationSec.ToString(System.Globalization.CultureInfo.InvariantCulture));
        mgr.EmitActivity(ctx.CorrelationId, $"Rendered browser clip {sceneId}", "clip");
        return Task.FromResult(res);
    }

    public Task<string> InspectClipsAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        mgr.EmitActivity(ctx.CorrelationId, "Running ffprobe QA inspection across rendered clips…");
        return Task.FromResult(mgr.RunMediaScript(ctx.CorrelationId, "inspect-clips", "--work-dir", mgr.GetWorkDir(ctx.CorrelationId)));
    }

    public Task<string> ComputeAssetsHashAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        var json = mgr.RunMediaScript(ctx.CorrelationId, "compute-hash", "--work-dir", mgr.GetWorkDir(ctx.CorrelationId));
        using var doc = JsonDocument.Parse(json);
        return Task.FromResult(doc.RootElement.GetProperty("assets_hash").GetString()!);
    }
}

public sealed class VideoCompositorTool(StudioWorkspaceManager mgr) : IVideoCompositorTool
{
    private readonly ConcurrentDictionary<string, string> _rendered = new(StringComparer.Ordinal);

    public Task<string> AssembleFinalMp4Async(OrgCallContext ctx, string projectId, string assetsHash, CancellationToken ct = default)
    {
        var idem = ctx.IdempotencyKey ?? $"{projectId}:{assetsHash}";
        if (_rendered.TryGetValue(idem, out var cached)) return Task.FromResult(cached);

        mgr.EmitActivity(ctx.CorrelationId, "Stitching final 720p H.264 + AAC MP4 with ffmpeg…");
        var outMp4 = mgr.GetFinalMp4Path(projectId);
        var res = mgr.RunMediaScript(ctx.CorrelationId, "assemble-final", "--work-dir", mgr.GetWorkDir(ctx.CorrelationId), "--out-mp4", outMp4);
        _rendered[idem] = res;
        mgr.EmitActivity(ctx.CorrelationId, "Final MP4 assembled!", "video");
        return Task.FromResult(res);
    }
}

public sealed class VideoStudioToolModule : IOrgToolModule
{
    public IReadOnlyList<IOrgToolAdapter> CreateTools(IReadOnlyDictionary<string, string> options)
    {
        var root = Directory.GetCurrentDirectory();
        var exDir = Path.Combine(root, "examples", "TutorialVideoStudio");
        var mgr = new StudioWorkspaceManager(root, exDir);
        return
        [
            TypedContractBridge.AdaptTool<IWebDocsTool>(new WebDocsTool(mgr)),
            TypedContractBridge.AdaptTool<IStudioWorkspaceTool>(new StudioWorkspaceTool(mgr)),
            TypedContractBridge.AdaptTool<IVideoCompositorTool>(new VideoCompositorTool(mgr))
        ];
    }
}
