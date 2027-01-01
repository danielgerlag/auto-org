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
    TimeProvider time,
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

        if (!string.IsNullOrEmpty(activation.EnvelopeId) && !_seenEnvelopes.TryAdd($"{agent.Name}\0{activation.EnvelopeId}"))
            OrgTelemetry.AgentReruns.Add(1,
                new KeyValuePair<string, object?>("org.name", orgName),
                new KeyValuePair<string, object?>("org.agent", agent.Name));

        // The span covers delivery of the emits too, so their spans nest under this turn.
        using var activity = StartActivity(activation);
        var clock = Stopwatch.StartNew();
        Turn? turn = null;
        AgentTurnBudget? turnBudget = null;
        var thread = await _threads.EnterAsync(activation, ingressWait, ct).ConfigureAwait(false);
        try
        {
            // A replay comes first: it costs nothing, and must work even if the agent's budget is used up or its current
            // tools and bindings no longer work.
            var replay = await thread.FindReplayAsync(ct).ConfigureAwait(false);
            if (replay is not null)
            {
                events.RecordFlight(corrId, $"Agent:{agent.Name}", "AGENT_DUPLICATE_IGNORED",
                    $"env={activation.EnvelopeId} thread={activation.ThreadKey ?? "stateless"} replayed={replay.Count}");
                foreach (var envelope in replay) delivery.Emit(envelope);
            }
            else
            {
                if (!budget.AuthorizeStepCap(corrId, agent)) return InboxOutcome.AgentCompleted;
                turnBudget = await budget.TryBeginAgentTurnAsync(corrId, agent, ct).ConfigureAwait(false);
                if (turnBudget is null) return InboxOutcome.BudgetExceeded;
                turn = Prepare(activation, delivery, turnBudget, activity);
                await RunLockedAsync(turn, thread, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await ReleaseQuietlyAsync(thread).ConfigureAwait(false);
            if (turnBudget is not null)
                await turnBudget.SettleReservationAsync(turn?.InputTokens ?? 0, turn?.OutputTokens ?? 0).ConfigureAwait(false);
        }
        clock.Stop();
        if (turn is not null) Settle(turn, clock.ElapsedMilliseconds);

        await delivery.ReleaseTargetAndDeliverEmitsAsync(ct).ConfigureAwait(false);
        return turn is null ? InboxOutcome.DuplicateIgnored : InboxOutcome.AgentCompleted;
    }

    /// <summary>Records a finished turn and escalates it if needed. Throws its failure when the caller can safely retry it.</summary>
    private void Settle(Turn turn, long elapsedMs)
    {
        turn.CapReason ??= turn.Use.CapReason;
        turn.Budget.Complete(turn.InputTokens, turn.OutputTokens, turn.Use.BudgetBreachRecorded);
        RecordRun(turn, elapsedMs);

        // Transient throttling/availability errors inside a durable actor outbox with zero side effects must propagate
        // so the batch is retried or dead-lettered instead of acknowledged with the turn silently dropped.
        if (turn.Error is { } error && turn.Delivery.RetriesFailedTurn && !turn.Use.Emitted && turn.ToolCalls == 0
            && ModelFailure.Of(error).IsTransient)
        {
            DeliveryFailures.MarkAgentTurn(error);
            ExceptionDispatchInfo.Capture(error).Throw();
        }
        EscalateIfUnfinished(turn);
    }

    private Turn Prepare(AgentActivation activation, IAgentTurnDelivery delivery, AgentTurnBudget turnBudget, Activity? activity)
    {
        var agent = activation.Agent;
        if (!config.TryResolveModelTier(agent.ModelTier, out var tier))
            throw new InvalidOperationException($"Missing ModelTier binding for '{agent.ModelTier}'.");
        activity?.SetTag("org.model", tier.Deployment);
        activity?.SetTag("org.provider", tier.Provider);
        events.EmitNodeStatus(activation.CorrelationId, agent.Name, "active", activation.ThreadKey is { } threadKey
            ? $"Thinking ({tier.Deployment} · thread={threadKey})..."
            : $"Thinking ({tier.Deployment})...");
        return new Turn
        {
            Activation = activation,
            Delivery = delivery,
            Budget = turnBudget,
            Activity = activity,
            Tier = tier,
            Use = new AgentToolUse(),
            Compaction = config.ResolveCompaction(agent.Name),
            Driver = _externalAgents.ContainsKey(agent.Name) ? null : drivers.Find(ModelDriverSet.EffectiveProvider(tier.Provider)),
            UserPrompt = PromptBuilder.BuildUserPrompt(activation)
        };
    }

    private Activity? StartActivity(AgentActivation activation)
    {
        var activity = OrgTelemetry.Source.StartActivity("org.agent");
        activity?.SetTag("org.name", orgName);
        activity?.SetTag("org.law_sha256", activation.LawSha256);
        activity?.SetTag("org.correlation_id", activation.CorrelationId);
        activity?.SetTag("org.agent", activation.Agent.Name);
        activity?.SetTag("org.msg_type", activation.MsgType);
        return activity;
    }

    /// <summary>Builds the turn's tools and model, runs it and saves it, all under its thread lock.</summary>
    private async Task RunLockedAsync(Turn turn, AgentThread thread, CancellationToken ct)
    {
        IAsyncDisposable? workspaceLock = null;
        // Which locks are held is async-local. Mark them here, not in a helper that is awaited, so the model run below sees it.
        using var turnLock = sandboxes?.MarkLocksHeld([thread.Lock]);
        IDisposable? workspaceOwnership = null;
        SandboxClaim? activeSandbox = null;
        try
        {
            // Not before the thread lock: an upgrade during that wait may have revoked memory this turn would read.
            turn.Tools = toolbox.Build(new AgentToolContext(turn.Activation, turn.Use, turn.Delivery));
            turn.Instructions = prompts.BuildInstructions(turn.Activation);

            if (sandboxes is not null && FindSandbox(turn.Activation) is { } claim)
            {
                // Always after the conversation's lock, so turns that share both can't deadlock. Nothing to wait for when they are one.
                workspaceLock = await sandboxes.AcquireDistributedLockAsync(claim.Owner, claim.Key, ct).ConfigureAwait(false);
                workspaceOwnership = sandboxes.MarkOwnershipLockHeld(claim.Owner, claim.Key);
                activeSandbox = claim;
                sandboxes.BeginTurn(claim.Owner, claim.Key);
                var acquired = await sandboxes.AcquireAsync(claim.Owner, claim.Key, claim.Profile, ct).ConfigureAwait(false);
                BindSandbox(turn, new ActiveCallerSandbox(acquired.Sandbox, claim.Owner, claim.Key, claim.Profile));
            }
            if (sandboxes is not null)
            {
                var held = sandboxes.HeldLocks;
                turn.Use.MarkLocksHeld = () => sandboxes.MarkLocksHeld(held);
            }

            turn.Delivery.CheckRetryWindow();
            await PrepareModelAsync(turn, ct).ConfigureAwait(false);
            if (turn.Model is { } model)
            {
                var session = await RunModelAsync(turn, model, thread, ct).ConfigureAwait(false);
                // After a failure the conversation is dropped. Messages already emitted are kept, so a redelivery sends them
                // instead of repeating the turn. Without any, the same message can be submitted again.
                try
                {
                    if (turn.Error is null || turn.Use.Emitted) await SaveAsync(turn, model, session, thread, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Nothing records that the model ran, so a redelivery runs it again.
                    DeliveryFailures.MarkAgentTurn(ex);
                    throw;
                }
            }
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
            return new SandboxClaim(agentName, key, profile);
        }
        // A named workspace is keyed by thread or correlation, so actors and sibling agents resolve the same lease.
        return new SandboxClaim(workspace.Trim(), activation.ThreadKey ?? activation.CorrelationId, profile);
    }

    private void BindSandbox(Turn turn, ActiveCallerSandbox bound)
    {
        turn.Use.CallerSandbox = bound;
        turn.Tools.AddRange(toolbox.BuildSandboxTools(turn.Activation, turn.Use, bound));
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
                CorrelationId = turn.CorrelationId,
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
            WithRetry(turn, turn.Tier, client),
            turn.Agent.Name,
            turn.Agent.MaxTurns,
            turn.Agent.MaxTokens ?? DefaultMaxTokens,
            turn.Budget.RecordIncrementalUsage);

        var policy = turn.Compaction;
        if (policy is null || string.Equals(policy.Strategy, "none", StringComparison.OrdinalIgnoreCase))
            return turn.Harness;
        var summarizer = !string.IsNullOrWhiteSpace(policy.SummarizerTier) && config.TryResolveModelTier(policy.SummarizerTier, out var tier)
            && drivers.TryCreateChatClient(tier) is { } summaries
            ? WithRetry(turn, tier, summaries)
            : null;
        return new CompactingChatClient(
            turn.Harness,
            turn.Agent.Name,
            policy,
            summarizer,
            ThreadCompactor,
            detail => events.RecordFlight(turn.CorrelationId, $"Compactor:{turn.Agent.Name}", "THREAD_COMPACTED", detail));
    }

    private RetryingChatClient WithRetry(Turn turn, ModelTierBinding tier, IChatClient client)
    {
        var policy = drivers.TryFind(ModelDriverSet.EffectiveProvider(tier.Provider))?.Retry ?? ModelRetryPolicy.Default;
        return new RetryingChatClient(client, policy, time, (cause, delay, attempt) =>
            events.RecordFlight(turn.CorrelationId, $"Agent:{turn.Agent.Name}({tier.Deployment})", "MODEL_RATE_LIMIT_RETRY",
                $"{cause} — retrying in {delay.TotalSeconds:F1}s (attempt {attempt}/{policy.MaxRetries})"));
    }

    /// <summary>Runs the model once and stores its usage, ceiling or failure in the turn. Returns the session to save, if any.</summary>
    private async Task<AgentSession?> RunModelAsync(Turn turn, AIAgent model, AgentThread thread, CancellationToken ct)
    {
        AgentSession? session = null;
        try
        {
            if (turn.Activation.ThreadKey is { } threadKey)
                (session, turn.ThreadNote) = await OpenSessionAsync(model, thread.Session, threadKey, ct).ConfigureAwait(false);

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

        // Saved before the emits are delivered, so whatever fails from here on, a redelivery only sends them again.
        JsonElement? serialized = turn.Completed && session is not null
            ? await model.SerializeSessionAsync(session, cancellationToken: ct).ConfigureAwait(false)
            : null;
        await thread.SaveAsync(serialized, turn.Use.Emits, ct).ConfigureAwait(false);
    }

    private void RecordRun(Turn turn, long elapsedMs)
    {
        var (corrId, agent, use) = (turn.CorrelationId, turn.Agent, turn.Use);
        var error = turn.Error is not null ? ModelFailure.Summarize(turn.Error) : null;
        events.EmitNodeStatus(corrId, agent.Name, use.Emitted && error is null ? "success" : "error",
            error is not null
                ? $"MODEL ERROR: {error}"
                : turn.CapReason is not null
                    ? $"HARD CAP: {turn.CapReason}"
                    : $"{elapsedMs / 1000.0:F1}s · {turn.InputTokens + turn.OutputTokens:N0} tok");
        if (turn.Error is not null)
            events.WriteError(ModelFailure.Describe(agent.Name, turn.Tier.Deployment, corrId, turn.Activation.MsgType, turn.Error));

        var suffix = error is not null ? $", error={error}" : turn.CapReason is not null ? $", cap={turn.CapReason}" : "";
        events.RecordFlight(corrId, turn.Principal, error is not null ? "AGENT_ERROR" : "AGENT_RUN",
            $"on {turn.Activation.MsgType} [thread={turn.ThreadNote}, toolCalls={turn.ToolCalls}, emitted={use.Emitted}{suffix}]",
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

    private sealed record SandboxClaim(string Owner, string Key, SandboxProfileEntry Profile);

    /// <summary>One turn's inputs, and what running it produced.</summary>
    private sealed class Turn
    {
        private int _builtInToolCalls;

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
        public required Activity? Activity { get; init; }
        public PreparedModelAgent? Prepared { get; set; }
        public OrgHarnessEnforcingChatClient? Harness { get; set; }
        public AIAgent? Model { get; set; }

        public string ThreadNote { get; set; } = "fresh";
        public int ToolCalls => Use.Calls + _builtInToolCalls;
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

        /// <summary>Takes what the driver observed. When it reports no usage, the harness has it.</summary>
        public void ReadObservedUsage()
        {
            var seen = Prepared?.ReadBudget() ?? default;
            _builtInToolCalls = seen.BuiltInToolCalls;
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
