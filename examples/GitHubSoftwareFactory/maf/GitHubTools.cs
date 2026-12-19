using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using GitHubSoftwareFactory.Contracts;

namespace GitHubSoftwareFactory;

/// <summary>
/// Manages an isolated per-issue shallow git clone of the target GitHub repository (`owner/repo`).
/// Shared across the 3 Plane 3 tool adapters (`GitWorkspace`, `TestRunner`, `GitHubApi`).
/// When <see cref="AttachSandboxes"/> is called (e.g. via `bindings/aorg.sandbox.toml`), workspace
/// operations and unit tests run inside the portable Docker/local sandbox and clone through the
/// host egress proxy's zero-secret HTTPS Credential Gateway (`$AORG_CRED_GATEWAY_GITHUB`).
/// </summary>
public sealed class RepoClonePool(string repoSlug, string runtimeTag) : IDisposable
{
    private readonly ConcurrentDictionary<string, string> _clones = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<IAgentSandbox>> _sandboxRepos = new(StringComparer.Ordinal);
    private AgentSandboxManager? _sandboxes;
    private SandboxProfileEntry? _sandboxProfile;

    public string RepoSlug => repoSlug;
    public string RuntimeTag => runtimeTag;
    public bool IsSandboxed => _sandboxes is not null && _sandboxProfile is not null;

    public void AttachSandboxes(AgentSandboxManager sandboxes, SandboxProfileEntry profile)
    {
        _sandboxes = sandboxes;
        _sandboxProfile = profile;
    }

    public Task<IAgentSandbox> EnsureSandboxRepoAsync(string correlationId, CancellationToken ct = default)
    {
        if (_sandboxes is null || _sandboxProfile is null)
            throw new InvalidOperationException("Sandboxes are not attached to this RepoClonePool.");

        return _sandboxRepos.GetOrAdd(correlationId, id => InitSandboxRepoAsync(id, ct));
    }

    private async Task<IAgentSandbox> InitSandboxRepoAsync(string correlationId, CancellationToken ct)
    {
        var acq = await _sandboxes!.AcquireAsync("GitWorkspace", correlationId, _sandboxProfile!, ct);
        var sandbox = acq.Sandbox;

        var check = await sandbox.ExecAsync(new SandboxExecRequest("test -d /workspace/repo/.git"), ct);
        if (check.ExitCode == 0)
            return sandbox;

        if (!repoSlug.All(c => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
            throw new InvalidOperationException($"Unsupported repository slug '{repoSlug}'.");

        var hasGateway = _sandboxProfile!.Credentials?.Any(c => string.Equals(c.Name, "github", StringComparison.OrdinalIgnoreCase)) == true;
        if (hasGateway)
        {
            var interceptMode = ProxyCertificateAuthority.ParseInterceptMode(
                _sandboxes!.Binding.Options?.GetValueOrDefault("proxy_tls_intercept"));
            var cloneCmd = interceptMode != ProxyTlsInterceptMode.Off
                ? $"git clone --depth=1 \"https://github.com/{repoSlug}.git\" /workspace/repo"
                : $"git -c \"http.extraHeader=X-Aorg-Proxy-Token: $AORG_CRED_GATEWAY_TOKEN\" clone --depth=1 \"$AORG_CRED_GATEWAY_GITHUB/{repoSlug}.git\" /workspace/repo";
            var res = await sandbox.ExecAsync(new SandboxExecRequest(cloneCmd, TimeoutSeconds: 120), ct);
            if (res.ExitCode != 0)
                throw new InvalidOperationException($"Sandbox git clone failed (exit {res.ExitCode}): {res.Stderr}\n{res.Stdout}");
        }
        else
        {
            // Zero-secret fallback for remote clusters (e.g. k8s_agent_sandbox from a laptop) where the pod
            // cannot dial back to a localhost egress proxy: clone on the host via `gh` and stream /workspace/repo
            // into the pod over `ImportWorkspaceTarGzAsync` without ever exposing GitHub credentials inside the pod.
            var hostDir = EnsureClone(correlationId);
            var tarGz = CreateRepoTarGz(hostDir);
            await sandbox.ImportWorkspaceTarGzAsync(tarGz, ct);
        }

        return sandbox;
    }

    private static byte[] CreateRepoTarGz(string repoDir)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var file in Directory.GetFiles(repoDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(repoDir, file).Replace('\\', '/');
                if (rel.Contains("__pycache__", StringComparison.Ordinal)) continue;
                tar.WriteEntry(file, $"repo/{rel}");
            }
        }
        return ms.ToArray();
    }

    public async Task<string> GetSandboxDiffAsync(string correlationId, CancellationToken ct = default)
    {
        var sandbox = await EnsureSandboxRepoAsync(correlationId, ct);
        await sandbox.ExecAsync(new SandboxExecRequest("git add -N .", WorkingDirectory: "/workspace/repo"), ct);
        var res = await sandbox.ExecAsync(
            new SandboxExecRequest("git diff HEAD -- . ':(exclude)__pycache__'", WorkingDirectory: "/workspace/repo"), ct);
        return string.IsNullOrEmpty(res.Stdout) ? "(no changes)" : res.Stdout;
    }

    public string EnsureClone(string correlationId)
    {
        if (_clones.TryGetValue(correlationId, out var existing)) return existing;
        var safe = new string(correlationId.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        if (safe.Length > 16) safe = safe[..16];
        var folder = $"aorg-gh-{runtimeTag}-{safe}-{Guid.NewGuid():N}";
        var dir = Path.Combine(Path.GetTempPath(), folder[..Math.Min(folder.Length, 56)]);
        Directory.CreateDirectory(dir);
        var (rc, _, err) = Shell("gh", ["repo", "clone", repoSlug, dir, "--", "--depth=1"], Path.GetTempPath());
        if (rc != 0)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            throw new InvalidOperationException($"gh repo clone {repoSlug} failed: {err}");
        }
        if (!_clones.TryAdd(correlationId, dir))
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            return _clones[correlationId];
        }
        return dir;
    }

    public static (int ExitCode, string StdOut, string StdErr) Shell(string file, IEnumerable<string> args, string cwd)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(90_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "", $"Process '{file}' timed out after 90s");
        }
        Task.WaitAll(outTask, errTask);
        return (proc.ExitCode, outTask.Result.Trim(), errTask.Result.Trim());
    }

    public void Dispose()
    {
        foreach (var dir in _clones.Values)
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}

/// <summary>
/// Plane 3 MAF Tool Adapter implementing Roslyn-generated `IGitWorkspaceTool` (from `tool GitWorkspace` in `.aorg`).
/// </summary>
public sealed class GitWorkspaceToolAdapter(RepoClonePool pool) : IGitWorkspaceTool
{
    private static string? SafePath(string root, string relPath)
    {
        var clean = relPath.Trim().TrimStart('/', '\\');
        if (string.IsNullOrEmpty(clean)) return null;
        var full = Path.GetFullPath(Path.Combine(root, clean));
        return full.StartsWith(Path.GetFullPath(root), StringComparison.Ordinal) ? full : null;
    }

    private static string? NormalizeRelPath(string relPath)
    {
        var clean = relPath.Trim().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(clean) || clean.Split('/').Any(seg => seg is ".." or "."))
            return null;
        return clean;
    }

    public async Task<string> ListFilesAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        if (pool.IsSandboxed)
        {
            var sandbox = await pool.EnsureSandboxRepoAsync(ctx.CorrelationId, ct);
            var entries = await sandbox.ListFilesAsync("repo", ct);
            var rels = entries
                .Where(e => !e.IsDirectory)
                .Select(e => e.Path.Replace('\\', '/'))
                .Select(p => p.StartsWith("repo/", StringComparison.Ordinal) ? p["repo/".Length..] : p)
                .Where(rel => !rel.StartsWith(".git", StringComparison.Ordinal) && !rel.Contains("__pycache__"))
                .OrderBy(rel => rel, StringComparer.Ordinal);
            return string.Join("\n", rels);
        }

        var dir = pool.EnsureClone(ctx.CorrelationId);
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f))
            .Where(rel => !rel.StartsWith(".git", StringComparison.Ordinal) && !rel.Contains("__pycache__"))
            .OrderBy(rel => rel, StringComparer.Ordinal);
        return string.Join("\n", files);
    }

    public async Task<string> ReadFileAsync(OrgCallContext ctx, string path, CancellationToken ct = default)
    {
        if (pool.IsSandboxed)
        {
            var rel = NormalizeRelPath(path);
            if (rel is null) return $"INVALID_PATH: {path}";
            var sandbox = await pool.EnsureSandboxRepoAsync(ctx.CorrelationId, ct);
            try { return await sandbox.ReadFileTextAsync($"repo/{rel}", ct: ct); }
            catch (SandboxException ex) when (ex.Code == SandboxErrorCode.NotFound) { return $"FILE_NOT_FOUND: {path}"; }
        }

        var full = SafePath(pool.EnsureClone(ctx.CorrelationId), path);
        return full is not null && File.Exists(full) ? File.ReadAllText(full) : $"FILE_NOT_FOUND: {path}";
    }

    public async Task<string> WriteFileAsync(OrgCallContext ctx, string path, string content, CancellationToken ct = default)
    {
        if (pool.IsSandboxed)
        {
            var rel = NormalizeRelPath(path);
            if (rel is null) return $"INVALID_PATH: {path}";
            var sandbox = await pool.EnsureSandboxRepoAsync(ctx.CorrelationId, ct);
            await sandbox.WriteFileTextAsync($"repo/{rel}", content, ct);
            return $"Wrote {content.Length} chars to {path}";
        }

        var full = SafePath(pool.EnsureClone(ctx.CorrelationId), path);
        if (full is null) return $"INVALID_PATH: {path}";
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return $"Wrote {content.Length} chars to {path}";
    }

    public async Task<string> GitDiffAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        if (pool.IsSandboxed)
            return await pool.GetSandboxDiffAsync(ctx.CorrelationId, ct);

        var dir = pool.EnsureClone(ctx.CorrelationId);
        RepoClonePool.Shell("git", ["add", "-N", "."], dir);
        var (_, diff, _) = RepoClonePool.Shell("git", ["diff", "HEAD", "--", ".", ":(exclude)__pycache__"], dir);
        return string.IsNullOrEmpty(diff) ? "(no changes)" : diff;
    }

    public async Task<string> ComputeDiffHashAsync(OrgCallContext ctx, CancellationToken ct = default)
    {
        var diff = await GitDiffAsync(ctx, ct);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(diff)))[..12].ToLowerInvariant();
    }
}

/// <summary>
/// Plane 3 MAF Tool Adapter implementing Roslyn-generated `ITestRunnerTool` (from `tool TestRunner` in `.aorg`).
/// </summary>
public sealed class TestRunnerToolAdapter(RepoClonePool pool) : ITestRunnerTool
{
    public async Task<string> RunTestsAsync(OrgCallContext ctx, string diffHash, CancellationToken ct = default)
    {
        if (pool.IsSandboxed)
        {
            var sandbox = await pool.EnsureSandboxRepoAsync(ctx.CorrelationId, ct);
            var res = await sandbox.ExecAsync(
                new SandboxExecRequest("python3 -m unittest -v", WorkingDirectory: "/workspace/repo", TimeoutSeconds: 90), ct);
            return res.ExitCode == 0 ? "Passed" : $"Failed:\n{res.Stdout}\n{res.Stderr}";
        }

        var dir = pool.EnsureClone(ctx.CorrelationId);
        var (rc, stdout, stderr) = RepoClonePool.Shell("python3", ["-m", "unittest", "-v"], dir);
        return rc == 0 ? "Passed" : $"Failed:\n{stdout}\n{stderr}";
    }
}

/// <summary>
/// Plane 3 MAF Tool Adapter implementing Roslyn-generated `IGitHubApiTool` (from `tool GitHubApi` in `.aorg`).
/// Because `GitHubApi` has `effect: external_irreversible`, `OrgStepKernel` ONLY executes this post-commit
/// from the Outbox with a deterministic `ctx.IdempotencyKey` — and `policy` forbids agents from touching it!
/// </summary>
public sealed class GitHubApiToolAdapter(RepoClonePool pool) : IGitHubApiTool
{
    private readonly ConcurrentDictionary<string, string> _executed = new(StringComparer.Ordinal);
    public ConcurrentBag<string> OpenedPullRequests { get; } = [];

    public Task<string> LabelAndCommentAsync(OrgCallContext ctx, int issueNumber, string label, string comment, CancellationToken ct = default)
    {
        var idem = ctx.IdempotencyKey ?? $"{ctx.CorrelationId}:label:{issueNumber}:{label}";
        if (_executed.TryGetValue(idem, out var cached)) return Task.FromResult(cached);

        var body = $"{comment}\n\n_(Runtime: `{pool.RuntimeTag}` | IdempotencyKey: `{idem}`)_";
        var (editRc, _, editErr) = RepoClonePool.Shell("gh", ["issue", "edit", issueNumber.ToString(), "--repo", pool.RepoSlug, "--add-label", label], Path.GetTempPath());
        var (cmtRc, url, cmtErr) = RepoClonePool.Shell("gh", ["issue", "comment", issueNumber.ToString(), "--repo", pool.RepoSlug, "--body", body], Path.GetTempPath());
        if (editRc != 0 || cmtRc != 0)
            throw new InvalidOperationException($"GitHub label/comment failed for #{issueNumber}: edit=({editRc}:{editErr}) comment=({cmtRc}:{cmtErr})");
        var res = $"Labeled #{issueNumber} [{label}] -> {url}";
        _executed[idem] = res;
        return Task.FromResult(res);
    }

    public async Task<string> PushBranchAndOpenPrAsync(
        OrgCallContext ctx, int issueNumber, string branch, string title, string body, string diffHash, CancellationToken ct = default)
    {
        var idem = ctx.IdempotencyKey ?? $"{ctx.CorrelationId}:pr:{issueNumber}:{diffHash}";
        if (_executed.TryGetValue(idem, out var cached)) return cached;

        var dir = pool.EnsureClone(ctx.CorrelationId);
        if (pool.IsSandboxed)
        {
            var diff = await pool.GetSandboxDiffAsync(ctx.CorrelationId, ct);
            var actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(diff)))[..12].ToLowerInvariant();
            if (!string.Equals(actualHash, diffHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Sandbox diff hash mismatch at PR gate: expected {diffHash}, got {actualHash}.");

            var patchFile = Path.Combine(Path.GetTempPath(), $"aorg-patch-{Guid.NewGuid():N}.diff");
            await File.WriteAllTextAsync(patchFile, diff, ct);
            try
            {
                var (applyRc, _, applyErr) = RepoClonePool.Shell("git", ["apply", "--whitespace=nowarn", patchFile], dir);
                if (applyRc != 0) throw new InvalidOperationException($"git apply from sandbox failed: {applyErr}");
            }
            finally { try { File.Delete(patchFile); } catch { } }
        }

        var cleanBranch = $"{pool.RuntimeTag}/{branch.TrimStart('/')}-{diffHash[..Math.Min(6, diffHash.Length)]}"
            .Replace(" ", "-").Replace("..", "-");

        RepoClonePool.Shell("git", ["checkout", "-b", cleanBranch], dir);
        RepoClonePool.Shell("git", ["add", "--", ".", ":(exclude)__pycache__"], dir);
        RepoClonePool.Shell("git", ["commit", "-m", $"{title} (#{issueNumber})"], dir);
        var (pushRc, _, pushErr) = RepoClonePool.Shell("git", ["push", "-u", "origin", cleanBranch], dir);
        if (pushRc != 0) throw new InvalidOperationException($"git push failed: {pushErr}");

        var prBody = $"Closes #{issueNumber}\n\n{body}\n\n---\n- **Runtime**: `{pool.RuntimeTag}` (`.aorg` verified Plane 1 `OrgBundle`)\n- **Verified `diff_hash`**: `{diffHash}` (matched `TestRunner` + cross-vendor `ReviewerAgent`)\n- **Outbox `IdempotencyKey`**: `{idem}`";
        var (prRc, prUrl, prErr) = RepoClonePool.Shell("gh", [
            "pr", "create", "--repo", pool.RepoSlug, "--base", "main", "--head", cleanBranch,
            "--title", $"[{pool.RuntimeTag}] {title}", "--body", prBody
        ], dir);
        if (prRc != 0) throw new InvalidOperationException($"gh pr create failed: {prErr}");

        OpenedPullRequests.Add(prUrl);
        _executed[idem] = prUrl;
        return prUrl;
    }
}

/// <summary>
/// Plane 3 plugin discovered automatically by `aorg viz --tools-assembly .../GitHubSoftwareFactory.dll --opt repo=owner/name`.
/// Hydrates any entered `issue_number` live from GitHub (`gh issue view`) so you can create an issue on GitHub,
/// type its number in `aorg viz`, and watch the factory fix it and open a real PR!
/// </summary>
public sealed class GitHubFactoryToolModule : IOrgToolModule
{
    private RepoClonePool? _pool;

    public IReadOnlyList<IOrgToolAdapter> CreateTools(IReadOnlyDictionary<string, string> options)
    {
        var repo = options.TryGetValue("repo", out var r) && !string.IsNullOrWhiteSpace(r) ? r : "danielgerlag/auto-org-factory-demo";
        _pool = new RepoClonePool(repo, "maf-viz");
        var pool = _pool;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => pool.Dispose();
        return
        [
            AutoOrg.Runtime.Maf.TypedContractBridge.AdaptTool<IGitWorkspaceTool>(new GitWorkspaceToolAdapter(pool)),
            AutoOrg.Runtime.Maf.TypedContractBridge.AdaptTool<ITestRunnerTool>(new TestRunnerToolAdapter(pool)),
            AutoOrg.Runtime.Maf.TypedContractBridge.AdaptTool<IGitHubApiTool>(new GitHubApiToolAdapter(pool))
        ];
    }

    public void AttachSandboxes(AgentSandboxManager sandboxes, SandboxProfileEntry? defaultProfile)
    {
        var profile = sandboxes.TryGetProfile("gh-builder") ?? defaultProfile;
        if (_pool is not null && profile is not null)
            _pool.AttachSandboxes(sandboxes, profile);
    }

    public Task<Dictionary<string, object?>> PrepareInboundPayloadAsync(
        string msgType,
        Dictionary<string, object?> payload,
        IReadOnlyDictionary<string, string> options,
        CancellationToken ct = default)
    {
        if (msgType != nameof(GitHubIssueEvent)) return Task.FromResult(payload);

        int num = 0;
        if (payload.TryGetValue("issue_number", out var rawNum) && int.TryParse(rawNum?.ToString()?.TrimStart('#'), out var parsedNum))
            num = parsedNum;
        else if (payload.TryGetValue("title", out var rawTitle) && int.TryParse(rawTitle?.ToString()?.Trim().TrimStart('#'), out var titleNum))
        {
            num = titleNum;
            payload.Remove("title");
        }
        if (num <= 0) return Task.FromResult(payload);

        var hasTitle = payload.TryGetValue("title", out var t) && !string.IsNullOrWhiteSpace(t?.ToString()) && !t.ToString()!.StartsWith("sample_", StringComparison.Ordinal);
        var hasBody = payload.TryGetValue("body", out var b) && !string.IsNullOrWhiteSpace(b?.ToString()) && !b.ToString()!.StartsWith("sample_", StringComparison.Ordinal);
        if (hasTitle && hasBody) return Task.FromResult(payload);

        // User typed just an `issue_number` in the visualizer -> fetch live title & body from GitHub!
        var repo = options.TryGetValue("repo", out var r) && !string.IsNullOrWhiteSpace(r) ? r : "danielgerlag/auto-org-factory-demo";
        var (rc, json, err) = RepoClonePool.Shell("gh", ["issue", "view", num.ToString(), "--repo", repo, "--json", "number,title,body"], Path.GetTempPath());
        if (rc != 0) throw new InvalidOperationException($"Could not fetch GitHub issue #{num} from {repo}: {err}");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var fetchedTitle = doc.RootElement.GetProperty("title").GetString() ?? "";
        var fetchedBody = doc.RootElement.GetProperty("body").GetString() ?? "";
        payload["issue_id"] = $"GH-{num}";
        payload["issue_number"] = num;
        payload["title"] = fetchedTitle;
        payload["body"] = string.IsNullOrWhiteSpace(fetchedBody) ? fetchedTitle : $"{fetchedTitle}\n\n{fetchedBody}";
        return Task.FromResult(payload);
    }
}
