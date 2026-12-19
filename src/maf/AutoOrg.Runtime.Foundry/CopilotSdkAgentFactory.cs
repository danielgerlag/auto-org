using AutoOrg.Core;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.GitHub.Copilot;
using Microsoft.Extensions.AI;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Runtime.Foundry;

/// <summary>
/// Tracks live turn & token usage for a single Copilot SDK agent activation and cancels the run
/// immediately if `.aorg` `max_turns` or `max_tokens` is exceeded.
/// </summary>
public sealed class CopilotSessionBudgetTracker(int maxTurns, int maxTotalTokens, CancellationTokenSource? cancelOnExceed = null)
{
    private int _turnsUsed;
    private long _inputTokens;
    private long _outputTokens;
    private string? _exceededReason;

    public int TurnsUsed => Volatile.Read(ref _turnsUsed);
    public long InputTokens => Interlocked.Read(ref _inputTokens);
    public long OutputTokens => Interlocked.Read(ref _outputTokens);
    public long TotalTokens => InputTokens + OutputTokens;
    public string? ExceededReason => Volatile.Read(ref _exceededReason);

    internal void RecordTurnStart()
    {
        if (Interlocked.Increment(ref _turnsUsed) > maxTurns)
            Trip($"exceeded hard max_turns={maxTurns}");
    }

    internal void RecordUsage(long inputDelta, long outputDelta)
    {
        if (inputDelta > 0) Interlocked.Add(ref _inputTokens, inputDelta);
        if (outputDelta > 0) Interlocked.Add(ref _outputTokens, outputDelta);
        var total = TotalTokens;
        if (total > maxTotalTokens)
            Trip($"exceeded hard token budget={maxTotalTokens} (used={total})");
    }

    private void Trip(string reason)
    {
        if (Interlocked.CompareExchange(ref _exceededReason, reason, null) is null)
        {
            try { cancelOnExceed?.Cancel(); } catch { }
        }
    }
}

/// <summary>
/// Declarative GitHub Copilot SDK harness driver (`provider = "copilot_sdk"` in `[models.tiers.*]`).
/// Enforces `.aorg` capability jailing at BOTH layers:
///   1. `SessionConfig.AvailableTools` restricts the session to the agent's `.aorg`-bound `AIFunctionDeclaration`s (plus expanded `allow_builtin_tools`).
///   2. `SessionConfig.OnPermissionRequest` fails closed on every unauthorized built-in shell/file/URL/MCP/custom tool call.
///   3. `SessionConfig.OnEvent` + `SessionHooks.OnPreToolUse` hard-stop runaway tool/text loops at `agent.MaxTurns` and `agent.MaxTokens`.
/// </summary>
public sealed class CopilotSdkAgentHost : IAsyncDisposable
{
    private readonly CopilotBindingEntry? _binding;
    private readonly string? _baseDirectory;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CopilotClient? _client;

    public CopilotSdkAgentHost(CopilotBindingEntry? binding, string? baseDirectory)
    {
        _binding = binding;
        _baseDirectory = baseDirectory;
    }

    public async Task<(AIAgent Agent, CopilotSessionBudgetTracker Budget)> CreateAgentAsync(
        AgentDecl agent,
        ModelTierBinding tierBinding,
        string instructions,
        IList<AITool> boundTools,
        int maxTotalTokens,
        CancellationTokenSource? cancelOnExceed = null,
        CompactionBindingEntry? compaction = null,
        CancellationToken ct = default,
        string? sandboxWorkingDirectory = null,
        bool isRemoteSandbox = false)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        var budget = new CopilotSessionBudgetTracker(agent.MaxTurns, maxTotalTokens, cancelOnExceed);
        var sessionConfig = BuildSessionConfig(agent, tierBinding, _binding, _baseDirectory, instructions, boundTools, budget, compaction, sandboxWorkingDirectory, isRemoteSandbox);
        var aiAgent = client.AsAIAgent(
            sessionConfig: sessionConfig,
            ownsClient: false,
            name: agent.Name,
            description: $"AutoOrg agent {agent.Name} (GitHub Copilot SDK)");
        return (aiAgent, budget);
    }

    private async Task<CopilotClient> EnsureClientAsync(CancellationToken ct)
    {
        if (_client is not null) return _client;
        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null) return _client;
            var opts = new CopilotClientOptions
            {
                WorkingDirectory = McpToolAdapter.ResolveWorkingDir(_binding?.WorkingDirectory, _baseDirectory),
                UseLoggedInUser = _binding?.UseLoggedInUser ?? true
            };
            var cliPath = !string.IsNullOrWhiteSpace(_binding?.CliPath)
                ? McpToolAdapter.ExpandPathTokens(_binding.CliPath, _baseDirectory)
                : FindBundledCopilotBinary();
            if (!string.IsNullOrWhiteSpace(cliPath))
                opts.Connection = RuntimeConnection.ForStdio(cliPath);
            var token = _binding?.GitHubToken
                        ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                        ?? Environment.GetEnvironmentVariable("GH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                opts.GitHubToken = token.Trim();

            var candidate = new CopilotClient(opts);
            try
            {
                await candidate.StartAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                try { await candidate.DisposeAsync().ConfigureAwait(false); } catch { }
                throw;
            }
            _client = candidate;
            return _client;
        }
        finally
        {
            _initLock.Release();
        }
    }

    internal static string? FindBundledCopilotBinary()
    {
        var exeName = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        var rid = OperatingSystem.IsMacOS()
            ? (arch == System.Runtime.InteropServices.Architecture.Arm64 ? "osx-arm64" : "osx-x64")
            : OperatingSystem.IsWindows()
                ? (arch == System.Runtime.InteropServices.Architecture.Arm64 ? "win-arm64" : "win-x64")
                : (arch == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64");
        var candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", exeName);
        return File.Exists(candidate) ? candidate : null;
    }

    internal static HashSet<string> ExpandBuiltinToolAliases(IEnumerable<string>? rawAliases)
    {
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rawAliases is null) return expanded;
        foreach (var raw in rawAliases)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var key = raw.Trim();
            expanded.Add(key);
            switch (key.ToLowerInvariant())
            {
                case "shell":
                case "bash":
                    foreach (var n in new[] { "shell", "bash", "powershell", "read_bash", "write_bash", "stop_bash" })
                        expanded.Add(n);
                    break;
                case "read":
                case "view":
                    foreach (var n in new[] { "read", "view", "glob", "grep" })
                        expanded.Add(n);
                    break;
                case "write":
                case "edit":
                    foreach (var n in new[] { "write", "edit", "create" })
                        expanded.Add(n);
                    break;
                case "url":
                case "web_fetch":
                    foreach (var n in new[] { "url", "web_fetch", "web_search" })
                        expanded.Add(n);
                    break;
            }
        }
        return expanded;
    }

    /// <summary>
    /// Builds a strictly capability-jailed `GitHub.Copilot.SessionConfig` for an `.aorg` agent.
    /// Exposed as public static for deterministic unit verification without spawning a live Copilot CLI process.
    /// </summary>
    public static SessionConfig BuildSessionConfig(
        AgentDecl agent,
        ModelTierBinding tierBinding,
        CopilotBindingEntry? copilotBinding,
        string? baseDirectory,
        string instructions,
        IList<AITool> boundTools,
        CopilotSessionBudgetTracker? budget = null,
        CompactionBindingEntry? compaction = null,
        string? sandboxWorkingDirectory = null,
        bool isRemoteSandbox = false)
    {
        var tracker = budget ?? new CopilotSessionBudgetTracker(agent.MaxTurns, agent.MaxTokens ?? 250_000);
        var aiFunctions = boundTools.OfType<AIFunctionDeclaration>().ToList();
        var allowedCustomToolNames = new HashSet<string>(aiFunctions.Select(f => f.Name), StringComparer.Ordinal);
        var allowedBuiltinTools = ExpandBuiltinToolAliases(tierBinding.AllowBuiltinTools);
        var hasSandbox = isRemoteSandbox || !string.IsNullOrWhiteSpace(sandboxWorkingDirectory);
        if (hasSandbox)
        {
            // When bound to ANY portable sandbox (local_dir or remote/container), deny host shell/file/git builtins
            // so every workspace & shell action executes exclusively through the jailed `sandbox_*` tools.
            foreach (var hostBuiltin in new[] { "shell", "bash", "powershell", "read_bash", "write_bash", "stop_bash", "read", "view", "write", "edit", "create", "glob", "grep", "git" })
                allowedBuiltinTools.Remove(hostBuiltin);
        }

        var availableTools = new List<string>(allowedCustomToolNames);
        foreach (var b in allowedBuiltinTools)
            if (!allowedCustomToolNames.Contains(b)) availableTools.Add(b);

        var sysMode = string.Equals(tierBinding.SystemMessageMode, "append", StringComparison.OrdinalIgnoreCase)
            ? SystemMessageMode.Append
            : SystemMessageMode.Replace;

        InfiniteSessionConfig? infiniteSessions = null;
        if (compaction is not null)
        {
            infiniteSessions = string.Equals(compaction.Strategy, "none", StringComparison.OrdinalIgnoreCase)
                ? new InfiniteSessionConfig { Enabled = false }
                : new InfiniteSessionConfig
                {
                    Enabled = true,
                    BackgroundCompactionThreshold = compaction.TriggerRatio,
                    BufferExhaustionThreshold = Math.Min(0.98, Math.Max(compaction.TriggerRatio + 0.12, 0.92))
                };
        }

        var cfg = new SessionConfig
        {
            Model = string.IsNullOrWhiteSpace(tierBinding.Deployment) ? null : tierBinding.Deployment,
            ReasoningEffort = tierBinding.ReasoningEffort,
            WorkingDirectory = !string.IsNullOrWhiteSpace(sandboxWorkingDirectory)
                ? sandboxWorkingDirectory
                : McpToolAdapter.ResolveWorkingDir(copilotBinding?.WorkingDirectory, baseDirectory),
            Tools = aiFunctions,
            AvailableTools = availableTools,
            SystemMessage = new SystemMessageConfig { Mode = sysMode, Content = instructions },
            InfiniteSessions = infiniteSessions,
            // Disable unmanaged ambient discovery so `.aorg`'s verified skills/tools remain the single source of truth
            EnableSkills = false,
            EnableConfigDiscovery = false,
            SkipCustomInstructions = true,
            EnableHostGitOperations = !hasSandbox && (allowedBuiltinTools.Contains("git") || allowedBuiltinTools.Contains("shell")),
            OnEvent = ev =>
            {
                if (ev is AssistantTurnStartEvent)
                {
                    tracker.RecordTurnStart();
                }
                else if (ev is AssistantUsageEvent usage && usage.Data is not null)
                {
                    tracker.RecordUsage((long)(usage.Data.InputTokens ?? 0), (long)(usage.Data.OutputTokens ?? 0));
                }
            },
            OnPermissionRequest = (req, _) =>
            {
#pragma warning disable GHCP001
                if (tracker.ExceededReason is string exceeded)
                    return Task.FromResult(PermissionDecision.Reject($"AutoOrg harness ceiling: {exceeded}"));

                if (req is PermissionRequestCustomTool custom)
                {
                    return Task.FromResult(allowedCustomToolNames.Contains(custom.ToolName)
                        ? PermissionDecision.ApproveOnce()
                        : PermissionDecision.Reject($"AutoOrg capability jail denied undeclared custom tool '{custom.ToolName}' for agent '{agent.Name}'."));
                }

                bool allowedBuiltin = req switch
                {
                    PermissionRequestShell => allowedBuiltinTools.Contains("shell") || allowedBuiltinTools.Contains("bash"),
                    PermissionRequestRead => allowedBuiltinTools.Contains("read") || allowedBuiltinTools.Contains("view"),
                    PermissionRequestWrite => allowedBuiltinTools.Contains("write") || allowedBuiltinTools.Contains("edit"),
                    PermissionRequestUrl => allowedBuiltinTools.Contains("url") || allowedBuiltinTools.Contains("web_fetch"),
                    PermissionRequestMcp mcp => allowedBuiltinTools.Contains(mcp.ToolName) || allowedBuiltinTools.Contains($"mcp:{mcp.ServerName}"),
                    _ => false
                };

                return Task.FromResult(allowedBuiltin
                    ? PermissionDecision.ApproveOnce()
                    : PermissionDecision.Reject(
                        $"AutoOrg capability jail denied built-in '{req.Kind}' permission for agent '{agent.Name}'. " +
                        "Declare it as an .aorg tool or opt in via `allow_builtin_tools` in bindings."));
#pragma warning restore GHCP001
            },
            Hooks = new SessionHooks
            {
                OnPreToolUse = (input, _) =>
                {
                    if (!allowedCustomToolNames.Contains(input.ToolName) && !allowedBuiltinTools.Contains(input.ToolName))
                    {
                        return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
                        {
                            PermissionDecision = "deny",
                            PermissionDecisionReason = $"Tool '{input.ToolName}' is not permitted by AutoOrg spec for agent '{agent.Name}'."
                        });
                    }

                    if (tracker.ExceededReason is string exceeded)
                    {
                        return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
                        {
                            PermissionDecision = "deny",
                            PermissionDecisionReason = $"Exceeded hard .aorg harness ceiling on agent '{agent.Name}': {exceeded}."
                        });
                    }

                    if (agent.MaxTurns >= 2
                        && tracker.TurnsUsed >= agent.MaxTurns
                        && allowedCustomToolNames.Any(OrgHarnessEnforcingChatClient.IsTerminalActionTool)
                        && !OrgHarnessEnforcingChatClient.IsTerminalActionTool(input.ToolName))
                    {
                        return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
                        {
                            PermissionDecision = "deny",
                            PermissionDecisionReason = "Final turn reached: stop calling exploratory tools and emit your required output message now."
                        });
                    }

                    return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput { PermissionDecision = "allow" });
                }
            }
        };

        return cfg;
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
        _initLock.Dispose();
    }
}
