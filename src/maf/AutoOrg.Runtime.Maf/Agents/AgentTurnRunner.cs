using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Runs one agent turn: admits it, serializes and deduplicates it, binds its sandbox, runs the model, saves the session
/// and settles usage, failures and escalations before its emits are delivered.
/// </summary>
internal sealed class AgentTurnRunner(
    string orgName,
    OrgRuntimeConfig config,
    ModelDriverSet drivers,
    IAgentThreadStore threadStore,
    AgentSandboxManager? sandboxes,
    AgentToolbox toolbox,
    PromptBuilder prompts,
    BudgetGate budget,
    ReceiverWaitMeter waits,
    OrgEventLog events)
{
    private const int DefaultMaxTokens = 250_000;
    private readonly AgentThreads _threads = new(threadStore, waits);
    private readonly Dictionary<string, Func<AgentCapabilityShell, AIAgent>> _externalAgents = new(StringComparer.Ordinal);
    private readonly RecentKeys _seenEnvelopes = new(4096);

    public IThreadCompactor? ThreadCompactor { get; set; }

    /// <summary>Uses <paramref name="factory"/> instead of a model driver for this agent.</summary>
    public void RegisterExternalAgent(string agentName, Func<AgentCapabilityShell, AIAgent> factory)
        => _externalAgents[agentName] = factory;

    /// <summary>The conversation lock this activation will wait for, so ingress can shed it before any budget or model work.</summary>
    public (string Name, bool IsBusy)? FindConversationLock(AgentActivation activation)
        => activation.Agent.Receives.Contains(activation.MsgType) ? _threads.FindConversationLock(activation) : null;

    /// <summary>
    /// Runs the turn and returns its <see cref="InboxOutcome"/>. <paramref name="ingressWait"/> is given up once the
    /// conversation lock is held.
    /// </summary>
    public async Task<string> RunAsync(
        AgentActivation activation, IAgentTurnDelivery delivery, IDisposable? ingressWait, CancellationToken ct)
    {
        var agent = activation.Agent;
        var corrId = activation.CorrelationId;
        if (!agent.Receives.Contains(activation.MsgType))
            throw new OrgSecurityViolationException(
                $"OrgFabric Routing ACL Deny: Agent '{agent.Name}' does not accept message '{activation.MsgType}'.");

        if (!budget.AuthorizeStepCap(corrId, agent)) return InboxOutcome.AgentCompleted;
        await using var turnBudget = await budget.TryBeginAgentTurnAsync(corrId, agent, ct).ConfigureAwait(false);
        if (turnBudget is null) return InboxOutcome.BudgetExceeded;

        var turn = Prepare(activation, delivery, turnBudget);
        if (!string.IsNullOrEmpty(activation.EnvelopeId) && !_seenEnvelopes.TryAdd($"{agent.Name}\0{activation.EnvelopeId}"))
            OrgTelemetry.AgentReruns.Add(1,
                new KeyValuePair<string, object?>("org.name", orgName),
                new KeyValuePair<string, object?>("org.agent", agent.Name));

        // The span covers delivery of the emits too, so their spans nest under this turn.
        using var activity = StartActivity(turn);
        turn.Activity = activity;
        events.EmitNodeStatus(corrId, agent.Name, "active", activation.ThreadKey is { } threadKey
            ? $"Thinking ({turn.Tier.Deployment} · thread={threadKey})..."
            : $"Thinking ({turn.Tier.Deployment})...");

        var clock = Stopwatch.StartNew();
        bool ran;
        try { ran = await RunLockedAsync(turn, ingressWait, ct).ConfigureAwait(false); }
        finally { await turnBudget.SettleReservationAsync(turn.InputTokens, turn.OutputTokens).ConfigureAwait(false); }
        if (!ran) return InboxOutcome.DuplicateIgnored;
        clock.Stop();

        turn.CapReason ??= turn.Use.CapReason;
        turnBudget.Complete(turn.InputTokens, turn.OutputTokens, turn.Use.BudgetBreachRecorded);
        RecordRun(turn, clock.ElapsedMilliseconds);

        // Transient throttling/availability errors inside a durable actor outbox with zero side effects must propagate
        // so the batch is retried or dead-lettered instead of acknowledged with the turn silently dropped.
        if (turn.Error is { } error && delivery.RetriesFailedTurn && ModelErrors.IsTransient(error)
            && !turn.Use.Emitted && turn.Use.Calls == 0)
            ExceptionDispatchInfo.Capture(error).Throw();
        EscalateIfUnfinished(turn);

        bool markAfterDelivery = turn.Completed && delivery.HasHeldEmits;
        await delivery.ReleaseTargetAndDeliverEmitsAsync(ct).ConfigureAwait(false);
        if (markAfterDelivery) await _threads.MarkProcessedAsync(activation, ct).ConfigureAwait(false);
        return InboxOutcome.AgentCompleted;
    }

    private Turn Prepare(AgentActivation activation, IAgentTurnDelivery delivery, AgentTurnBudget turnBudget)
    {
        var agent = activation.Agent;
        if (!config.TryResolveModelTier(agent.ModelTier, out var tier))
            throw new InvalidOperationException($"Missing ModelTier binding for '{agent.ModelTier}'.");
        var use = new AgentToolUse();
        return new Turn
        {
            Activation = activation,
            Delivery = delivery,
            Budget = turnBudget,
            Tier = tier,
            Use = use,
            Compaction = config.ResolveCompaction(agent.Name),
            Driver = _externalAgents.ContainsKey(agent.Name) ? null : drivers.Find(ModelDriverSet.EffectiveProvider(tier.Provider)),
            UserPrompt = PromptBuilder.BuildUserPrompt(activation)
        };
    }

    private Activity? StartActivity(Turn turn)
    {
        var activity = OrgTelemetry.Source.StartActivity("org.agent");
        activity?.SetTag("org.name", orgName);
        activity?.SetTag("org.law_sha256", turn.Activation.LawSha256);
        activity?.SetTag("org.correlation_id", turn.Activation.CorrelationId);
        activity?.SetTag("org.agent", turn.Agent.Name);
        activity?.SetTag("org.model", turn.Tier.Deployment);
        activity?.SetTag("org.provider", turn.Tier.Provider);
        activity?.SetTag("org.msg_type", turn.Activation.MsgType);
        return activity;
    }

    /// <summary>Everything that happens under the turn's thread lock. Returns false when the envelope was already processed.</summary>
    private async Task<bool> RunLockedAsync(Turn turn, IDisposable? ingressWait, CancellationToken ct)
    {
        AgentThread? thread = null;
        IAsyncDisposable? workspaceLock = null;
        IDisposable? workspaceOwnership = null;
        SandboxClaim? activeSandbox = null;
        try
        {
            thread = await _threads.EnterAsync(turn.Activation, ingressWait, ct).ConfigureAwait(false);

            // Check for a duplicate before acquiring a sandbox or preparing a model.
            if (await thread.LoadProcessedAsync(ct).ConfigureAwait(false))
            {
                events.RecordFlight(turn.CorrelationId, $"Agent:{turn.Agent.Name}", "AGENT_DUPLICATE_IGNORED",
                    $"env={turn.Activation.EnvelopeId} thread={turn.Activation.ThreadKey ?? "stateless"}");
                return false;
            }

            // Not before the thread lock: an upgrade during that wait may have revoked memory this turn would read.
            turn.Tools = toolbox.Build(new AgentToolContext(turn.Activation, turn.Use, turn.Delivery));
            turn.Instructions = prompts.BuildInstructions(turn.Activation);

            if (sandboxes is not null && FindSandbox(turn.Activation) is { } claim)
            {
                if (claim.NeedsWorkspaceLock)
                    workspaceLock = await sandboxes.AcquireDistributedLockAsync(claim.Owner, claim.Key, ct).ConfigureAwait(false);
                // Ownership is async-local: mark it here, not in a helper that is awaited, so the model run below sees it.
                workspaceOwnership = sandboxes.MarkOwnershipLockHeld(claim.Owner, claim.Key);
                activeSandbox = claim;
                sandboxes.BeginTurn(claim.Owner, claim.Key);
                var acquired = await sandboxes.AcquireAsync(claim.Owner, claim.Key, claim.Profile, ct).ConfigureAwait(false);
                BindSandbox(turn, new ActiveCallerSandbox(acquired.Sandbox, claim.Owner, claim.Key, claim.Profile));
            }

            await PrepareModelAsync(turn, ct).ConfigureAwait(false);
            if (turn.Model is { } model)
            {
                var session = await RunModelAsync(turn, model, thread, ct).ConfigureAwait(false);
                if (turn.Completed) await SaveAsync(turn, model, session, thread, ct).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            if (activeSandbox is not null && sandboxes is not null)
                await sandboxes.EndTurnAsync(activeSandbox.Owner, activeSandbox.Key, CancellationToken.None).ConfigureAwait(false);
            workspaceOwnership?.Dispose();
            await ReleaseQuietlyAsync(workspaceLock).ConfigureAwait(false);
            await ReleaseQuietlyAsync(turn.Model as IAsyncDisposable).ConfigureAwait(false);
            if (turn.Prepared?.Release is { } release)
            {
                try { await release().ConfigureAwait(false); } catch { }
            }
            await ReleaseQuietlyAsync(thread).ConfigureAwait(false);
        }
    }

    private static async Task ReleaseQuietlyAsync(IAsyncDisposable? resource)
    {
        if (resource is null) return;
        try { await resource.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private SandboxClaim? FindSandbox(AgentActivation activation)
    {
        var agentName = activation.Agent.Name;
        if (config.ResolveSandboxProfile(agentName) is not { } profile) return null;
        var workspace = config.ResolveAgentSandboxBinding(agentName)?.SandboxWorkspace;
        if (string.IsNullOrWhiteSpace(workspace))
        {
            // Stateless agents get a sandbox per envelope, so concurrent envelopes in one correlation never race.
            var key = activation.ThreadKey
                ?? (string.IsNullOrEmpty(activation.EnvelopeId) ? activation.CorrelationId : activation.EnvelopeId);
            return new SandboxClaim(agentName, key, profile, NeedsWorkspaceLock: false);
        }
        // A named workspace is keyed by thread or correlation, so actors and sibling agents resolve the same lease. The
        // thread lock already covers it only when the agent's own name is the workspace.
        var owner = workspace.Trim();
        return new SandboxClaim(owner, activation.ThreadKey ?? activation.CorrelationId, profile,
            NeedsWorkspaceLock: activation.ThreadKey is null || !string.Equals(owner, agentName, StringComparison.Ordinal));
    }

    private void BindSandbox(Turn turn, ActiveCallerSandbox bound)
    {
        turn.Use.CallerSandbox = bound;
        turn.Tools.AddRange(toolbox.BuildSandboxTools(turn.Activation, bound));
        turn.Instructions += PromptBuilder.SandboxInstructions(bound);
    }

    private async Task PrepareModelAsync(Turn turn, CancellationToken ct)
    {
        var agent = turn.Agent;
        try
        {
            if (_externalAgents.TryGetValue(agent.Name, out var factory))
            {
                var chat = drivers.TryCreateChatClient(turn.Tier);
                turn.Model = factory(new AgentCapabilityShell(
                    agent.Name, turn.CorrelationId, agent.MaxTurns, agent.EscalatesToRole, turn.Instructions,
                    turn.Tools, chat is not null ? WrapWithHarness(turn, chat) : null));
                return;
            }

            var sandbox = turn.Use.CallerSandbox?.Sandbox;
            bool isRemote = sandbox is not null && !string.Equals(sandbox.Backend, "local_dir", StringComparison.OrdinalIgnoreCase);
            turn.Prepared = await turn.Driver!.PrepareAgentAsync(new ModelAgentRequest
            {
                Agent = agent,
                Tier = turn.Tier,
                Instructions = turn.Instructions,
                Tools = turn.Tools,
                MaxTurns = agent.MaxTurns,
                MaxTotalTokens = agent.MaxTokens ?? DefaultMaxTokens,
                Compaction = turn.Compaction,
                Config = config,
                SandboxWorkingDirectory = isRemote ? null : sandbox?.Workdir,
                IsRemoteSandbox = isRemote,
                CancellationToken = ct,
                Wrap = client => WrapWithHarness(turn, client)
            }).ConfigureAwait(false);
            turn.Model = turn.Prepared.Agent;
        }
        catch (Exception ex) when (IsModelFailure(ex, ct))
        {
            turn.Fail(ex);
        }
    }

    private IChatClient WrapWithHarness(Turn turn, IChatClient client)
    {
        turn.Harness = new OrgHarnessEnforcingChatClient(
            client,
            turn.Agent.Name,
            turn.Agent.MaxTurns,
            turn.Agent.MaxTokens ?? DefaultMaxTokens,
            turn.Budget.RecordIncrementalUsage,
            onRateLimitRetry: (status, delay, attempt) =>
                events.RecordFlight(turn.CorrelationId, turn.Principal, "MODEL_RATE_LIMIT_RETRY",
                    $"HTTP {status} — retrying in {delay.TotalSeconds:F1}s (attempt {attempt}/3)"));

        var policy = turn.Compaction;
        if (policy is null || string.Equals(policy.Strategy, "none", StringComparison.OrdinalIgnoreCase))
            return turn.Harness;
        var summarizer = !string.IsNullOrWhiteSpace(policy.SummarizerTier) && config.TryResolveModelTier(policy.SummarizerTier, out var tier)
            ? drivers.TryCreateChatClient(tier)
            : null;
        return new CompactingChatClient(
            turn.Harness,
            turn.Agent.Name,
            policy,
            summarizer,
            ThreadCompactor,
            detail => events.RecordFlight(turn.CorrelationId, $"Compactor:{turn.Agent.Name}", "THREAD_COMPACTED", detail));
    }

    /// <summary>Runs the model once and stores its usage, ceiling or failure in the turn. Returns the session to save, if any.</summary>
    private async Task<AgentSession?> RunModelAsync(Turn turn, AIAgent model, AgentThread thread, CancellationToken ct)
    {
        JsonElement? saved = turn.Activation.ThreadKey is not null ? await thread.LoadSessionAsync(ct).ConfigureAwait(false) : null;
        AgentSession? session = null;
        try
        {
            if (turn.Activation.ThreadKey is { } threadKey)
                (session, turn.ThreadNote) = await OpenSessionAsync(model, saved, threadKey, ct).ConfigureAwait(false);

            var runCt = turn.Prepared?.RunToken ?? ct;
            var message = await prompts.BuildUserMessageAsync(turn.Activation, turn.UserPrompt, runCt).ConfigureAwait(false);
            var response = message.Contents.Count == 1
                ? (session is not null
                    ? await model.RunAsync(turn.UserPrompt, session, cancellationToken: runCt).ConfigureAwait(false)
                    : await model.RunAsync(turn.UserPrompt, cancellationToken: runCt).ConfigureAwait(false))
                : (session is not null
                    ? await model.RunAsync(message, session, cancellationToken: runCt).ConfigureAwait(false)
                    : await model.RunAsync(message, cancellationToken: runCt).ConfigureAwait(false));

            var ceiling = turn.Prepared?.ReadBudget().ExceededReason;
            turn.ReadObservedUsage();
            turn.InputTokens = (int)(response.Usage?.InputTokenCount ?? turn.InputTokens);
            turn.OutputTokens = (int)(response.Usage?.OutputTokenCount ?? turn.OutputTokens);
            if (ceiling is not null) turn.CapReason = ceiling;
            turn.Completed = true;
        }
        catch (OrgHarnessBudgetExceededException ex)
        {
            turn.CapReason = ex.Reason;
            turn.ReadObservedUsage();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && turn.Prepared?.ReadBudget().ExceededReason is not null)
        {
            turn.CapReason = turn.Prepared.ReadBudget().ExceededReason;
            turn.ReadObservedUsage();
        }
        catch (Exception ex) when (IsModelFailure(ex, ct))
        {
            turn.ReadObservedUsage();
            turn.Fail(ex);
        }
        return session;
    }

    private static async Task<(AgentSession Session, string Note)> OpenSessionAsync(
        AIAgent model, JsonElement? saved, string threadKey, CancellationToken ct)
    {
        if (saved is not { } session)
            return (await model.CreateSessionAsync(ct).ConfigureAwait(false), $"new:{threadKey}");
        try
        {
            return (await model.DeserializeSessionAsync(
                AgentThreadJson.NormalizeMetadataPropertyOrder(session), cancellationToken: ct).ConfigureAwait(false), $"resumed:{threadKey}");
        }
        catch
        {
            return (await model.CreateSessionAsync(ct).ConfigureAwait(false), $"reset:{threadKey}");
        }
    }

    private async Task SaveAsync(Turn turn, AIAgent model, AgentSession? session, AgentThread thread, CancellationToken ct)
    {
        // With filestore workspace archiving, the checkpoint must succeed before the turn is marked processed.
        if (turn.Use.CallerSandbox is { } bound && sandboxes is not null
            && string.Equals(sandboxes.Binding.WorkspaceArchive, "filestore", StringComparison.OrdinalIgnoreCase))
            await bound.Sandbox.SnapshotAsync(ct).ConfigureAwait(false);

        // The session is saved under the original lock so concurrent turns on one conversation build on it in order.
        // Only the processed marker waits for held emits to be delivered.
        JsonElement? serialized = session is not null
            ? await model.SerializeSessionAsync(session, cancellationToken: ct).ConfigureAwait(false)
            : null;
        await thread.SaveAsync(serialized, markProcessed: !turn.Delivery.HasHeldEmits, ct).ConfigureAwait(false);
    }

    private void RecordRun(Turn turn, long elapsedMs)
    {
        var (corrId, agent, use) = (turn.CorrelationId, turn.Agent, turn.Use);
        var error = turn.Error is not null ? ModelErrors.Summarize(turn.Error) : null;
        events.EmitNodeStatus(corrId, agent.Name, use.Emitted && error is null ? "success" : "error",
            error is not null
                ? $"MODEL ERROR: {error}"
                : turn.CapReason is not null
                    ? $"HARD CAP: {turn.CapReason}"
                    : $"{elapsedMs / 1000.0:F1}s · {turn.InputTokens + turn.OutputTokens:N0} tok");
        if (turn.Error is not null)
            events.WriteError(ModelErrors.DescribeAgentFailure(agent.Name, turn.Tier.Deployment, corrId, turn.Activation.MsgType, turn.Error));

        var suffix = error is not null ? $", error={error}" : turn.CapReason is not null ? $", cap={turn.CapReason}" : "";
        events.RecordFlight(corrId, turn.Principal, error is not null ? "AGENT_ERROR" : "AGENT_RUN",
            $"on {turn.Activation.MsgType} [thread={turn.ThreadNote}, toolCalls={use.Calls}, emitted={use.Emitted}{suffix}]",
            elapsedMs, turn.InputTokens, turn.OutputTokens,
            budget.ComputeModelCostUsd(agent.ModelTier, turn.InputTokens, turn.OutputTokens));
    }

    private void EscalateIfUnfinished(Turn turn)
    {
        if (turn.Use.Emitted && turn.CapReason is null) return;
        var agent = turn.Agent;
        if (turn.Error is { } error)
        {
            events.RecordHarnessEscalation(turn.CorrelationId, agent, "AGENT_ERROR_ESCALATE", $"ModelError:{error.GetType().Name}");
            return;
        }
        var reason = turn.CapReason ?? "AgentDidNotEmit";
        var detail = turn.Use.Emitted ? $"with cap ({reason})" : $"without emitting ({reason})";
        events.WriteError($"[autoorg.agent] agent '{agent.Name}' ({turn.Tier.Deployment}) finished {turn.Activation.MsgType} [corr={turn.CorrelationId}] {detail}");
        events.RecordHarnessEscalation(turn.CorrelationId, agent, "MAX_TURNS_ESCALATE", reason);
    }

    /// <summary>True for failures the turn reports and escalates; security violations and host cancellation propagate.</summary>
    private static bool IsModelFailure(Exception ex, CancellationToken ct)
        => ex is not OrgSecurityViolationException && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    private sealed record SandboxClaim(string Owner, string Key, SandboxProfileEntry Profile, bool NeedsWorkspaceLock);

    /// <summary>One turn's inputs, and what running it produced.</summary>
    private sealed class Turn
    {
        public required AgentActivation Activation { get; init; }
        public required IAgentTurnDelivery Delivery { get; init; }
        public required AgentTurnBudget Budget { get; init; }
        public required ModelTierBinding Tier { get; init; }
        public required AgentToolUse Use { get; init; }
        public required string UserPrompt { get; init; }
        public required CompactionBindingEntry? Compaction { get; init; }
        /// <summary>Null when an external agent factory supplies the model.</summary>
        public required IOrgModelDriver? Driver { get; init; }

        public List<AITool> Tools { get; set; } = [];
        public string Instructions { get; set; } = "";
        public Activity? Activity { get; set; }
        public PreparedModelAgent? Prepared { get; set; }
        public OrgHarnessEnforcingChatClient? Harness { get; set; }
        public AIAgent? Model { get; set; }

        public string ThreadNote { get; set; } = "fresh";
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public string? CapReason { get; set; }
        public Exception? Error { get; private set; }
        public bool Completed { get; set; }

        public AgentDecl Agent => Activation.Agent;
        public string CorrelationId => Activation.CorrelationId;
        public string Principal => $"Agent:{Agent.Name}({Tier.Deployment})";

        public void Fail(Exception ex)
        {
            Error = ex;
            Activity?.AddException(ex);
            Activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            Activity?.SetTag("error.type", ex.GetType().FullName ?? ex.GetType().Name);
        }

        /// <summary>Takes usage from the driver's budget, or from the harness when the driver reports none.</summary>
        public void ReadObservedUsage()
        {
            var seen = Prepared?.ReadBudget() ?? default;
            InputTokens = (int)(seen.InputTokens > 0 ? seen.InputTokens : Harness?.InputTokens ?? 0);
            OutputTokens = (int)(seen.OutputTokens > 0 ? seen.OutputTokens : Harness?.OutputTokens ?? 0);
        }
    }

    /// <summary>A bounded, least-recently-used set of keys.</summary>
    private sealed class RecentKeys(int capacity)
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, LinkedListNode<string>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _order = new();

        /// <summary>Returns true if this key is new; false if it was already seen.</summary>
        public bool TryAdd(string key)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                    return false;
                }
                _map[key] = _order.AddFirst(key);
                if (_map.Count > capacity && _order.Last is { } oldest)
                {
                    _order.RemoveLast();
                    _map.Remove(oldest.Value);
                }
                return true;
            }
        }
    }
}
