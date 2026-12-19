using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AutoOrg.Core;
using SecurityScanner.Contracts;

namespace SecurityScanner;

/// <summary>
/// Manages an isolated per-scan shallow clone of the target GitHub repository (`owner/repo`).
/// </summary>
public sealed class RepoClonePool(string repoSlug) : IDisposable
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", "dist", "build", ".next", "target"
    };

    private readonly ConcurrentDictionary<string, string> _clones = new(StringComparer.Ordinal);

    public string RepoSlug => repoSlug;

    public string EnsureClone(string correlationId)
    {
        if (_clones.TryGetValue(correlationId, out var existing))
            return existing;

        ValidateRepoSlug(repoSlug);

        var safe = new string(correlationId.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        if (safe.Length > 16) safe = safe[..16];
        var folder = $"aorg-secscan-{safe}-{Guid.NewGuid():N}";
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

    public static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var dir in Directory.EnumerateDirectories(current).OrderBy(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                if (SkippedDirs.Contains(name)) continue;
                stack.Push(dir);
            }
            foreach (var file in Directory.EnumerateFiles(current).OrderBy(f => f, StringComparer.Ordinal))
                yield return file;
        }
    }

    public static string? ResolveSafePath(string root, string relativePath)
    {
        var clean = relativePath.Trim().TrimStart('/', '\\');
        if (string.IsNullOrEmpty(clean)) return null;
        var fullRoot = Path.GetFullPath(root);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
            fullRoot += Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, clean));
        return full.StartsWith(fullRoot, StringComparison.Ordinal) ? full : null;
    }

    public static void ValidateRepoSlug(string slug)
    {
        var parts = slug.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !slug.All(c => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
            throw new InvalidOperationException($"Invalid GitHub repository slug '{slug}'. Expected 'owner/repo'.");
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
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{file}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(90_000);
        return (proc.ExitCode, stdoutTask.Result.Trim(), stderrTask.Result.Trim());
    }

    public void Dispose()
    {
        foreach (var dir in _clones.Values)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        _clones.Clear();
    }
}

/// <summary>
/// Plane 3 read-only workspace tool adapter implementing compiler-generated `IRepoWorkspaceTool`.
/// </summary>
public sealed class RepoWorkspaceToolAdapter(RepoClonePool pool) : IRepoWorkspaceTool
{
    private const int MaxListedFiles = 150;
    private const int MaxReadChars = 6_000;
    private const int MaxSearchMatches = 20;
    private const int MaxWorkspaceCallsPerAgent = 8;

    private readonly ConcurrentDictionary<(string CorrelationId, string Caller), int> _callCounts = new();

    private (bool Allowed, int Used) ConsumeBudget(OrgCallContext ctx)
    {
        var key = (ctx.CorrelationId, ctx.CallerPrincipal);
        var used = _callCounts.AddOrUpdate(key, 1, static (_, c) => c + 1);
        return (used <= MaxWorkspaceCallsPerAgent, used);
    }

    private static string WithBudgetNote(string result, int used) =>
        used >= MaxWorkspaceCallsPerAgent
            ? result + $"\n[Budget: {MaxWorkspaceCallsPerAgent}/{MaxWorkspaceCallsPerAgent} workspace calls used — stop exploring and emit your report now.]"
            : result;

    private static string BudgetExceededMessage() =>
        $"Workspace call budget reached ({MaxWorkspaceCallsPerAgent}/{MaxWorkspaceCallsPerAgent}). Stop reading or searching files and immediately emit your report now.";

    public Task<string> ListFilesAsync(OrgCallContext ctx, string repo, CancellationToken ct = default)
    {
        var (allowed, used) = ConsumeBudget(ctx);
        if (!allowed) return Task.FromResult(BudgetExceededMessage());

        var root = pool.EnsureClone(ctx.CorrelationId);
        var files = RepoClonePool.EnumerateSourceFiles(root)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        foreach (var f in files.Take(MaxListedFiles))
            sb.AppendLine(f);
        if (files.Count > MaxListedFiles)
            sb.AppendLine($"... ({files.Count - MaxListedFiles} more files omitted)");

        var output = sb.Length == 0 ? "(empty repository)" : sb.ToString().TrimEnd();
        return Task.FromResult(WithBudgetNote(output, used));
    }

    public Task<string> ReadFileAsync(OrgCallContext ctx, string repo, string path, CancellationToken ct = default)
    {
        var (allowed, used) = ConsumeBudget(ctx);
        if (!allowed) return Task.FromResult(BudgetExceededMessage());

        var root = pool.EnsureClone(ctx.CorrelationId);
        var full = RepoClonePool.ResolveSafePath(root, path);
        if (full is null || !File.Exists(full))
            return Task.FromResult(WithBudgetNote($"Error: file not found: {path}", used));

        var info = new FileInfo(full);
        if (info.Length > 512_000)
            return Task.FromResult(WithBudgetNote($"Error: file '{path}' is {info.Length} bytes (too large to read inline).", used));

        var lines = File.ReadAllLines(full);
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            var entry = $"{i + 1,4}: {lines[i]}";
            if (sb.Length + entry.Length + 1 > MaxReadChars)
            {
                sb.AppendLine($"... (truncated after {i} lines)");
                break;
            }
            sb.AppendLine(entry);
        }
        return Task.FromResult(WithBudgetNote(sb.ToString().TrimEnd(), used));
    }

    public Task<string> SearchCodeAsync(OrgCallContext ctx, string repo, string query, CancellationToken ct = default)
    {
        var (allowed, used) = ConsumeBudget(ctx);
        if (!allowed) return Task.FromResult(BudgetExceededMessage());

        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult(WithBudgetNote("Error: search query cannot be empty.", used));

        var root = pool.EnsureClone(ctx.CorrelationId);
        var matches = new List<string>();

        foreach (var file in RepoClonePool.EnumerateSourceFiles(root))
        {
            var info = new FileInfo(file);
            if (info.Length > 512_000) continue;

            string[] lines;
            try { lines = File.ReadAllLines(file); }
            catch { continue; }

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    var snippet = lines[i].Trim();
                    if (snippet.Length > 120) snippet = snippet[..120] + "...";
                    matches.Add($"{rel}:{i + 1}: {snippet}");
                    if (matches.Count >= MaxSearchMatches)
                        return Task.FromResult(WithBudgetNote(
                            string.Join('\n', matches) + $"\n... (capped at {MaxSearchMatches} matches)", used));
                }
            }
        }

        var output = matches.Count == 0 ? $"No matches for '{query}'." : string.Join('\n', matches);
        return Task.FromResult(WithBudgetNote(output, used));
    }
}

/// <summary>
/// Plane 3 external irreversible tool adapter implementing compiler-generated `IGitHubIssuesTool`.
/// Only `ScanCoordinator` can call this (all agents are statically blocked by `ScannerSafetyPolicy`).
/// </summary>
public sealed class GitHubIssuesToolAdapter(bool dryRun) : IGitHubIssuesTool
{
    private readonly ConcurrentDictionary<string, string> _idempotentResults = new(StringComparer.Ordinal);
    public List<(string Severity, string Title, string Result)> OpenedIssues { get; } = [];

    public Task<string> OpenIssueAsync(
        OrgCallContext ctx, string scanId, string repo, string title, string body, string severity, CancellationToken ct = default)
    {
        var idemKey = string.IsNullOrEmpty(ctx.IdempotencyKey)
            ? $"{scanId}:{repo}:{title}"
            : ctx.IdempotencyKey;

        if (_idempotentResults.TryGetValue(idemKey, out var cached))
            return Task.FromResult(cached);

        RepoClonePool.ValidateRepoSlug(repo);

        var formattedBody = $"""
            {body}

            ---
            *Opened by `auto-org` SecurityScanner (`{scanId}`, severity: `{severity}`).*
            """;

        string result;
        if (dryRun)
        {
            result = $"[DRY-RUN] Would open issue on {repo}: [{severity}] {title}";
        }
        else
        {
            var (rc, stdout, stderr) = RepoClonePool.Shell(
                "gh",
                ["issue", "create", "--repo", repo, "--title", title, "--body", formattedBody],
                Path.GetTempPath());
            if (rc != 0)
                throw new InvalidOperationException($"gh issue create failed on {repo}: {stderr}");
            result = stdout;
        }

        _idempotentResults[idemKey] = result;
        OpenedIssues.Add((severity, title, result));
        return Task.FromResult(result);
    }
}
