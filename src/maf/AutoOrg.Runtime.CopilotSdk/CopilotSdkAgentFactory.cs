using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using AutoOrg.Core;
using Azure.Core;
using Azure.Identity;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.GitHub.Copilot;
using Microsoft.Extensions.AI;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Foundry;

namespace AutoOrg.Runtime.CopilotSdk;

/// <summary>
/// Tracks live turn & token usage for a single Copilot SDK agent activation and cancels the run
/// immediately if `.aorg` `max_turns` or `max_tokens` is exceeded.
/// </summary>
public sealed class CopilotSessionBudgetTracker(int maxTurns, int maxTotalTokens, CancellationTokenSource? cancelOnExceed = null)
{
    private int _turnsUsed;
    private long _inputTokens;
    private long _outputTokens;
    private int _builtInToolCalls;
    private string? _exceededReason;

    public int TurnsUsed => Volatile.Read(ref _turnsUsed);
    public int BuiltInToolCalls => Volatile.Read(ref _builtInToolCalls);
    public long InputTokens => Interlocked.Read(ref _inputTokens);
    public long OutputTokens => Interlocked.Read(ref _outputTokens);
    public long TotalTokens => InputTokens + OutputTokens;
    public string? ExceededReason => Volatile.Read(ref _exceededReason);

    internal void RecordBuiltInToolCall() => Interlocked.Increment(ref _builtInToolCalls);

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
    private readonly OrgRuntimeConfig? _runtimeConfig;
    private readonly Lazy<DefaultAzureCredential> _azureCredential = new(() => new DefaultAzureCredential());
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CopilotClient? _client;

    public CopilotSdkAgentHost(CopilotBindingEntry? binding, string? baseDirectory, OrgRuntimeConfig? runtimeConfig = null)
    {
        _binding = binding;
        _baseDirectory = baseDirectory;
        _runtimeConfig = runtimeConfig;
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
        var byokProvider = BuildByokProviderConfig(tierBinding, _runtimeConfig, _azureCredential);
        var sessionConfig = BuildSessionConfig(agent, tierBinding, _binding, _baseDirectory, instructions, boundTools, budget, compaction, sandboxWorkingDirectory, isRemoteSandbox, byokProvider);
        var aiAgent = client.AsAIAgent(
            sessionConfig: sessionConfig,
            ownsClient: false,
            name: agent.Name,
            description: $"AutoOrg agent {agent.Name} (GitHub Copilot SDK)");
        return (aiAgent, budget);
    }

    public async Task<JudgeExecutionResult> EvaluateJudgeAsync(
        JudgeDecl judge,
        DecisionTierBinding tierBinding,
        IReadOnlyList<object?> evidenceValues,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(tierBinding.Mode) &&
            !string.Equals(tierBinding.Mode, "constrained_token", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Decision tier '{judge.DecisionTier}' uses provider 'copilot_sdk', which only supports mode 'constrained_token' (got '{tierBinding.Mode}').");
        }

        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        var evidenceText = string.Join("\n---\n", evidenceValues.Select(v => v?.ToString() ?? ""));
        var tasks = judge.Questions.Select(q => EvaluateSingleQuestionAsync(client, judge.Name, tierBinding.Deployment, evidenceText, q, ct)).ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return ConstrainedTokenJudge.Aggregate(results, sw);
    }

    private async Task<ConstrainedTokenJudge.SingleQuestionResult> EvaluateSingleQuestionAsync(
        CopilotClient client,
        string judgeName,
        string deployment,
        string evidence,
        JudgeQuestion question,
        CancellationToken ct)
    {
        var (systemPrompt, labels) = ConstrainedTokenJudge.PromptFor("GitHub Copilot SDK", question);
        int inTok = 0, outTok = 0;

        var cfg = new SessionConfig
        {
            Model = string.IsNullOrWhiteSpace(deployment) ? null : deployment,
            WorkingDirectory = McpToolAdapter.ResolveWorkingDir(_binding?.WorkingDirectory, _baseDirectory),
            AvailableTools = [],
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = systemPrompt },
            EnableSkills = false,
            EnableConfigDiscovery = false,
            SkipCustomInstructions = true,
            EnableHostGitOperations = false,
            OnEvent = ev =>
            {
                if (ev is AssistantUsageEvent usage && usage.Data is not null)
                {
                    Interlocked.Add(ref inTok, (int)(usage.Data.InputTokens ?? 0));
                    Interlocked.Add(ref outTok, (int)(usage.Data.OutputTokens ?? 0));
                }
            },
            OnPermissionRequest = (_, _) =>
            {
#pragma warning disable GHCP001
                return Task.FromResult<PermissionDecision>(
                    PermissionDecision.Reject($"AutoOrg judge '{judgeName}' has zero tool permissions."));
#pragma warning restore GHCP001
            }
        };

        try
        {
            var judgeAgent = client.AsAIAgent(
                sessionConfig: cfg,
                ownsClient: false,
                name: $"Judge:{judgeName}:{question.Name}",
                description: $"AutoOrg constrained-token judge {judgeName}");
            var response = await judgeAgent.RunAsync($"<EVIDENCE>\n{evidence}\n</EVIDENCE>", cancellationToken: ct).ConfigureAwait(false);
            return ConstrainedTokenJudge.ParseAnswer(question, response.Text ?? "", labels, inTok, outTok);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ConstrainedTokenJudge.Uncertain(question, $"{question.Name}=ERROR({ex.GetType().Name})", inTok, outTok);
        }
    }

    public static GitHub.Copilot.ProviderConfig? BuildByokProviderConfig(
        ModelTierBinding tierBinding,
        OrgRuntimeConfig? config,
        Lazy<DefaultAzureCredential>? azureCredential = null)
    {
        if (string.IsNullOrWhiteSpace(tierBinding.BackendProvider))
            return null;

        var bp = tierBinding.BackendProvider.Trim().ToLowerInvariant();
        return bp switch
        {
            "foundry" => BuildFoundryByokConfig(tierBinding, config, azureCredential),
            "openrouter" => BuildOpenRouterByokConfig(tierBinding, config),
            "vertex" => BuildVertexByokConfig(tierBinding, config),
            _ => throw new OrgBindingsValidationException(
                $"Model tier '{tierBinding.Deployment}' uses provider='copilot_sdk' with unsupported backend_provider='{tierBinding.BackendProvider}'. " +
                "Supported BYOK values are 'foundry', 'openrouter', and 'vertex'.")
        };
    }

    private static GitHub.Copilot.ProviderConfig BuildFoundryByokConfig(
        ModelTierBinding tierBinding,
        OrgRuntimeConfig? config,
        Lazy<DefaultAzureCredential>? azureCredential)
    {
        var foundryEndpoint = FirstNonEmpty(
            config?.ProviderValue("foundry", "endpoint"),
            Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT"));
        if (string.IsNullOrWhiteSpace(foundryEndpoint))
            throw new InvalidOperationException(
                $"Model tier '{tierBinding.Deployment}' uses provider='copilot_sdk' with backend_provider='foundry', but [foundry].endpoint is empty.");

        var foundryApiKey = config is not null
            ? FoundryAuthentication.ResolveApiKey(config)
            : FirstNonEmpty(Environment.GetEnvironmentVariable("FOUNDRY_API_KEY"));

        var wireApi = string.Equals(tierBinding.Protocol, "responses", StringComparison.OrdinalIgnoreCase)
            ? "responses"
            : "completions";

        var cfg = new GitHub.Copilot.ProviderConfig
        {
            Type = "openai",
            WireApi = wireApi,
            BaseUrl = $"{foundryEndpoint.TrimEnd('/')}/openai/v1",
            ModelId = tierBinding.Deployment
        };

        if (!string.IsNullOrWhiteSpace(foundryApiKey))
        {
            cfg.ApiKey = foundryApiKey;
        }
        else
        {
            var cred = azureCredential ?? new Lazy<DefaultAzureCredential>(() => new DefaultAzureCredential());
#pragma warning disable GHCP001
            cfg.BearerTokenProvider = async _ =>
            {
                var token = await cred.Value.GetTokenAsync(
                    new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]),
                    CancellationToken.None).ConfigureAwait(false);
                return token.Token;
            };
#pragma warning restore GHCP001
        }

        return cfg;
    }

    private static GitHub.Copilot.ProviderConfig BuildOpenRouterByokConfig(ModelTierBinding tierBinding, OrgRuntimeConfig? config)
    {
        var apiKey = FirstNonEmpty(
            config?.ProviderValue("openrouter", "api_key"),
            Environment.GetEnvironmentVariable("OPENROUTER_API_KEY"));
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException(
                $"Model tier '{tierBinding.Deployment}' uses provider='copilot_sdk' with backend_provider='openrouter', " +
                "but neither [openrouter].api_key nor OPENROUTER_API_KEY is set.");

        var endpoint = FirstNonEmpty(
            config?.ProviderValue("openrouter", "endpoint"),
            config?.ProviderValue("openrouter", "base_url"),
            Environment.GetEnvironmentVariable("OPENROUTER_BASE_URL"),
            "https://openrouter.ai/api/v1").TrimEnd('/');

        var siteUrl = FirstNonEmpty(
            config?.ProviderValue("openrouter", "site_url"),
            config?.ProviderValue("openrouter", "http_referer"),
            Environment.GetEnvironmentVariable("OPENROUTER_SITE_URL"));
        var appName = FirstNonEmpty(
            config?.ProviderValue("openrouter", "app_name"),
            config?.ProviderValue("openrouter", "x_title"),
            Environment.GetEnvironmentVariable("OPENROUTER_APP_NAME"),
            "auto-org");

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(siteUrl)) headers["HTTP-Referer"] = siteUrl;
        if (!string.IsNullOrEmpty(appName)) headers["X-Title"] = appName;

        return new GitHub.Copilot.ProviderConfig
        {
            Type = "openai",
            WireApi = "completions",
            BaseUrl = endpoint,
            ApiKey = apiKey,
            ModelId = tierBinding.Deployment,
            Headers = headers.Count > 0 ? headers : null
        };
    }

    private static GitHub.Copilot.ProviderConfig BuildVertexByokConfig(ModelTierBinding tierBinding, OrgRuntimeConfig? config)
    {
        var project = FirstNonEmpty(
            config?.ProviderValue("vertex", "project"),
            Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT"),
            Environment.GetEnvironmentVariable("GCLOUD_PROJECT"));
        var location = FirstNonEmpty(
            config?.ProviderValue("vertex", "location"),
            Environment.GetEnvironmentVariable("GOOGLE_CLOUD_LOCATION"),
            "global");
        var explicitEndpoint = FirstNonEmpty(
            config?.ProviderValue("vertex", "endpoint"),
            Environment.GetEnvironmentVariable("VERTEX_ENDPOINT"));
        var apiKey = FirstNonEmpty(
            config?.ProviderValue("vertex", "api_key"),
            Environment.GetEnvironmentVariable("VERTEX_API_KEY"));

        string baseUrl;
        if (!string.IsNullOrEmpty(explicitEndpoint))
        {
            baseUrl = explicitEndpoint.TrimEnd('/');
        }
        else
        {
            if (string.IsNullOrEmpty(project))
                throw new InvalidOperationException(
                    $"Model tier '{tierBinding.Deployment}' uses provider='copilot_sdk' with backend_provider='vertex', " +
                    "but neither [vertex].project / GOOGLE_CLOUD_PROJECT nor [vertex].endpoint is set.");
            var host = string.Equals(location, "global", StringComparison.OrdinalIgnoreCase)
                ? "https://aiplatform.googleapis.com"
                : $"https://{location}-aiplatform.googleapis.com";
            baseUrl = $"{host}/v1/projects/{project}/locations/{location}/endpoints/openapi";
        }

        // Vertex's OpenAI-compatible endpoint expects `publisher/model` (e.g. `google/gemini-2.5-flash`).
        var modelId = tierBinding.Deployment.Contains('/', StringComparison.Ordinal)
            ? tierBinding.Deployment
            : $"google/{tierBinding.Deployment}";

        var cfg = new GitHub.Copilot.ProviderConfig
        {
            Type = "openai",
            WireApi = "completions",
            BaseUrl = baseUrl,
            ModelId = modelId
        };

        if (!string.IsNullOrEmpty(apiKey))
        {
            cfg.ApiKey = apiKey;
        }
        else
        {
#pragma warning disable GHCP001
            cfg.BearerTokenProvider = async _ => await AcquireGoogleAccessTokenAsync().ConfigureAwait(false);
#pragma warning restore GHCP001
        }

        return cfg;
    }

    private static async Task<string> AcquireGoogleAccessTokenAsync()
    {
        // 1. Try GCE / Cloud Run / GKE metadata server first when running on GCP.
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/token");
            req.Headers.Add("Metadata-Flavor", "Google");
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("access_token", out var tok) && tok.GetString() is { Length: > 0 } s)
                    return s;
            }
        }
        catch
        {
            // Not running on GCP metadata server; fall back to local gcloud ADC.
        }

        // 2. Local developer ADC via `gcloud auth application-default print-access-token`.
        var psi = new ProcessStartInfo("gcloud")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("auth");
        psi.ArgumentList.Add("application-default");
        psi.ArgumentList.Add("print-access-token");
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start 'gcloud' to acquire a Google Cloud access token for Vertex BYOK.");
        var stdout = (await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false)).Trim();
        var stderr = (await proc.StandardError.ReadToEndAsync().ConfigureAwait(false)).Trim();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        if (proc.ExitCode != 0 || string.IsNullOrEmpty(stdout))
            throw new InvalidOperationException(
                $"Failed to acquire Google Cloud access token via 'gcloud auth application-default print-access-token' (exit {proc.ExitCode}): {stderr}");
        return stdout;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            var s = (v ?? "").Trim();
            if (s.Length > 0 && !s.Contains("${", StringComparison.Ordinal))
                return s;
        }
        return "";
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
        bool isRemoteSandbox = false,
        GitHub.Copilot.ProviderConfig? byokProvider = null)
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
            Provider = byokProvider,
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

                    if (!allowedCustomToolNames.Contains(input.ToolName)) tracker.RecordBuiltInToolCall();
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
