using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

public sealed record GitMemoryGraphNodeResult(
    string Id,
    string Label,
    string Kind,
    string Scope,
    string Body,
    string Revision,
    IReadOnlyList<string> Tags,
    IReadOnlyList<(string Label, string TargetId)> Edges);

/// <summary>Opt-in read-only graph traversal and filtered query capability for `memory ... : graph` backends.</summary>
public interface IGraphTraversalCapability
{
    IReadOnlyList<string> QueryFiltered(string? queryText, string? kind = null, string? tag = null, int topK = 5);
    IReadOnlyList<GitMemoryGraphNodeResult> GetNeighbors(string nodeId, string direction = "both", string? edgeLabel = null, int depth = 1);
}

/// <summary>Opt-in graph edge mutation capability for `memory ... : graph` backends (gated by `write` ACL).</summary>
public interface IGraphMutationCapability
{
    string LinkNodes(string fromNodeId, string edgeLabel, string toNodeId);
    string UnlinkNodes(string fromNodeId, string edgeLabel, string toNodeId);
}

/// <summary>Opt-in claim lineage (supersede + review queue) capability for `memory ... : graph` backends.</summary>
public interface IGraphLineageCapability
{
    (string ReplacementNodeId, string Commit) SupersedeNode(string oldNodeId, string newLabel, string newBody, string author, string? sourceUri = null);
    IReadOnlyList<string> ListReviewItems();
}

/// <summary>Opt-in remote Git synchronization capability for `git_memory_graph` stores attached to a GitHub/Git remote.</summary>
public interface IGraphRemoteSyncCapability
{
    string SyncFromRemote();
    (string Status, string Ref, string Commit) PublishOperation(string operationId);
    IReadOnlyList<(string Ref, string Commit)> ListPendingPublications();
}

/// <summary>
/// Concrete `graph` memory backend (`backend = "git_memory_graph"`) powered by `danielgerlag/memory-graph`
/// (Git-backed Markdown labeled directed graph).
/// Opts into all graph capabilities (`IGraphTraversalCapability`, `IGraphMutationCapability`,
/// `IGraphLineageCapability`, `IGraphRemoteSyncCapability`).
/// Supports local stores (`path`), named registries (`store`), and remote GitHub repositories (`remote`, `mode`, `token`, `sync_on_start`, `auto_publish`).
/// Quarantine proposals are stored in an atomic sibling sidecar outside the Git repo so `memory-graph` stays clean.
/// </summary>
public sealed class GitMemoryGraphBackend : IMemoryStoreBackend, IGraphTraversalCapability, IGraphMutationCapability, IGraphLineageCapability, IGraphRemoteSyncCapability
{
    private readonly string _storeDir;
    private readonly string? _namedStore;
    private readonly string? _remoteUrl;
    private readonly string _remoteName;
    private readonly string _remoteMode;
    private readonly string? _token;
    private readonly bool _syncOnStart;
    private readonly bool _autoPublish;
    private readonly string _stagedPath;
    private readonly string _pythonExe;
    private readonly string _scriptPath;
    private readonly string? _scope;
    private readonly string _nodeKind;
    private readonly bool _autoInit;
    private readonly object _lock = new();
    private sealed record Proposal(string Id, string ProposedBy, string Entry, string ObservedAt);
    private readonly List<Proposal> _staged = [];
    private string _committedStaged = "[]";
    private bool _remoteBootstrapped;

    public string StoreName { get; }
    public MemoryKind Kind => MemoryKind.Graph;
    public string Capabilities => "Git graph operations and lineage; durable quarantined proposals; retry-idempotent operation receipts; single-writer curation";
    public string StoreDirectory => _storeDir;
    public string? LastOperationId { get; private set; }
    public string? LastPublishedRef { get; private set; }
    public string BackendDescription => _namedStore is not null
        ? $"git_memory_graph (store={_namedStore}, scope={_scope ?? "all"})"
        : _remoteUrl is not null
            ? $"git_memory_graph ({_storeDir} -> {_remoteUrl} [{_remoteMode}], scope={_scope ?? "all"})"
            : $"git_memory_graph ({_storeDir}, scope={_scope ?? "all"})";

    public GitMemoryGraphBackend(
        string storeName,
        string storeDir,
        string? pythonExe = null,
        string? scriptPath = null,
        string? scope = null,
        string nodeKind = "claim",
        bool autoInit = true,
        string? namedStore = null,
        string? remoteUrl = null,
        string remoteName = "origin",
        string remoteMode = "propose",
        string? token = null,
        bool syncOnStart = true,
        bool autoPublish = false)
    {
        StoreName = storeName;
        _storeDir = Path.GetFullPath(storeDir);
        _namedStore = string.IsNullOrWhiteSpace(namedStore) ? null : namedStore.Trim();
        _remoteUrl = string.IsNullOrWhiteSpace(remoteUrl) ? null : remoteUrl.Trim();
        _remoteName = string.IsNullOrWhiteSpace(remoteName) ? "origin" : remoteName.Trim();
        _remoteMode = string.IsNullOrWhiteSpace(remoteMode) ? "propose" : remoteMode.Trim().ToLowerInvariant();
        _token = string.IsNullOrWhiteSpace(token) ? null : token;
        _syncOnStart = syncOnStart;
        _autoPublish = autoPublish;

        var parent = Path.GetDirectoryName(_storeDir) ?? Directory.GetCurrentDirectory();
        var dirName = Path.GetFileName(_storeDir);
        _stagedPath = Path.Combine(parent, $"{dirName}.staged.{ActorStateCodec.Digest(storeName)}.json");
        (_pythonExe, _scriptPath) = ResolveCliPaths(pythonExe, scriptPath);
        _scope = string.IsNullOrWhiteSpace(scope) ? storeName : scope.Trim();
        _nodeKind = string.IsNullOrWhiteSpace(nodeKind) ? "claim" : nodeKind.Trim();
        _autoInit = autoInit;
        if (File.Exists(_stagedPath))
            _staged.AddRange(JsonSerializer.Deserialize<List<Proposal>>(File.ReadAllText(_stagedPath))!);
        _committedStaged = JsonSerializer.Serialize(_staged);
    }

    public static GitMemoryGraphBackend FromBinding(string storeName, MemoryBindingEntry binding, string baseDirectory)
    {
        var rel = string.IsNullOrWhiteSpace(binding.Path) ? $"data/{storeName}" : binding.Path;
        var fullStore = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(baseDirectory, rel));
        var opts = binding.Options;

        string? ResolveOptPath(string key)
        {
            if (opts is null || !opts.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
                return null;
            if (raw.StartsWith("~/", StringComparison.Ordinal))
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw[2..]);
            if (raw.Contains('/') || raw.Contains('\\'))
                return Path.IsPathRooted(raw) ? raw : Path.GetFullPath(Path.Combine(baseDirectory, raw));
            return raw;
        }

        string? Opt(string key) => opts is not null && opts.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        var py = ResolveOptPath("python");
        var script = ResolveOptPath("script");
        var scope = Opt("scope") ?? storeName;
        var nodeKind = Opt("node_kind") ?? "claim";
        bool autoInit = !string.Equals(Opt("auto_init"), "false", StringComparison.OrdinalIgnoreCase);
        var namedStore = Opt("store");
        var remoteUrl = Opt("remote");
        var remoteName = Opt("remote_name") ?? "origin";
        var remoteMode = Opt("mode") ?? "propose";
        var token = Opt("token");
        bool syncOnStart = !string.Equals(Opt("sync_on_start"), "false", StringComparison.OrdinalIgnoreCase);
        bool autoPublish = string.Equals(Opt("auto_publish"), "true", StringComparison.OrdinalIgnoreCase);

        return new GitMemoryGraphBackend(
            storeName, fullStore, py, script, scope, nodeKind, autoInit,
            namedStore, remoteUrl, remoteName, remoteMode, token, syncOnStart, autoPublish);
    }

    private static (string PythonExe, string ScriptPath) ResolveCliPaths(string? explicitPython, string? explicitScript)
    {
        var envScript = Environment.GetEnvironmentVariable("MEMORY_GRAPH_SCRIPT");
        var envPython = Environment.GetEnvironmentVariable("MEMORY_GRAPH_PYTHON");

        string? script = explicitScript ?? envScript;
        string? py = explicitPython ?? envPython;

        static string? FindPreparedVenvPython(string scriptFile)
        {
            var scriptDir = Path.GetDirectoryName(Path.GetFullPath(scriptFile)) ?? "";
            var skillDir = Path.GetDirectoryName(scriptDir) ?? "";
            var parentDir = Path.GetDirectoryName(skillDir) ?? "";
            string[] pyCandidates =
            [
                Path.Combine(skillDir, ".venv", "bin", "python"),
                Path.Combine(skillDir, ".venv", "Scripts", "python.exe"),
                Path.Combine(parentDir, ".venv", "bin", "python"),
                Path.Combine(parentDir, ".venv", "Scripts", "python.exe")
            ];
            return pyCandidates.FirstOrDefault(File.Exists);
        }

        if (string.IsNullOrWhiteSpace(script))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            [
                Path.Combine(home, ".copilot", "skills", "memory-graph", "scripts", "memory_graph.py"),
                Path.Combine(home, ".copilot", "installed-plugins", "memory-graph-skill", "memory-graph", "skills", "memory-graph", "scripts", "memory_graph.py"),
                Path.Combine(home, ".claude", "skills", "memory-graph", "scripts", "memory_graph.py"),
                Path.Combine(home, ".agents", "skills", "memory-graph", "scripts", "memory_graph.py"),
                Path.Combine(home, "dev", "memory-graph", "memory-graph", "scripts", "memory_graph.py")
            ];
            var existing = candidates.Where(File.Exists).ToList();
            // Prefer an installation with a prepared `.venv` over an unsynced copy
            script = existing.FirstOrDefault(c => FindPreparedVenvPython(c) is not null) ?? existing.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(script))
            throw new InvalidOperationException(
                "Could not locate memory_graph.py. Set `script = \"...\"` in [memories.<Store>] or the MEMORY_GRAPH_SCRIPT environment variable.");

        if (string.IsNullOrWhiteSpace(py))
            py = FindPreparedVenvPython(script) ?? "python3";

        return (py, script);
    }

    private bool IsInitialized() => _namedStore is not null || Directory.Exists(Path.Combine(_storeDir, ".git"));

    private void EnsureReadyForReadLocked()
    {
        if (_remoteUrl is not null && !_remoteBootstrapped)
            EnsureInitializedLocked();
    }

    private void EnsureInitializedLocked()
    {
        if (_namedStore is not null)
        {
            if (_syncOnStart && !_remoteBootstrapped)
            {
                _remoteBootstrapped = true;
                try { RunCli(["fetch"], null); } catch { /* local named store has no remote */ }
            }
            return;
        }

        if (_remoteUrl is not null)
        {
            if (!Directory.Exists(Path.Combine(_storeDir, ".git")))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_storeDir) ?? Directory.GetCurrentDirectory());
                // Try cloning an existing initialized memory-graph remote; if remote is empty, init locally & push main
                var (cloneRc, _) = RunGit(["clone", "--branch", "main", _remoteUrl, _storeDir], workDir: null);
                if (cloneRc != 0)
                {
                    if (!_autoInit)
                        throw new InvalidOperationException($"Failed to clone memory-graph remote '{_remoteUrl}' and auto_init=false.");
                    if (Directory.Exists(_storeDir)) Directory.Delete(_storeDir, recursive: true);
                    RunCli(["init"], null);
                    var (addRc, addErr) = RunGit(["remote", "add", _remoteName, _remoteUrl], _storeDir);
                    if (addRc != 0) throw new InvalidOperationException($"git remote add failed: {addErr}");
                    var (pushRc, pushErr) = RunGit(["push", "-u", _remoteName, "main"], _storeDir);
                    if (pushRc != 0) throw new InvalidOperationException($"git push initial memory-graph main failed: {pushErr}");
                }
            }

            if (!_remoteBootstrapped)
            {
                if (!File.Exists(Path.Combine(_storeDir, ".memory-graph", "remote.json")))
                    RunCli(["attach", "--remote", _remoteName, "--mode", _remoteMode], null);
                if (_syncOnStart)
                    RunCli(["fetch"], null);
                _remoteBootstrapped = true;
            }
            return;
        }

        if (IsInitialized()) return;
        if (!_autoInit)
            throw new InvalidOperationException($"memory-graph store at '{_storeDir}' is not initialized and auto_init=false.");
        Directory.CreateDirectory(Path.GetDirectoryName(_storeDir) ?? Directory.GetCurrentDirectory());
        RunCli(["init"], stdinJson: null);
    }

    public string SyncFromRemote()
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var res = RunCli(["fetch"], null);
            return res["fetched_commit"]?.GetValue<string>() ?? "";
        }
    }

    public (string Status, string Ref, string Commit) PublishOperation(string operationId)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var res = RunCli(["publish", "--operation", operationId], null);
            var status = res["status"]?.GetValue<string>() ?? "";
            var r = res["ref"]?.GetValue<string>() ?? "";
            var c = res["commit"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrWhiteSpace(r)) LastPublishedRef = r;
            return (status, r, c);
        }
    }

    public IReadOnlyList<(string Ref, string Commit)> ListPendingPublications()
    {
        lock (_lock)
        {
            EnsureReadyForReadLocked();
            if (!IsInitialized()) return [];
            var res = RunCli(["status"], null);
            var arr = res["pending"]?.AsArray();
            if (arr is null) return [];
            var list = new List<(string, string)>();
            foreach (var item in arr)
            {
                var r = item?["ref"]?.GetValue<string>();
                var c = item?["commit"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(r) && !string.IsNullOrWhiteSpace(c))
                    list.Add((r, c));
            }
            return list;
        }
    }

    private void MaybeAutoPublishLocked(string opId, JsonObject mutationResult)
    {
        LastOperationId = opId;
        var state = mutationResult["state"]?.GetValue<string>();
        if (_autoPublish && string.Equals(state, "prepared", StringComparison.OrdinalIgnoreCase))
        {
            var pub = RunCli(["publish", "--operation", opId], null);
            LastPublishedRef = pub["ref"]?.GetValue<string>();
        }
    }

    public IReadOnlyList<string> ReadAll()
    {
        lock (_lock)
        {
            EnsureReadyForReadLocked();
            if (!IsInitialized()) return [];
            var args = new List<string> { "find", "--kind", _nodeKind };
            if (!string.IsNullOrWhiteSpace(_scope)) { args.Add("--scope"); args.Add(_scope!); }
            var root = RunCli(args, null);
            return FormatSearchResultsLocked(root, topK: int.MaxValue);
        }
    }

    public IReadOnlyList<string> Query(string queryText, int topK = 5)
        => QueryFiltered(queryText, kind: null, tag: null, topK: topK);

    public IReadOnlyList<string> QueryFiltered(string? queryText, string? kind = null, string? tag = null, int topK = 5)
    {
        if (topK <= 0) return [];
        bool hasQuery = !string.IsNullOrWhiteSpace(queryText);
        bool hasFilter = !string.IsNullOrWhiteSpace(kind) || !string.IsNullOrWhiteSpace(tag);
        if (!hasQuery && !hasFilter)
            return ReadAll().Take(topK).ToList();

        lock (_lock)
        {
            EnsureReadyForReadLocked();
            if (!IsInitialized()) return [];
            var args = new List<string> { "find" };
            if (hasQuery) args.Add(queryText!.Trim());
            if (!string.IsNullOrWhiteSpace(kind)) { args.Add("--kind"); args.Add(kind!.Trim()); }
            if (!string.IsNullOrWhiteSpace(tag)) { args.Add("--tag"); args.Add(tag!.Trim()); }
            if (!string.IsNullOrWhiteSpace(_scope)) { args.Add("--scope"); args.Add(_scope!); }
            var root = RunCli(args, null);
            var formatted = FormatSearchResultsLocked(root, topK);

            // If multi-word phrase had 0 matches, retry distinctive tokens longest-first per memory-graph/SKILL.md
            if (formatted.Count == 0 && hasQuery && queryText!.Contains(' '))
            {
                var words = queryText
                    .Split([' ', '\t', ',', '.', '?', '!'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(w => w.Length >= 3)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(w => w.Length)
                    .Take(5);
                foreach (var word in words)
                {
                    var retryArgs = new List<string> { "find", word };
                    if (!string.IsNullOrWhiteSpace(kind)) { retryArgs.Add("--kind"); retryArgs.Add(kind!.Trim()); }
                    if (!string.IsNullOrWhiteSpace(tag)) { retryArgs.Add("--tag"); retryArgs.Add(tag!.Trim()); }
                    if (!string.IsNullOrWhiteSpace(_scope)) { retryArgs.Add("--scope"); retryArgs.Add(_scope!); }
                    formatted = FormatSearchResultsLocked(RunCli(retryArgs, null), topK);
                    if (formatted.Count > 0) break;
                }
            }
            return formatted;
        }
    }

    public void WriteOrAppend(string? key, string content, string author)
    {
        var label = !string.IsNullOrWhiteSpace(key) ? key.Trim() : DeriveLabel(content);
        CreateNode(label, content, author);
    }

    public (string NodeId, string Commit) CreateNode(
        string label,
        string body,
        string author,
        string? kind = null,
        IEnumerable<string>? tags = null)
        => CreateNodeCore(label, body, author, kind, tags, null, null);

    private (string NodeId, string Commit) CreateNodeCore(string label, string body, string author,
        string? kind, IEnumerable<string>? tags, string? operationId, string? observedAt)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var opId = operationId ?? Guid.NewGuid().ToString("D");
            var tagArr = new JsonArray("auto-org", StoreName);
            if (tags is not null)
                foreach (var t in tags)
                    if (!string.IsNullOrWhiteSpace(t)) tagArr.Add(t);

            var payload = new JsonObject
            {
                ["label"] = label,
                ["kind"] = string.IsNullOrWhiteSpace(kind) ? _nodeKind : kind,
                ["body"] = body,
                ["tags"] = tagArr,
                ["evidence_mode"] = "reported",
                ["sources"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["kind"] = "interaction",
                        ["observed_at"] = observedAt ?? DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        ["ref"] = $"auto-org:{author}"
                    }
                }
            };
            if (!string.IsNullOrWhiteSpace(_scope))
                payload["scope"] = _scope;

            var res = RunCli(["create", "--operation", opId, "--input", "-"], payload.ToJsonString());
            MaybeAutoPublishLocked(opId, res);
            var commit = res["commit"]?.GetValue<string>() ?? "";
            var nodeId = res["receipt"]?["node_ids"]?.AsArray().FirstOrDefault()?.GetValue<string>() ?? "";
            return (nodeId, commit);
        }
    }

    public GitMemoryGraphNodeResult? ShowNode(string nodeId)
    {
        lock (_lock)
        {
            if (!IsInitialized()) return null;
            return ShowNodeLocked(nodeId);
        }
    }

    public string LinkNodes(string fromNodeId, string edgeLabel, string toNodeId)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var current = ShowNodeLocked(fromNodeId)
                ?? throw new KeyNotFoundException($"Node '{fromNodeId}' not found in git_memory_graph store '{StoreName}'.");
            var opId = Guid.NewGuid().ToString("D");
            var payload = new JsonObject
            {
                ["id"] = fromNodeId,
                ["expected_revision"] = current.Revision,
                ["edge"] = new JsonObject
                {
                    ["label"] = edgeLabel,
                    ["to"] = toNodeId
                }
            };
            var res = RunCli(["link", "--operation", opId, "--input", "-"], payload.ToJsonString());
            MaybeAutoPublishLocked(opId, res);
            return res["commit"]?.GetValue<string>() ?? "";
        }
    }

    public string UnlinkNodes(string fromNodeId, string edgeLabel, string toNodeId)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var current = ShowNodeLocked(fromNodeId)
                ?? throw new KeyNotFoundException($"Node '{fromNodeId}' not found in git_memory_graph store '{StoreName}'.");
            var opId = Guid.NewGuid().ToString("D");
            var payload = new JsonObject
            {
                ["id"] = fromNodeId,
                ["expected_revision"] = current.Revision,
                ["edge"] = new JsonObject
                {
                    ["label"] = edgeLabel,
                    ["to"] = toNodeId
                }
            };
            var res = RunCli(["unlink", "--operation", opId, "--input", "-"], payload.ToJsonString());
            MaybeAutoPublishLocked(opId, res);
            return res["commit"]?.GetValue<string>() ?? "";
        }
    }

    public (string ReplacementNodeId, string Commit) SupersedeNode(
        string oldNodeId,
        string newLabel,
        string newBody,
        string author,
        string? sourceUri = null)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var current = ShowNodeLocked(oldNodeId)
                ?? throw new KeyNotFoundException($"Node '{oldNodeId}' not found in git_memory_graph store '{StoreName}'.");
            var opId = Guid.NewGuid().ToString("D");
            var nowIso = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var sources = new JsonArray
            {
                new JsonObject
                {
                    ["kind"] = "interaction",
                    ["observed_at"] = nowIso,
                    ["ref"] = $"auto-org:{author}"
                }
            };
            if (!string.IsNullOrWhiteSpace(sourceUri))
            {
                sources.Add(new JsonObject
                {
                    ["kind"] = "web",
                    ["observed_at"] = nowIso,
                    ["uri"] = sourceUri.Trim(),
                    ["mutable"] = true
                });
            }

            var replacement = new JsonObject
            {
                ["label"] = newLabel,
                ["kind"] = _nodeKind,
                ["body"] = newBody,
                ["tags"] = new JsonArray("auto-org", StoreName),
                ["evidence_mode"] = "reported",
                ["sources"] = sources
            };
            if (!string.IsNullOrWhiteSpace(_scope))
                replacement["scope"] = _scope;

            var payload = new JsonObject
            {
                ["id"] = oldNodeId,
                ["expected_revision"] = current.Revision,
                ["replacement"] = replacement
            };
            var res = RunCli(["supersede", "--operation", opId, "--input", "-"], payload.ToJsonString());
            MaybeAutoPublishLocked(opId, res);
            var commit = res["commit"]?.GetValue<string>() ?? "";
            var newId = res["receipt"]?["generated_ids"]?["replacement"]?.GetValue<string>()
                ?? res["receipt"]?["node_ids"]?.AsArray().FirstOrDefault()?.GetValue<string>()
                ?? "";
            return (newId, commit);
        }
    }

    public IReadOnlyList<string> ListReviewItems()
    {
        lock (_lock)
        {
            if (!IsInitialized()) return [];
            var args = new List<string> { "review" };
            if (!string.IsNullOrWhiteSpace(_scope)) { args.Add("--scope"); args.Add(_scope!); }
            var res = RunCli(args, null);
            var arr = res["results"]?.AsArray();
            if (arr is null) return [];
            var outList = new List<string>();
            foreach (var item in arr)
            {
                var id = item?["id"]?.GetValue<string>() ?? "";
                var label = item?["label"]?.GetValue<string>() ?? "";
                var status = item?["status"]?.GetValue<string>() ?? "";
                outList.Add($"[{status}] {label} (id={id})");
            }
            return outList;
        }
    }

    public IReadOnlyList<GitMemoryGraphNodeResult> GetNeighbors(string nodeId, string direction = "both", string? edgeLabel = null, int depth = 1)
    {
        lock (_lock)
        {
            if (!IsInitialized()) return [];
            var args = new List<string> { "neighbors", nodeId, "--direction", direction, "--depth", depth.ToString() };
            if (!string.IsNullOrWhiteSpace(_scope)) { args.Add("--scope"); args.Add(_scope!); }
            if (!string.IsNullOrWhiteSpace(edgeLabel)) { args.Add("--label"); args.Add(edgeLabel); }

            var res = RunCli(args, null);
            var outList = new List<GitMemoryGraphNodeResult>();
            var arr = res["results"]?.AsArray();
            if (arr is null) return outList;
            foreach (var item in arr)
            {
                var id = item?["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;
                var full = ShowNodeLocked(id);
                if (full is not null) outList.Add(full);
            }
            return outList;
        }
    }

    public void Propose(string content, string author)
    {
        lock (_lock)
        {
            _staged.Add(new(Guid.NewGuid().ToString("D"), author, content, DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")));
            SaveStaged();
        }
    }

    public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged()
    {
        lock (_lock) return _staged.Select(p => (p.ProposedBy, p.Entry)).ToList();
    }

    public void ClearStaged()
    {
        lock (_lock)
        {
            _staged.Clear();
            SaveStaged();
        }
    }

    public int CurateStaged(Func<string, bool>? filter = null)
    {
        int promoted = 0;
        lock (_lock)
        {
            foreach (var proposal in _staged.ToArray())
            {
                var accepted = filter is null || filter(proposal.Entry);
                var index = _staged.IndexOf(proposal);
                if (index >= 0) promoted += CurateStagedAtIndex(index, accepted);
            }
        }
        return promoted;
    }

    public int CurateStagedAtIndex(int index, bool promote)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _staged.Count) return 0;
            var proposal = _staged[index];
            if (promote)
                CreateNodeCore(DeriveLabel(proposal.Entry), proposal.Entry, proposal.ProposedBy, null, null, proposal.Id, proposal.ObservedAt);
            _staged.RemoveAt(index);
            SaveStaged();
            return promote ? 1 : 0;
        }
    }

    public int CurateMatchingStaged(string entry, string curator)
    {
        if (string.Equals(entry, "*", StringComparison.Ordinal)) return CurateStaged();
        lock (_lock)
        {
            var idx = _staged.FindIndex(s => string.Equals(s.Entry, entry, StringComparison.Ordinal));
            if (idx >= 0) return CurateStagedAtIndex(idx, true);
            CreateNode(DeriveLabel(entry), entry, curator);
            return 1;
        }
    }
    private void SaveStaged()
    {
        var next = JsonSerializer.Serialize(_staged);
        try { AtomicFileIO.WriteAllTextAtomic(_stagedPath, next); }
        catch
        {
            _staged.Clear();
            _staged.AddRange(JsonSerializer.Deserialize<List<Proposal>>(_committedStaged)!);
            throw;
        }
        _committedStaged = next;
    }

    private GitMemoryGraphNodeResult? ShowNodeLocked(string nodeId)
    {
        var args = new List<string> { "show", nodeId };
        if (!string.IsNullOrWhiteSpace(_scope)) { args.Add("--scope"); args.Add(_scope!); }
        var res = RunCli(args, null);
        var node = res["node"]?.AsObject();
        if (node is null) return null;

        var tags = node["tags"]?.AsArray().Select(t => t?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() ?? [];
        var edges = new List<(string Label, string TargetId)>();
        if (node["edges"] is JsonArray edgeArr)
        {
            foreach (var e in edgeArr)
            {
                var el = e?["label"]?.GetValue<string>();
                var et = e?["to"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(el) && !string.IsNullOrWhiteSpace(et))
                    edges.Add((el, et));
            }
        }
        return new GitMemoryGraphNodeResult(
            Id: node["id"]?.GetValue<string>() ?? nodeId,
            Label: node["label"]?.GetValue<string>() ?? "",
            Kind: node["kind"]?.GetValue<string>() ?? _nodeKind,
            Scope: node["scope"]?.GetValue<string>() ?? "",
            Body: res["body"]?.GetValue<string>() ?? "",
            Revision: res["revision"]?.GetValue<string>() ?? "",
            Tags: tags,
            Edges: edges);
    }

    private List<string> FormatSearchResultsLocked(JsonObject findRoot, int topK)
    {
        var results = findRoot["results"]?.AsArray();
        if (results is null || results.Count == 0) return [];
        var formatted = new List<string>();
        foreach (var item in results.Take(topK))
        {
            var id = item?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id)) continue;
            var full = ShowNodeLocked(id);
            if (full is null) continue;
            var edgeSuffix = full.Edges.Count > 0
                ? $" [edges: {string.Join(", ", full.Edges.Select(e => $"{e.Label}->{e.TargetId}"))}]"
                : "";
            var text = string.IsNullOrWhiteSpace(full.Body)
                ? $"[{full.Label} | id={full.Id}]{edgeSuffix}"
                : $"[{full.Label} | id={full.Id}] {full.Body}{edgeSuffix}";
            formatted.Add(text);
        }
        return formatted;
    }

    private string? PrepareEphemeralXdgConfig(ProcessStartInfo psi)
    {
        if (string.IsNullOrWhiteSpace(_token)) return null;
        var tmpXdg = Path.Combine(Path.GetTempPath(), $"aorg_mg_xdg_{Guid.NewGuid():N}");
        var gitDir = Path.Combine(tmpXdg, "git");
        Directory.CreateDirectory(gitDir);
        // Helper reads token ONLY from child-process env var AORG_MG_TOKEN; token is never written to disk or URLs!
        var helperLine = OperatingSystem.IsWindows()
            ? "\thelper = !cmd /c \"echo username=x-access-token& echo password=%AORG_MG_TOKEN%\""
            : "\thelper = !sh -c 'printf \"username=x-access-token\\npassword=%s\\n\" \"$AORG_MG_TOKEN\"'";
        File.WriteAllText(Path.Combine(gitDir, "config"), $"[credential]\n{helperLine}\n", Encoding.UTF8);
        psi.Environment["XDG_CONFIG_HOME"] = tmpXdg;
        psi.Environment["AORG_MG_TOKEN"] = _token;
        return tmpXdg;
    }

    private (int ExitCode, string Output) RunGit(IReadOnlyList<string> gitArgs, string? workDir)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workDir)) psi.WorkingDirectory = workDir;
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in gitArgs) psi.ArgumentList.Add(a);

        var tmpXdg = PrepareEphemeralXdgConfig(psi);
        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
            var stdoutTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
            var stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());
            if (!proc.WaitForExit(60_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (-1, "git timed out after 60s");
            }
            var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            var stderr = stderrTask.GetAwaiter().GetResult().Trim();
            return (proc.ExitCode, string.IsNullOrEmpty(stderr) ? stdout : stderr);
        }
        finally
        {
            if (tmpXdg is not null) try { Directory.Delete(tmpXdg, recursive: true); } catch { }
        }
    }

    private JsonObject RunCli(IReadOnlyList<string> subArgs, string? stdinJson)
    {
        var psi = new ProcessStartInfo(_pythonExe)
        {
            RedirectStandardInput = stdinJson is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(_scriptPath);
        if (_namedStore is not null)
        {
            psi.ArgumentList.Add("--store");
            psi.ArgumentList.Add(_namedStore);
        }
        else
        {
            psi.ArgumentList.Add("--root");
            psi.ArgumentList.Add(_storeDir);
        }
        foreach (var a in subArgs) psi.ArgumentList.Add(a);

        var tmpXdg = PrepareEphemeralXdgConfig(psi);
        try
        {
            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start memory-graph CLI: {_pythonExe} {_scriptPath}");

            var stdoutTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
            var stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());

            if (stdinJson is not null)
            {
                proc.StandardInput.Write(stdinJson);
                proc.StandardInput.Flush();
                proc.StandardInput.Close();
            }

            if (!proc.WaitForExit(60_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"memory-graph CLI timed out after 60s running '{string.Join(' ', subArgs)}'.");
            }

            var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            var stderr = stderrTask.GetAwaiter().GetResult().Trim();

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"memory-graph CLI failed (exit={proc.ExitCode}): {(string.IsNullOrEmpty(stdout) ? stderr : stdout)}");

            var parsed = JsonNode.Parse(stdout)?.AsObject()
                ?? throw new InvalidOperationException($"memory-graph CLI returned non-JSON output: {stdout}");
            if (parsed["error"] is JsonObject errObj)
                throw new InvalidOperationException($"memory-graph error: {errObj["message"]?.GetValue<string>() ?? errObj.ToJsonString()}");
            return parsed;
        }
        finally
        {
            if (tmpXdg is not null) try { Directory.Delete(tmpXdg, recursive: true); } catch { }
        }
    }

    private static string DeriveLabel(string content)
    {
        var firstLine = content.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "Memory Entry";
        return firstLine.Length <= 80 ? firstLine : firstLine[..77] + "...";
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        return sb.ToString();
    }
}
