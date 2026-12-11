using AutoOrg.Core;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.GitHub.Copilot;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Foundry;

/// <summary>
/// Declarative GitHub Copilot SDK harness driver (`provider = "copilot_sdk"` in `[models.tiers.*]`).
/// Enforces `.aorg` capability jailing at BOTH layers:
///   1. `SessionConfig.AvailableTools` restricts the session to the agent's `.aorg`-bound `AIFunction`s (plus any explicit `allow_builtin_tools`).
///   2. `SessionConfig.OnPermissionRequest` fails closed on every unauthorized built-in shell/file/URL/MCP/custom tool call.
///   3. `SessionHooks.OnPreToolUse` hard-stops runaway tool loops at `agent.MaxTurns`.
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

    public async Task<AIAgent> CreateAgentAsync(
        AgentDecl agent,
        ModelTierBinding tierBinding,
        string instructions,
        IList<AITool> boundTools,
        CancellationToken ct = default)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        var sessionConfig = BuildSessionConfig(agent, tierBinding, _binding, _baseDirectory, instructions, boundTools);
        return client.AsAIAgent(
            sessionConfig: sessionConfig,
            ownsClient: false,
            name: agent.Name,
            description: $"AutoOrg agent {agent.Name} (GitHub Copilot SDK)");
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
            var bundledCli = FindBundledCopilotBinary();
            if (bundledCli is not null)
                opts.Connection = RuntimeConnection.ForStdio(bundledCli);
            var token = _binding?.GitHubToken
                        ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                        ?? Environment.GetEnvironmentVariable("GH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                opts.GitHubToken = token.Trim();

            _client = new CopilotClient(opts);
            await _client.StartAsync(ct).ConfigureAwait(false);
            return _client;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static string? FindBundledCopilotBinary()
    {
        var exeName = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        var rid = OperatingSystem.IsMacOS()
            ? (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "osx-arm64" : "osx-x64")
            : OperatingSystem.IsWindows() ? "win-x64"
            : (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64");
        var candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", exeName);
        return File.Exists(candidate) ? candidate : null;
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
        IList<AITool> boundTools)
    {
        var aiFunctions = boundTools.OfType<AIFunctionDeclaration>().ToList();
        var allowedCustomToolNames = new HashSet<string>(aiFunctions.Select(f => f.Name), StringComparer.Ordinal);
        var allowedBuiltinTools = new HashSet<string>(
            tierBinding.AllowBuiltinTools ?? [],
            StringComparer.OrdinalIgnoreCase);

        var availableTools = new List<string>(allowedCustomToolNames);
        foreach (var b in allowedBuiltinTools)
            if (!allowedCustomToolNames.Contains(b)) availableTools.Add(b);

        var sysMode = string.Equals(tierBinding.SystemMessageMode, "append", StringComparison.OrdinalIgnoreCase)
            ? SystemMessageMode.Append
            : SystemMessageMode.Replace;

        int turnsUsed = 0;

        var cfg = new SessionConfig
        {
            Model = string.IsNullOrWhiteSpace(tierBinding.Deployment) ? null : tierBinding.Deployment,
            ReasoningEffort = tierBinding.ReasoningEffort,
            WorkingDirectory = McpToolAdapter.ResolveWorkingDir(copilotBinding?.WorkingDirectory, baseDirectory),
            Tools = aiFunctions,
            AvailableTools = availableTools,
            SystemMessage = new SystemMessageConfig { Mode = sysMode, Content = instructions },
            // Disable unmanaged ambient discovery so `.aorg`'s verified skills/tools remain the single source of truth
            EnableSkills = false,
            EnableConfigDiscovery = false,
            SkipCustomInstructions = true,
            EnableHostGitOperations = allowedBuiltinTools.Contains("git") || allowedBuiltinTools.Contains("shell"),
            OnEvent = ev =>
            {
                if (ev is AssistantTurnStartEvent)
                    Interlocked.Increment(ref turnsUsed);
            },
            OnPermissionRequest = (req, _) =>
            {
#pragma warning disable GHCP001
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

                    // Match Foundry's `OrgHarnessEnforcingChatClient`: enforce hard LLM turn ceiling (`max_turns`),
                    // allowing parallel tool calls within a single turn!
                    if (Volatile.Read(ref turnsUsed) > agent.MaxTurns)
                    {
                        return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
                        {
                            PermissionDecision = "deny",
                            PermissionDecisionReason = $"Exceeded hard .aorg max_turns={agent.MaxTurns} on agent '{agent.Name}'."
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
