using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    internal sealed class ExpansionException(string message, string kind = "StateLimitExceeded") : Exception(message)
    {
        public string Kind { get; } = kind;
    }

    // Reductions and monitor checks need the complete enabled set. Never explore a
    // truncated batch as if it were complete, even when many steps reach the same state.
    private sealed class SuccessorBatch(int limit)
    {
        public List<Successor> Steps { get; } = [];

        public void Add(Successor step)
        {
            if (Steps.Count >= limit)
                throw new ExpansionException($"Successor branching exceeded MaxStates={limit}.");
            Steps.Add(step);
        }
    }

    /// <summary>Everything successor generation needs, built once per verification run.</summary>
    private sealed class CheckerContext
    {
        public required OrgSpec Spec { get; init; }
        public required VerifyDecl Verify { get; init; }
        /// <summary>The runtime's kernel; decisions come back as effects so the checker can branch over tunables.</summary>
        public required OrgStepKernel Kernel { get; init; }
        public required Dictionary<string, ActorDecl> Actors { get; init; }
        public required Dictionary<string, AgentDecl> Agents { get; init; }
        public required Dictionary<string, MsgDecl> Msgs { get; init; }
        public required Dictionary<string, DecisionDecl> Decisions { get; init; }
        public required Dictionary<string, JudgeDecl> Judges { get; init; }
        public required Dictionary<string, RoleDecl> Roles { get; init; }
        public required Dictionary<string, RoleTaskDecl> RoleTaskDecls { get; init; }
        public required Dictionary<string, ToolDecl> Tools { get; init; }
        public required ValueDomains Domains { get; init; }
        public required Dictionary<string, (string DecisionName, int Index, TunableExpr Expr)> TunableByKey { get; init; }
        public required Dictionary<string, IReadOnlyList<DeadTunableCaller>> DeadTunableRules { get; init; }
        public required Dictionary<string, IReadOnlyDictionary<string, double>> JudgeInvariantTunables { get; init; }
        public required int MaxStates { get; init; }
        public int MaxMailbox { get; init; }
        public int MaxAgentSteps { get; init; }
        public int MaxRepeatTicks { get; init; }
        public int MaxSuspendedTurns { get; init; }
        public int MaxWorldPerKey { get; init; }
        public int MaxEmitsPerActivation { get; init; }
        public bool PinAgentKeys { get; init; }
        public double AgentStepCostUsd { get; init; }
        public int AgentStepTokens { get; init; }
        /// <summary>Whether anything can spend (an agent step or a priced tool). If not, every request shares correlation 0.</summary>
        public bool TrackCorrelations { get; init; }
        public required FairnessClasses Fairness { get; init; }
        public Dictionary<IReadOnlyList<ActorStmt>, int> BlockIds { get; } = new(ReferenceEqualityComparer.Instance);
        /// <summary>Each payload remains a choice until its declaration's budget for this key runs out.</summary>
        public Dictionary<int, List<(Dictionary<string, object?> Payload, WorldInputGroup Group)>> WorldCandidates { get; } = [];
        /// <summary>Agent emit payloads per message type and pinned correlation-key values.</summary>
        public Dictionary<string, List<Dictionary<string, object?>>> AgentPayloads { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<AgentSpend>> AgentSpends { get; } = new(StringComparer.Ordinal);
        /// <summary>Null while replaying a trace, so reconstruction doesn't count as coverage.</summary>
        public CoverageTracker? Cov { get; set; }
        /// <summary>Set while replaying a trace: turns then record the guards they evaluate (see <see cref="Successor.Guards"/>).</summary>
        public bool RecordGuards { get; set; }
        /// <summary>Where the kernel's condition observer appends guards for the kernel call currently running.</summary>
        public List<GuardEvaluation>? GuardSink { get; set; }

        /// <summary>Set while expanding a state when a scope limit suppressed a fairly scheduled step.</summary>
        public bool CutByLimit { get; set; }

        /// <summary>Records that a scope limit cut off exploration, so the `Bound:` warning and certificate say so.</summary>
        public void Limit(string note, bool suppressesFairStep = false)
        {
            if (suppressesFairStep) CutByLimit = true;
            Cov?.LimitReached(note);
        }

        public int BlockId(IReadOnlyList<ActorStmt> block)
        {
            if (!BlockIds.TryGetValue(block, out var id)) BlockIds[block] = id = BlockIds.Count;
            return id;
        }
    }

    /// <summary>
    /// Weak fairness per handler (including its resumes), actor drop, agent, role and fair world declaration.
    /// Optional world inputs and ephemeral timer loss have no fairness requirement.
    /// </summary>
    private sealed class FairnessClasses
    {
        private int _nextClass;
        private readonly bool _perKey;
        private readonly Dictionary<ActorHandler, int> _handlers = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(int Handler, string Key), int> _deliveries = [];
        public Dictionary<string, int> Drop { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Agent { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Role { get; } = new(StringComparer.Ordinal);
        public List<int> World { get; } = [];

        public FairnessClasses(OrgSpec spec, VerifyDecl verify)
        {
            _perKey = verify.FairDeliveryPerKey;
            foreach (var a in spec.Actors)
            {
                foreach (var h in a.Handlers)
                    _handlers[h] = _nextClass++;
                Drop[a.Name] = _nextClass++;
            }
            foreach (var g in spec.Agents)
                Agent[g.Name] = _nextClass++;
            foreach (var r in spec.Roles)
                Role[r.Name] = _nextClass++;
            foreach (var w in verify.ExternalEmits)
                World.Add(w.Optional ? -1 : _nextClass++);
        }

        public int ForHandler(ActorHandler handler, string key)
        {
            int id = _handlers[handler];
            if (!_perKey || handler.HandlerKind != "message") return id;
            // An internal emit can address a key outside the initial bounds. Intern actual routing keys on demand.
            if (!_deliveries.TryGetValue((id, key), out var delivery))
                _deliveries[(id, key)] = delivery = _nextClass++;
            return delivery;
        }

        public int ForRole(string role)
        {
            if (!Role.TryGetValue(role, out var id)) Role[role] = id = _nextClass++;
            return id;
        }
    }

    private sealed class Successor
    {
        public required WorldState Next { get; init; }
        public required string Principal { get; init; }
        public required string Action { get; init; }
        public required TraceEvent Event { get; set; }
        public IReadOnlyList<OutboxEffect>? Outbox { get; init; }
        public MonitorFailure? MonitorFailure { get; set; }
        /// <summary>Fairness class of the transition, or -1 when none applies.</summary>
        public int FairClass { get; init; } = -1;
        /// <summary>Correlation key the transition belongs to (partial-order reduction), or null when it isn't per-key.</summary>
        public string? Component { get; init; }
        /// <summary>A failure detected while taking this transition (the run stops with this step as the last one).</summary>
        public string? Failure { get; init; }
        public string? FailureKind { get; init; }
        /// <summary>Guards the turn evaluated on the way to this successor; only recorded while replaying a trace.</summary>
        public IReadOnlyList<GuardEvaluation>? Guards { get; init; }
    }

    private static CheckerContext BuildContext(OrgSpec spec, VerifyDecl verify, int maxStates)
    {
        var msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var judges = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        var domains = ValueDomains.For(spec, verify);
        return new CheckerContext
        {
            Spec = spec,
            Verify = verify,
            Kernel = new OrgStepKernel(spec with { Verifications = [verify] }, decisionsAsEffects: true, enforceLocalInvariants: false),
            Actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal),
            Agents = spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal),
            Msgs = msgs,
            Decisions = decisions,
            Judges = judges,
            Roles = spec.Roles.ToDictionary(r => r.Name, StringComparer.Ordinal),
            RoleTaskDecls = spec.RoleTaskDecls.ToDictionary(rt => rt.Name, StringComparer.Ordinal),
            Tools = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal),
            Domains = domains,
            TunableByKey = CollectActiveDecisionTunables(spec).ToDictionary(t => t.Key, t => (t.DecisionName, t.Index, t.Expr), StringComparer.Ordinal),
            DeadTunableRules = BuildDeadTunableRules(spec, verify, msgs),
            JudgeInvariantTunables = BuildJudgeInvariantTunables(spec, verify, domains, decisions, judges, maxStates),
            MaxStates = maxStates,
            MaxMailbox = IntBound(verify, "MaxMailboxes", VerificationDefaults.MaxMailboxes),
            MaxAgentSteps = IntBound(verify, "MaxAgentSteps", VerificationDefaults.MaxAgentSteps),
            MaxRepeatTicks = IntBound(verify, "MaxRepeatTicks", VerificationDefaults.MaxRepeatTicks),
            MaxSuspendedTurns = IntBound(verify, "MaxSuspendedTurns", VerificationDefaults.MaxSuspendedTurns),
            MaxWorldPerKey = IntBound(verify, MaxWorldInputsPerKeyBound, DefaultMaxWorldInputsPerKey),
            MaxEmitsPerActivation = IntBound(verify, MaxAgentEmitsPerActivationBound, DefaultMaxAgentEmitsPerActivation),
            PinAgentKeys = !(verify.Bounds.TryGetValue(AgentKeyPinningBound, out var akp) && akp.Count > 0 && !ExprEvaluator.ToBool(akp[0])),
            AgentStepCostUsd = verify.Bounds.TryGetValue("AgentStepCostUsd", out var costVals) && costVals.Count > 0
                ? Convert.ToDouble(costVals[0], CultureInfo.InvariantCulture)
                : 0.25,
            AgentStepTokens = verify.Bounds.TryGetValue("AgentStepTokens", out var tokVals) && tokVals.Count > 0
                ? Convert.ToInt32(tokVals[0], CultureInfo.InvariantCulture)
                : 1000,
            TrackCorrelations = spec.Agents.Count > 0 || spec.Tools.Any(t => t.CostUsd != 0),
            Fairness = new FairnessClasses(spec, verify)
        };
    }

    /// <summary>Every transition enabled in <paramref name="curr"/>.</summary>
    private static List<Successor> Expand(CheckerContext ctx, WorldState curr)
    {
        var successors = new SuccessorBatch(ctx.MaxStates);
        ExpandWorldInputs(ctx, curr, successors);
        for (int mi = 0; mi < curr.Mailbox.Count; mi++)
        {
            var env = curr.Mailbox[mi];
            if (ctx.Actors.TryGetValue(env.Target, out var actor))
                ExpandActorMessage(ctx, curr, mi, actor, successors);
            else if (ctx.Agents.TryGetValue(env.Target, out var agent))
                ExpandAgentMessage(ctx, curr, mi, agent, successors);
        }
        ExpandRoleTasks(ctx, curr, successors);
        ExpandTimers(ctx, curr, successors);
        ExpandReminders(ctx, curr, successors);
        ExpandResumes(ctx, curr, successors);
        if (ctx.TrackCorrelations)
        {
            // Flag any step that spends after another request spent: replay runs every request in one correlation.
            foreach (var s in successors.Steps)
            {
                if (s.Event.OtherRequestsSpent || ReferenceEquals(s.Next, curr)) continue;
                foreach (var (id, tally) in s.Next.Tallies)
                    if (curr.Tally(id) != tally)
                    {
                        if (curr.OtherCorrelationsSpent(id)) s.Event = s.Event with { OtherRequestsSpent = true };
                        break;
                    }
            }
            var closed = new HashSet<WorldState>(ReferenceEqualityComparer.Instance) { curr };
            foreach (var s in successors.Steps)
                if (closed.Add(s.Next)) s.Next.NormalizeCorrelations();
        }
        if (ctx.Verify.HasMonitors)
            foreach (var s in successors.Steps)
                if (s.Failure is null) s.MonitorFailure = AdvanceMonitors(ctx, s.Next, s);
        return successors.Steps;
    }

    private static void ExpandWorldInputs(CheckerContext ctx, WorldState curr, SuccessorBatch successors)
    {
        bool mailboxFull = curr.PendingCount >= ctx.MaxMailbox;
        for (int ei = 0; ei < ctx.Verify.ExternalEmits.Count; ei++)
        {
            var ext = ctx.Verify.ExternalEmits[ei];
            if (!ctx.Msgs.TryGetValue(ext.MsgType, out var mdecl)) continue;
            void LimitReached() => ctx.Cov?.LimitReached($"World inputs were limited to {ctx.MaxWorldPerKey} per key for `input {ext.ExternalName}: {ext.MsgType} -> {ext.TargetActor}`; raise `max_world_inputs_per_key` to explore longer input sequences.");
            if (ctx.MaxWorldPerKey <= 0) { LimitReached(); continue; }
            if (!ctx.WorldCandidates.TryGetValue(ei, out var candidates))
            {
                candidates = [];
                foreach (var pl in EnumerateMessagePayloads(mdecl, ctx, targetActor: ext.TargetActor))
                    candidates.Add((pl, new WorldInputGroup(ei, WorldInputKeys(ext, mdecl, pl, ctx.Actors))));
                ctx.WorldCandidates[ei] = candidates;
            }
            foreach (var (payload, group) in candidates)
            {
                int count = curr.WorldCounts.GetValueOrDefault(group);
                if (count >= ctx.MaxWorldPerKey)
                {
                    LimitReached();
                    continue;
                }
                if (mailboxFull)
                {
                    ctx.Limit(MailboxLimitNote(ctx));
                    continue;
                }

                var ns = curr.Clone();
                ns.WorldCounts = ns.WorldCounts.SetItem(group, count + 1);
                // Each request starts its own correlation, so it gets its own budget.
                ns.Mailbox.Add(new MsgEnvelope(ext.ExternalName, ext.TargetActor, ext.MsgType, payload, Corr: ctx.TrackCorrelations ? ns.NewCorrelation() : 0));
                successors.Add(new Successor
                {
                    Next = ns,
                    Principal = $"World:{ext.ExternalName}",
                    Action = $"emit {ext.MsgType}({FormatPayload(payload)}) -> {ext.TargetActor}",
                    Event = new WorldInputEvent(ext.ExternalName, new TraceMessage(ext.ExternalName, ext.TargetActor, ext.MsgType, payload)),
                    FairClass = ctx.Fairness.World[ei],
                    Component = group.Keys.FirstOrDefault()
                });
            }
        }
    }

    private enum TurnKind { Message, Timer, Reminder, Resume }

    /// <summary>One actor turn being explored: its pre-turn world state and how to describe what it did.</summary>
    private sealed class TurnRun
    {
        public required WorldState PreTurn { get; init; }
        public required ActorDecl Actor { get; init; }
        public required string Key { get; init; }
        public required ActorHandler Handler { get; init; }
        public required TurnKind Kind { get; init; }
        public required string ActionPrefix { get; init; }
        public required OrgEnvelope Envelope { get; init; }
        public int? SuspendedIndex { get; init; }
        public string TickName { get; init; } = "";
        /// <summary>Correlation the turn runs in; its spend and outputs belong to it.</summary>
        public required int Corr { get; init; }
        public bool AllowYield => Actor.IsReentrant || Handler.IsReentrant;
    }

    private static void ExpandActorMessage(CheckerContext ctx, WorldState curr, int mi, ActorDecl actor, SuccessorBatch successors)
    {
        var raw = curr.Mailbox[mi];
        var baseNext = curr.Clone();
        baseNext.Mailbox.RemoveAt(mi);
        MsgEnvelope env;
        // The runtime restores declared field types on dispatch (an Int in a Float field becomes a double) and rejects
        // a payload its declared types can't hold, so the turn sees the same values it would at runtime.
        try { env = ctx.Msgs.TryGetValue(raw.MsgType, out var decl) ? raw with { Payload = OrgValueTypes.CoercePayload(raw.Payload, decl) } : raw; }
        catch (OrgValueTypeException ex)
        {
            successors.Add(new Successor
            {
                Next = curr,
                Principal = actor.Name,
                Action = $"reject {raw.MsgType} from {raw.Sender} [payload type]",
                Event = new ActorTurnEvent(actor.Name, OrgStepKernel.ResolveEntityKey(actor, raw.Payload), new TraceMessage(raw.Sender, actor.Name, raw.MsgType, raw.Payload), [], TurnOutcome.Dropped),
                FairClass = ctx.Fairness.Drop[actor.Name],
                Component = OrgStepKernel.ResolveEntityKey(actor, raw.Payload),
                Failure = $"PAYLOAD_TYPE: {ex.Message}",
                FailureKind = "ContractViolation"
            });
            return;
        }
        string key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
        var message = new TraceMessage(env.Sender, actor.Name, env.MsgType, env.Payload);

        var handler = actor.Handlers.FirstOrDefault(h =>
            h.MsgType == env.MsgType && (h.AllowedSources.Contains(env.Sender) || h.AllowedSources.Contains("*")));
        if (handler is null)
        {
            // The runtime's routing ACL rejects it; nothing else happens.
            successors.Add(new Successor
            {
                Next = baseNext,
                Principal = actor.Name,
                Action = $"drop unhandled {env.MsgType}",
                Event = new ActorTurnEvent(actor.Name, key, message, [], TurnOutcome.Dropped),
                FairClass = ctx.Fairness.Drop[actor.Name],
                Component = key
            });
            return;
        }

        EnsureActorInstance(baseNext, actor, key);
        ctx.Cov?.HandlerInvoked(handler);
        var orgEnv = new OrgEnvelope("m", "c", env.Sender, actor.Name, env.MsgType, env.Payload);
        var run = new TurnRun
        {
            PreTurn = baseNext,
            Actor = actor,
            Key = key,
            Handler = handler,
            Kind = TurnKind.Message,
            ActionPrefix = $"on {env.MsgType} from {env.Sender}",
            Envelope = orgEnv,
            Corr = env.Corr
        };
        StartTurn(ctx, run, successors);
    }

    private static void StartTurn(CheckerContext ctx, TurnRun run, SuccessorBatch successors)
    {
        var committed = run.PreTurn.ActorStates[run.Actor.Name][run.Key].ForTurn();
        var session = ctx.Kernel.BeginTurn(run.Actor, run.Key, committed, run.Envelope);
        if (ctx.Verify.EffectList.Count > 0)
            session.EffectObserver = (effect, triggered) => ctx.Cov?.ObserveEffect(effect, triggered);
        session.ConditionObserver = (stmt, held, env) =>
        {
            if (stmt is IfStmt ifs) ctx.Cov?.Branch(ifs, held);
            ctx.GuardSink?.Add(DescribeGuard(stmt, held, env));
        };
        var guards = ctx.RecordGuards ? new List<GuardEvaluation>() : null;
        Drive(ctx, run, session, Observe(ctx, guards, session.Advance), 0.0, [], "", guards, run.PreTurn.Tunables, successors);
    }

    /// <summary>Runs one kernel call with <paramref name="guards"/> as the guard sink (forks share one observer delegate).</summary>
    private static StepOutcome Observe(CheckerContext ctx, List<GuardEvaluation>? guards, Func<StepOutcome> call)
    {
        ctx.GuardSink = guards;
        try { return call(); }
        finally { ctx.GuardSink = null; }
    }

    /// <summary>
    /// Follows one kernel turn to every outcome: each pre-commit effect branches over every value its domain allows
    /// (forking the session), and reentrant turns may additionally park at the effect so other turns interleave.
    /// </summary>
    private static void Drive(
        CheckerContext ctx,
        TurnRun run,
        OrgStepKernel.TurnSession session,
        StepOutcome step,
        double extraCost,
        List<EffectResult> effects,
        string desc,
        List<GuardEvaluation>? guards,
        IReadOnlyDictionary<string, double> stateTunables,
        SuccessorBatch successors)
    {
        switch (step)
        {
            case NeedPreCommitEffect need:
            {
                var (kind, name, yieldTag, cost, candidates, budgetExceeded) = ResolveEffect(ctx, session, need, stateTunables);
                if (budgetExceeded)
                {
                    var limited = run.PreTurn.Clone();
                    limited.Tunables = stateTunables;
                    successors.Add(new Successor
                    {
                        Next = limited,
                        Principal = $"{run.Actor.Name}[{run.Key}]",
                        Action = $"{run.ActionPrefix}{desc} [state limit exceeded while branching tunables for {name}]",
                        Event = MakeTurnEvent(run, effects, TurnOutcome.GuardBlocked),
                        FairClass = ctx.Fairness.ForHandler(run.Handler, run.Key),
                        Component = run.Key,
                        Failure = $"StateLimitExceeded (maxStates={ctx.MaxStates})",
                        FailureKind = "StateLimitExceeded",
                        Guards = guards
                    });
                    break;
                }
                if (candidates.Count == 0)
                {
                    // No value the checker can return lets the turn continue (e.g. every tried extern result breaks
                    // `ensures` for these arguments). Dropping the turn would hide everything after it, so fail closed.
                    var failed = run.PreTurn.Clone();
                    failed.Tunables = stateTunables;
                    successors.Add(new Successor
                    {
                        Next = failed,
                        Principal = $"{run.Actor.Name}[{run.Key}]",
                        Action = $"{run.ActionPrefix}{desc} [no result for {yieldTag}]",
                        Event = MakeTurnEvent(run, effects, TurnOutcome.GuardBlocked),
                        FairClass = ctx.Fairness.ForHandler(run.Handler, run.Key),
                        Component = run.Key,
                        Failure = NoEffectResultFailure(need.Effect),
                        FailureKind = "ContractViolation",
                        Guards = guards
                    });
                    break;
                }
                if (run.AllowYield && need.Effect is not EvalDecisionEffect)
                {
                    if (run.PreTurn.SuspendedTurns.Count >= ctx.MaxSuspendedTurns)
                    {
                        var reason = $"Reentrant turn would exceed MaxSuspendedTurns={ctx.MaxSuspendedTurns}; raise the bound to explore this schedule.";
                        ctx.Cov?.LimitReached(reason);
                        throw new ExpansionException(reason);
                    }
                    var parked = run.PreTurn.Clone();
                    parked.Tunables = stateTunables;
                    parked.Charge(run.Corr, extraCost + cost);
                    parked.SuspendedTurns = parked.SuspendedTurns.Add(new SuspendedTurn(session.Fork(), need, kind, name, run.Corr));
                    Emit(ctx, run, parked, $"{desc} [reentrant-yield {yieldTag}]", effects, TurnOutcome.Suspended, guards, successors);
                }
                foreach (var (value, label, tunables, nextStateTunables, evalError) in candidates)
                {
                    if (evalError is not null)
                    {
                        var failed = run.PreTurn.Clone();
                        failed.Tunables = nextStateTunables;
                        successors.Add(new Successor
                        {
                            Next = failed,
                            Principal = $"{run.Actor.Name}[{run.Key}]",
                            Action = $"{run.ActionPrefix}{desc}{label} [contract violation EVAL_ERROR]",
                            Event = MakeTurnEvent(run, effects, TurnOutcome.GuardBlocked),
                            FairClass = ctx.Fairness.ForHandler(run.Handler, run.Key),
                            Component = run.Key,
                            Failure = $"EVAL_ERROR: {evalError}",
                            FailureKind = "ContractViolation",
                            Guards = guards
                        });
                        continue;
                    }
                    var fork = session.Fork();
                    var forkGuards = guards is null ? null : new List<GuardEvaluation>(guards);
                    var next = Observe(ctx, forkGuards, () => fork.Resume(need.ContinuationId, value));
                    var nextEffects = new List<EffectResult>(effects) { new(kind, name, value, tunables) };
                    Drive(ctx, run, fork, next, extraCost + cost, nextEffects, desc + label, forkGuards, nextStateTunables, successors);
                }
                break;
            }

            case GuardBlocked:
            {
                var blocked = run.PreTurn.Clone();
                blocked.Tunables = stateTunables;
                blocked.Tunables = PruneDeadTunables(ctx, blocked);
                blocked.Charge(run.Corr, extraCost);
                Emit(ctx, run, blocked, $"{desc} [guard-blocked]", effects, TurnOutcome.GuardBlocked, guards, successors);
                break;
            }

            case Stashed stashed:
            {
                var next = run.PreTurn.Clone();
                next.Tunables = stateTunables;
                next.Charge(run.Corr, extraCost);
                var env = stashed.Envelope;
                next.Stash = next.Stash.Add((run.Key, new MsgEnvelope(env.Sender, env.Target, env.MsgType,
                    new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal), Corr: run.Corr)));
                Emit(ctx, run, next, $"{desc} [stashed]", effects, TurnOutcome.Stashed, guards, successors);
                break;
            }

            case ContractViolation cv:
            {
                var failed = run.PreTurn.Clone();
                failed.Tunables = stateTunables;
                bool effectViolation = cv.EffectName is not null;
                successors.Add(new Successor
                {
                    Next = failed,
                    Principal = $"{run.Actor.Name}[{run.Key}]",
                    Action = effectViolation
                        ? $"{run.ActionPrefix}{desc} [effect violation {cv.Detail}]"
                        : $"{run.ActionPrefix}{desc} [contract violation {cv.Code}]",
                    Event = MakeTurnEvent(run, effects, TurnOutcome.GuardBlocked),
                    FairClass = ctx.Fairness.ForHandler(run.Handler, run.Key),
                    Component = run.Key,
                    Failure = cv.EffectName ?? $"{cv.Code}: {cv.Detail}",
                    FailureKind = effectViolation ? "EffectViolation" : "ContractViolation",
                    Guards = guards
                });
                break;
            }

            case Committed c:
            {
                var next = run.PreTurn.Clone();
                next.Tunables = stateTunables;
                double cost = extraCost;
                next.ActorStates[run.Actor.Name][run.Key] = new Instance(c.NewState.Fields, c.NewState.EffectLedger);
                // Only this instance's commit releases its deferred envelopes, including identical copies.
                if (next.Stash.Count > 0)
                {
                    foreach (var (key, message) in next.Stash)
                        if (message.Target == run.Actor.Name && key == run.Key) next.Mailbox.Add(message);
                    next.Stash = next.Stash.RemoveAll(s => s.Message.Target == run.Actor.Name && s.Key == run.Key);
                }
                ApplyOutbox(ctx, next, run.Actor, run.Key, run.Corr, c.Outbox, ref cost);
                next.Tunables = PruneDeadTunables(ctx, next);
                next.Charge(run.Corr, cost);
                Emit(ctx, run, next, desc, effects, TurnOutcome.Committed, guards, successors, c.Outbox);
                break;
            }
        }
    }

    private static void ApplyOutbox(CheckerContext ctx, WorldState next, ActorDecl actor, string key, int corr, IReadOnlyList<OutboxEffect> outbox, ref double cost)
    {
        foreach (var effect in outbox)
        {
            switch (effect)
            {
                case EmitMessageOutbox em when em.Target != "External":
                    next.Mailbox.Add(new MsgEnvelope(actor.Name, em.Target, em.MsgType, em.Payload, Corr: corr));
                    break;
                case RoleTaskOutbox rt:
                    var prt = new PendingRoleTask(actor.Name, key, rt.RoleName, rt.TaskName, rt.BoundHash, corr);
                    next.RoleTasks = next.RoleTasks.Add(prt);
                    break;
                case EscalateOutbox esc:
                    next.Escalations = next.Escalations.Add(new Escalation(esc.RoleName, key));
                    break;
                case InvokeIrreversibleToolOutbox call:
                    cost += ctx.Tools.GetValueOrDefault(call.ToolName)?.CostUsd ?? 0.0;
                    break;
                case ScheduleTimerOutbox st:
                    next.ActiveTimers = next.ActiveTimers.Except(next.ActiveTimers.Where(t => t.ActorName == actor.Name && t.Key == key && t.Name == st.TimerName));
                    next.RepeatingTickCounts = next.RepeatingTickCounts.Remove(new TickCounter(false, actor.Name, key, st.TimerName));
                    next.ActiveTimers = next.ActiveTimers.Add(new ScheduledTick(actor.Name, key, st.TimerName, st.EveryDuration is not null, corr));
                    break;
                case CancelTimerOutbox ct:
                    next.ActiveTimers = next.ActiveTimers.Except(next.ActiveTimers.Where(t => t.ActorName == actor.Name && t.Key == key && t.Name == ct.TimerName));
                    next.RepeatingTickCounts = next.RepeatingTickCounts.Remove(new TickCounter(false, actor.Name, key, ct.TimerName));
                    break;
                case ScheduleReminderOutbox sr:
                    next.ActiveReminders = next.ActiveReminders.Except(next.ActiveReminders.Where(r => r.ActorName == actor.Name && r.Key == key && r.Name == sr.ReminderName));
                    next.RepeatingTickCounts = next.RepeatingTickCounts.Remove(new TickCounter(true, actor.Name, key, sr.ReminderName));
                    next.ActiveReminders = next.ActiveReminders.Add(new ScheduledTick(actor.Name, key, sr.ReminderName, sr.EveryDuration is not null, corr));
                    break;
                case CancelReminderOutbox cr:
                    next.ActiveReminders = next.ActiveReminders.Except(next.ActiveReminders.Where(r => r.ActorName == actor.Name && r.Key == key && r.Name == cr.ReminderName));
                    next.RepeatingTickCounts = next.RepeatingTickCounts.Remove(new TickCounter(true, actor.Name, key, cr.ReminderName));
                    break;
            }
        }
    }

    private static void Emit(CheckerContext ctx, TurnRun run, WorldState next, string desc, List<EffectResult> effects, TurnOutcome outcome, List<GuardEvaluation>? guards, SuccessorBatch successors, IReadOnlyList<OutboxEffect>? outbox = null)
    {
        ctx.Cov?.HandlerOutcome(run.Handler, outcome);
        string? failure = next.PendingCount > ctx.MaxMailbox
            ? $"MailboxLimitExceeded (maxMailboxes={ctx.MaxMailbox}, produced={next.PendingCount})"
            : null;
        successors.Add(new Successor
        {
            Next = next,
            Principal = $"{run.Actor.Name}[{run.Key}]",
            Action = $"{run.ActionPrefix}{desc}",
            Event = MakeTurnEvent(run, effects, outcome),
            Outbox = outbox,
            FairClass = ctx.Fairness.ForHandler(run.Handler, run.Key),
            Component = run.Key,
            Failure = failure,
            FailureKind = failure is null ? null : "MailboxLimitExceeded",
            Guards = guards
        });
    }

    private static TraceEvent MakeTurnEvent(TurnRun run, List<EffectResult> effects, TurnOutcome outcome)
    {
        var msg = new TraceMessage(run.Envelope.Sender, run.Actor.Name, run.Envelope.MsgType, run.Envelope.Payload);
        return run.Kind switch
        {
            TurnKind.Timer => new TickEvent(run.Actor.Name, run.Key, run.TickName, false, false, effects, outcome),
            TurnKind.Reminder => new TickEvent(run.Actor.Name, run.Key, run.TickName, true, false, effects, outcome),
            TurnKind.Resume => new ActorResumeEvent(run.Actor.Name, run.Key, msg, effects, outcome) { SuspendedIndex = run.SuspendedIndex },
            _ => new ActorTurnEvent(run.Actor.Name, run.Key, msg, effects, outcome)
        };
    }

    /// <summary>The values a pre-commit effect may return under the verified scope, with their trace labels.</summary>
    private static (string Kind, string Name, string YieldTag, double Cost, List<(object? Value, string Label, IReadOnlyDictionary<string, double>? Tunables, IReadOnlyDictionary<string, double> NextStateTunables, string? EvalError)> Candidates, bool BudgetExceeded)
        ResolveEffect(CheckerContext ctx, OrgStepKernel.TurnSession session, NeedPreCommitEffect need, IReadOnlyDictionary<string, double> stateTunables)
    {
        var candidates = new List<(object? Value, string Label, IReadOnlyDictionary<string, double>? Tunables, IReadOnlyDictionary<string, double> NextStateTunables, string? EvalError)>();
        switch (need.Effect)
        {
            case EvalJudgeEffect je:
                foreach (var cell in EnumerateJudgeEquivalenceCells(ctx.Judges[je.JudgeName], ctx.Spec, ctx.Verify, ctx.MaxStates))
                    candidates.Add((cell, $" [judge:{FormatPayload(cell)}]", null, stateTunables, null));
                return ("judge", je.JudgeName, $"judge:{je.JudgeName}", 0.0, candidates, false);

            case InvokePreCommitToolEffect te:
            {
                double cost = ctx.Tools.GetValueOrDefault(te.ToolName)?.CostUsd ?? 0.0;
                if (!session.PendingResultIsBound)
                {
                    // An ignored value needs only one representative. Resume still checks the return contract.
                    var type = ctx.Tools[te.ToolName].OpDecls.First(op => op.Name == te.OpName).ReturnType;
                    candidates.Add((type == "Int" ? 0 : null, "", null, stateTunables, null));
                }
                else
                    foreach (var outcome in ToolReturnOutcomes(ctx.Spec, ctx.Domains, te.ToolName, te.OpName))
                        candidates.Add((outcome, $" [{te.OpName}=>{outcome}]", null, stateTunables, null));
                return ("tool", $"{te.ToolName}.{te.OpName}", $"call:{te.ToolName}.{te.OpName}", cost, candidates, false);
            }

            case InvokeExternFnEffect ee:
            {
                var decl = ee.ExternDecl;
                foreach (var v in ExternReturnCandidates(ctx, decl, ee.NamedArgs))
                {
                    // Exclude false postconditions, but keep evaluation and type errors
                    // so Resume reports the same structured failure as the runtime.
                    object? result = v;
                    if (decl.Ensures is not null && session.CheckExternResult(decl, ref result) is { Code: "ENSURES_VIOLATION" })
                        continue;
                    candidates.Add((v, $" [extern:{decl.Name}=>{v}]", null, stateTunables, null));
                }
                return ("extern", decl.Name, $"extern:{decl.Name}", 0.0, candidates, false);
            }

            case EvalDecisionEffect de:
            {
                var (outputs, budgetExceeded) = EvaluateDecisionLazily(ctx, de.Decision, de.Args, stateTunables, ctx.MaxStates);
                if (budgetExceeded)
                    return ("decision", de.Decision.Name, "", 0.0, candidates, true);
                foreach (var (res, decTunables, nextTunables, evalError) in outputs)
                    candidates.Add((res, evalError is not null ? $" [decide:{de.Decision.Name}=>ERROR]" : decTunables is { Count: > 0 } ? $" [decide:{de.Decision.Name}=>{FormatValue(res)}]" : "", decTunables, nextTunables, evalError));
                return ("decision", de.Decision.Name, "", 0.0, candidates, false);
            }

            default:
                throw new NotSupportedException($"Unknown pre-commit effect: {need.Effect}");
        }
    }

    private static string FormatValue(object? v) => v is IEnumerable<string> set
        ? "{" + string.Join(",", set.OrderBy(x => x, StringComparer.Ordinal)) + "}"
        : v?.ToString() ?? "null";

    /// <summary>
    /// Values an extern may return for these arguments: its derived domain plus, unless `bounds` lists its results, the
    /// points where each `result op expr` comparison in `ensures` flips for the actual arguments (and their neighbours),
    /// so results just inside the contract are tried even when the arguments sit at the edge of their own domain.
    /// </summary>
    private static List<object> ExternReturnCandidates(CheckerContext ctx, ExternFnDecl decl, IReadOnlyDictionary<string, object?> args)
    {
        var values = ctx.Domains.ExternReturnDomain(decl, decl.Name).ToList();
        if (decl.Ensures is null || (ctx.Verify.Bounds.TryGetValue(decl.Name, out var pinned) && pinned.Count > 0))
            return values;
        var seen = new HashSet<string>(values.Select(CandidateKey), StringComparer.Ordinal);
        var env = new Dictionary<string, object?>(args, StringComparer.Ordinal);
        foreach (var target in EnsuresBoundaries(decl.Ensures, env))
        {
            IEnumerable<object> near = target switch
            {
                _ when decl.ReturnType is "Int" or "Int64" && ExprEvaluator.IsNumeric(target) =>
                    NeighbourInts(ExprEvaluator.ToDouble(target), decl.ReturnType == "Int64"),
                _ when decl.ReturnType is "Float" or "Double" or "Decimal" && ExprEvaluator.IsNumeric(target) =>
                    FloatNeighbours(ExprEvaluator.ToDouble(target)),
                string s when decl.ReturnType is not ("Int" or "Int64" or "Float" or "Double" or "Decimal" or "Bool") => [s],
                _ => []
            };
            foreach (var v in near)
                if (seen.Add(CandidateKey(v))) values.Add(v);
        }
        return values;

        static string CandidateKey(object v) => ExprEvaluator.IsNumeric(v)
            ? "n:" + ExprEvaluator.ToDouble(v).ToString("R", CultureInfo.InvariantCulture)
            : "s:" + v;

        // Full precision: rounding would move a flip point below 1e-6 onto its neighbours.
        static IEnumerable<object> FloatNeighbours(double t) =>
            new[] { t - 0.01, t, t + 0.01 }.Where(double.IsFinite).Select(v => (object)v);

        static IEnumerable<object> NeighbourInts(double t, bool wide)
        {
            if (t < long.MinValue || t >= (double)long.MaxValue) yield break;
            var lo = (long)Math.Floor(t);
            var hi = (long)Math.Ceiling(t);
            for (long n = lo == long.MinValue ? lo : lo - 1; n <= hi + 1; n++)
            {
                if (n is > int.MinValue and < int.MaxValue) yield return (int)n;
                else if (wide) yield return n;
            }
        }
    }

    /// <summary>For every comparison in <paramref name="ensures"/> with `result` on one side, the `result` value where it flips.</summary>
    private static IEnumerable<object?> EnsuresBoundaries(Expr ensures, IReadOnlyDictionary<string, object?> env)
    {
        static bool MentionsResult(Expr e) => e switch
        {
            IdentExpr id => id.Name == "result",
            MemberExpr m => MentionsResult(m.Target),
            UnaryExpr u => MentionsResult(u.Operand),
            BinaryExpr b => MentionsResult(b.Left) || MentionsResult(b.Right),
            CallExpr c => c.Args.Any(MentionsResult),
            SetLiteralExpr s => s.Elements.Any(MentionsResult),
            _ => false
        };

        // Values of `result` at which `side` (an affine/abs expression of it) equals `value`.
        IEnumerable<object?> Invert(Expr side, object? value)
        {
            switch (side)
            {
                case IdentExpr { Name: "result" }:
                    yield return value;
                    yield break;
                case UnaryExpr { Op: "-" } u when ExprEvaluator.IsNumeric(value):
                    foreach (var v in Invert(u.Operand, -ExprEvaluator.ToDouble(value))) yield return v;
                    yield break;
                case CallExpr { FuncName: "abs", Args.Count: 1 } c when ExprEvaluator.IsNumeric(value):
                    foreach (var v in Invert(c.Args[0], value)) yield return v;
                    foreach (var v in Invert(c.Args[0], -ExprEvaluator.ToDouble(value))) yield return v;
                    yield break;
                case BinaryExpr { Op: "+" or "-" } b when ExprEvaluator.IsNumeric(value):
                {
                    bool left = MentionsResult(b.Left);
                    if (left == MentionsResult(b.Right)) yield break;
                    var other = TryEvaluate(left ? b.Right : b.Left, env);
                    if (!ExprEvaluator.IsNumeric(other)) yield break;
                    double k = ExprEvaluator.ToDouble(other), x = ExprEvaluator.ToDouble(value);
                    double inner = b.Op == "+" ? x - k : left ? x + k : k - x;
                    foreach (var v in Invert(left ? b.Left : b.Right, inner)) yield return v;
                    yield break;
                }
            }
        }

        switch (ensures)
        {
            case BinaryExpr b when b.Op is "<" or "<=" or ">" or ">=" or "==" or "!=":
            {
                bool left = MentionsResult(b.Left);
                if (left == MentionsResult(b.Right)) yield break;
                var other = TryEvaluate(left ? b.Right : b.Left, env);
                foreach (var v in Invert(left ? b.Left : b.Right, other)) yield return v;
                break;
            }
            case BinaryExpr b:
                foreach (var v in EnsuresBoundaries(b.Left, env)) yield return v;
                foreach (var v in EnsuresBoundaries(b.Right, env)) yield return v;
                break;
            case UnaryExpr u:
                foreach (var v in EnsuresBoundaries(u.Operand, env)) yield return v;
                break;
        }
    }

    private static object? TryEvaluate(Expr e, IReadOnlyDictionary<string, object?> env)
    {
        try { return ExprEvaluator.Evaluate(e, env); }
        // Boundary inference visits both sides of short-circuit guards. Only the kernel
        // evaluating the actual postcondition can decide whether an error is reached.
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException or InvalidCastException or FormatException or KeyNotFoundException or NullReferenceException) { return null; }
    }

    private static string NoEffectResultFailure(PreCommitEffect effect) => effect switch
    {
        InvokeExternFnEffect ee =>
            $"ENSURES_UNSATISFIED: no return value the checker tried for extern fn '{ee.ExternDecl.Name}' " +
            $"({string.Join(", ", ee.NamedArgs.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={FormatValue(kv.Value)}"))}) " +
            $"satisfies its `ensures`, so the rest of this turn could not be explored. List the results it can return here in `bounds {{ {ee.ExternDecl.Name}: {{...}} }}`, or fix the contract if no result can satisfy it.",
        _ => $"NO_EFFECT_RESULT: the checker has no result to explore for {effect}."
    };

    private static void ExpandAgentMessage(CheckerContext ctx, WorldState curr, int mi, AgentDecl agent, SuccessorBatch successors)
    {
        var env = curr.Mailbox[mi];
        int cls = ctx.Fairness.Agent[agent.Name];
        var inbound = new TraceMessage(env.Sender, agent.Name, env.MsgType, env.Payload);
        var corrKey = OrgStepKernel.InferCorrelationKey(ctx.Msgs.GetValueOrDefault(env.MsgType), env.Payload);
        var baseNext = curr.Clone();
        baseNext.Mailbox.RemoveAt(mi);

        // Steps, cost and budgets are per correlation: this request's own spend, not other requests'.
        var tally = curr.Tally(env.Corr);
        bool othersSpent = curr.OtherCorrelationsSpent(env.Corr);

        // Harness turn/step cap ensures bounded execution -> deterministic escalation.
        if (tally.Steps >= ctx.MaxAgentSteps)
        {
            ctx.Limit(AgentStepLimitNote(ctx));
            baseNext.Escalations = baseNext.Escalations.Add(new Escalation(agent.EscalatesToRole, corrKey));
            successors.Add(new Successor
            {
                Next = baseNext,
                Principal = $"Harness:{agent.Name}",
                Action = $"max_turns_reached -> escalate {agent.EscalatesToRole}",
                Event = new AgentEscalateEvent(agent.Name, inbound, env.AgentTurn, agent.EscalatesToRole, "max_agent_steps"),
                FairClass = cls,
                Component = corrKey
            });
            return;
        }

        // Formal budget cap: if the next agent step would breach a declared `budget`, halt/escalate instead.
        double nextCost = Math.Round(tally.CostUsd + ctx.AgentStepCostUsd, 6);
        int nextTokens = tally.Tokens + ctx.AgentStepTokens;
        var breached = ctx.Spec.Budgets.FirstOrDefault(b =>
            (b.MaxUsdPerCorrelation is double mu && nextCost > mu + 1e-9)
            || (b.MaxTokensPerCorrelation is int mt && nextTokens > mt));
        if (breached is not null)
        {
            bool escalates = string.Equals(breached.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && breached.EscalateRole is not null;
            if (escalates) baseNext.Escalations = baseNext.Escalations.Add(new Escalation(breached.EscalateRole!, corrKey));
            successors.Add(new Successor
            {
                Next = baseNext,
                Principal = $"Budget:{breached.Name}",
                Action = $"budget_cap -> {breached.OnExceededAction}({breached.EscalateRole ?? "halt"})",
                Event = new AgentEscalateEvent(agent.Name, inbound, env.AgentTurn, escalates ? breached.EscalateRole : null, $"budget:{breached.Name}") { OtherRequestsSpent = othersSpent },
                FairClass = cls,
                Component = corrKey
            });
            return;
        }

        if (!ctx.AgentSpends.TryGetValue(agent.Name, out var toolSpends))
            ctx.AgentSpends[agent.Name] = toolSpends = AgentToolSpends(agent, ctx.Spec, ctx.MaxStates);
        int remaining = agent.MaxTurns - env.AgentTurn - env.AgentToolCalls;

        // Demonic choice A: emit any declared outbound message with any derived payload. Correlation `Id` fields are
        // pinned to the inbound message's (runtime default); after each emit the activation may end or keep going.
        foreach (var route in agent.Emits)
        {
            if (!ctx.Msgs.TryGetValue(route.MsgType, out var outDecl)) continue;
            foreach (var tgt in route.Targets)
            foreach (var outPayload in AgentEmitPayloads(ctx, outDecl, env.Payload, tgt))
            {
                foreach (var spend in toolSpends.TakeWhile(s => s.Calls < remaining))
                foreach (var keepActive in new[] { false, true })
                {
                    if (keepActive && spend.Calls + 1 >= remaining) continue;
                    if (keepActive && tally.Steps + 1 >= ctx.MaxAgentSteps)
                    {
                        ctx.Limit(AgentStepLimitNote(ctx));
                        continue;
                    }
                    if (keepActive && env.AgentTurn + 1 >= ctx.MaxEmitsPerActivation)
                    {
                        ctx.Cov?.LimitReached($"Agent activations were limited to {ctx.MaxEmitsPerActivation} emits each; raise `max_agent_emits_per_activation` (runtime limit: the agent's `turns`) to explore longer emit sequences.");
                        continue;
                    }
                    double toolSpend = spend.Usd;
                    var ns = keepActive ? curr.Clone() : baseNext.Clone();
                    if (keepActive) ns.Mailbox[mi] = env with { AgentTurn = env.AgentTurn + 1, AgentToolCalls = env.AgentToolCalls + spend.Calls };
                    ns.Tallies = ns.Tallies.SetItem(env.Corr, new CorrTally(Math.Round(nextCost + toolSpend, 6), nextTokens, tally.Steps + 1));
                    if (tgt != "External")
                        ns.Mailbox.Add(new MsgEnvelope(agent.Name, tgt, route.MsgType, outPayload, Corr: env.Corr));
                    string? failure = ns.PendingCount > ctx.MaxMailbox
                        ? $"MailboxLimitExceeded (maxMailboxes={ctx.MaxMailbox}, produced={ns.PendingCount})"
                        : null;
                    successors.Add(new Successor
                    {
                        Next = ns,
                        Principal = $"Agent:{agent.Name}",
                        Action = $"nondet emit {route.MsgType}({FormatPayload(outPayload)}) -> {tgt}" +
                                 (toolSpend > 0 ? $" [tool spend ${toolSpend.ToString(CultureInfo.InvariantCulture)}]" : "") +
                                 (keepActive ? " [activation continues]" : ""),
                        Event = new AgentEmitEvent(agent.Name, inbound, new TraceMessage(agent.Name, tgt, route.MsgType, outPayload), env.AgentTurn, toolSpend, keepActive) { OtherRequestsSpent = othersSpent },
                        FairClass = cls,
                        Component = corrKey,
                        Failure = failure,
                        FailureKind = failure is null ? null : "MailboxLimitExceeded"
                    });
                }
            }
        }

        // Demonic choice B: the agent escalates to its declared human role. The activation's model call is a paid step,
        // and it may have spent its remaining turns on priced tool calls before giving up. The runtime only escalates
        // activations that never emitted; escalating after an emit is a checker shortcut that ends the activation, so
        // it costs nothing more.
        bool paidEscalation = env.AgentTurn == 0;
        if (!ctx.AgentSpends.TryGetValue(agent.Name + "|escalate", out var escalationSpends))
            ctx.AgentSpends[agent.Name + "|escalate"] = escalationSpends = AgentToolSpends(agent, ctx.Spec, ctx.MaxStates, agent.MaxTurns);
        foreach (var spend in paidEscalation ? escalationSpends.TakeWhile(s => s.Calls <= Math.Max(remaining, 0)) : escalationSpends.Take(1))
        {
            double toolSpend = spend.Usd;
            var esc = baseNext.Clone();
            esc.Escalations = esc.Escalations.Add(new Escalation(agent.EscalatesToRole, corrKey));
            if (paidEscalation)
                esc.Tallies = esc.Tallies.SetItem(env.Corr, new CorrTally(Math.Round(nextCost + toolSpend, 6), nextTokens, tally.Steps + 1));
            successors.Add(new Successor
            {
                Next = esc,
                Principal = $"Agent:{agent.Name}",
                Action = $"escalate -> {agent.EscalatesToRole}" +
                         (toolSpend > 0 ? $" [tool spend ${toolSpend.ToString(CultureInfo.InvariantCulture)}]" : ""),
                Event = new AgentEscalateEvent(agent.Name, inbound, env.AgentTurn, agent.EscalatesToRole, "voluntary") { ToolSpendUsd = toolSpend, OtherRequestsSpent = othersSpent },
                FairClass = cls,
                Component = corrKey
            });
        }
    }

    private static string MailboxLimitNote(CheckerContext ctx) =>
        $"Pending messages were limited to {ctx.MaxMailbox}; while that many were waiting, further world inputs, role responses and role-task timeouts were not explored. Raise `max_mailboxes` to explore them.";

    private static string AgentStepLimitNote(CheckerContext ctx) =>
        $"Agent steps were limited to {ctx.MaxAgentSteps} per correlation (the runtime does not enforce this limit); later activations were explored only as a harness escalation. Raise `max_agent_steps` to explore more agent steps.";

    private static string RepeatTickLimitNote(CheckerContext ctx) =>
        $"Repeating timers and reminders were limited to {ctx.MaxRepeatTicks} ticks each; raise `max_repeat_ticks` to explore later ticks.";

    private static List<Dictionary<string, object?>> AgentEmitPayloads(CheckerContext ctx, MsgDecl outDecl, Dictionary<string, object?> inbound, string? targetActor)
    {
        var key = new System.Text.StringBuilder(outDecl.Name);
        if (targetActor is not null) key.Append("->").Append(targetActor);
        if (ctx.PinAgentKeys)
        {
            foreach (var f in outDecl.Fields)
            {
                if (f.TypeName != "Id" || !inbound.TryGetValue(f.Name, out var v) || v is null or "") continue;
                key.Append('|').Append(f.Name).Append('=');
                AppendValue(key, v, null);
            }
        }
        var k = key.ToString();
        if (!ctx.AgentPayloads.TryGetValue(k, out var list))
            ctx.AgentPayloads[k] = list = EnumerateMessagePayloads(outDecl, ctx, ctx.PinAgentKeys ? inbound : null, targetActor).ToList();
        return list;
    }

    private static void ExpandRoleTasks(CheckerContext ctx, WorldState curr, SuccessorBatch successors)
    {
        HashSet<PendingRoleTask>? expanded = curr.RoleTasks.Count > 1 ? new HashSet<PendingRoleTask>() : null;
        for (int ai = 0; ai < curr.RoleTasks.Count; ai++)
        {
            var pending = curr.RoleTasks[ai];
            if (expanded is not null && !expanded.Add(pending)) continue;
            int cls = ctx.Fairness.ForRole(pending.RoleName);
            var actor = ctx.Actors.GetValueOrDefault(pending.ActorName);

            // Choice 1: the role responds with any valid typed response from the task's finite domain.
            if (curr.PendingCount >= ctx.MaxMailbox)
                ctx.Limit(MailboxLimitNote(ctx), suppressesFairStep: true);
            else if (ctx.RoleTaskDecls.TryGetValue(pending.TaskName, out var taskDecl))
            {
                foreach (var resp in EnumerateRoleTaskResponses(taskDecl, ctx))
                {
                    var respState = curr.Clone();
                    respState.RoleTasks = respState.RoleTasks.RemoveAt(ai);
                    var payload = RoleTaskCodec.MaterializeResponsePayload(
                        actor, pending.Key, pending.RoleName, $"role:{pending.RoleName}", pending.BoundHash, resp);
                    respState.Mailbox.Add(new MsgEnvelope(pending.RoleName, pending.ActorName, pending.TaskName, payload, Corr: pending.Corr));
                    successors.Add(new Successor
                    {
                        Next = respState,
                        Principal = $"Role:{pending.RoleName}",
                        Action = $"respond {pending.TaskName}({FormatPayload(resp)})[{pending.Key}]" + (string.IsNullOrEmpty(pending.BoundHash) ? "" : $" hash={pending.BoundHash}"),
                        Event = new RoleTaskEvent(pending.RoleName, pending.ActorName, pending.Key, pending.TaskName, pending.BoundHash, "respond", null, resp),
                        FairClass = cls,
                        Component = pending.Key
                    });
                }
            }

            // Choice 2: the role hits its SLA timeout (escalate or expire). Hosts also time out roles without an `sla`,
            // using their own default, so the choice exists either way.
            string hostDefault = ctx.Roles.TryGetValue(pending.RoleName, out var slaRole) && DurationParser.TryParse(slaRole.SlaDuration, out _)
                ? ""
                : " [host default timeout]";
            var timeoutState = curr.Clone();
            timeoutState.RoleTasks = timeoutState.RoleTasks.RemoveAt(ai);
            if (ctx.Roles.TryGetValue(pending.RoleName, out var rdecl) && rdecl.TimeoutAction == "escalate" && rdecl.EscalateTarget is not null)
            {
                timeoutState.RoleTasks = timeoutState.RoleTasks.Add(pending with { RoleName = rdecl.EscalateTarget });
                successors.Add(new Successor
                {
                    Next = timeoutState,
                    Principal = $"Role:{pending.RoleName}",
                    Action = $"sla_timeout -> escalate({rdecl.EscalateTarget}){hostDefault}",
                    Event = new RoleTaskEvent(pending.RoleName, pending.ActorName, pending.Key, pending.TaskName, pending.BoundHash, "escalate", rdecl.EscalateTarget),
                    FairClass = cls,
                    Component = pending.Key
                });
            }
            else
            {
                var timeoutMsgType = OrgStepKernel.RoleTaskTimeoutMsgType(pending.TaskName);
                bool hasTimeoutHandler = actor is not null && actor.Handlers.Any(h =>
                    h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutMsgType);
                if (hasTimeoutHandler)
                {
                    if (curr.PendingCount < ctx.MaxMailbox)
                    {
                        var tPayload = RoleTaskCodec.MaterializeTimeoutPayload(actor, pending.Key, pending.RoleName, pending.TaskName, pending.BoundHash);
                        timeoutState.Mailbox.Add(new MsgEnvelope(OrgStepKernel.RoleTaskTimeoutSender, pending.ActorName, timeoutMsgType, tPayload, Corr: pending.Corr));
                        successors.Add(new Successor
                        {
                            Next = timeoutState,
                            Principal = $"Role:{pending.RoleName}",
                            Action = $"sla_expire({pending.TaskName}, {pending.Key}){hostDefault}",
                            Event = new RoleTaskEvent(pending.RoleName, pending.ActorName, pending.Key, pending.TaskName, pending.BoundHash, "expire", null),
                            FairClass = cls,
                            Component = pending.Key
                        });
                    }
                    else ctx.Limit(MailboxLimitNote(ctx), suppressesFairStep: true);
                }
                else
                {
                    timeoutState.Escalations = timeoutState.Escalations.Add(new Escalation(pending.RoleName, pending.Key));
                    successors.Add(new Successor
                    {
                        Next = timeoutState,
                        Principal = $"Role:{pending.RoleName}",
                        Action = $"sla_expire({pending.TaskName}, {pending.Key}){hostDefault}",
                        Event = new RoleTaskEvent(pending.RoleName, pending.ActorName, pending.Key, pending.TaskName, pending.BoundHash, "expire", null),
                        FairClass = cls,
                        Component = pending.Key
                    });
                }
            }
        }
    }

    private static List<Dictionary<string, object?>> EnumerateRoleTaskResponses(RoleTaskDecl task, CheckerContext ctx)
    {
        var list = new List<Dictionary<string, object?>> { new(StringComparer.Ordinal) };
        foreach (var rf in task.ResponseFields)
        {
            var dom = ctx.Domains.RoleTaskFieldDomain(task, rf);
            var next = new List<Dictionary<string, object?>>();
            foreach (var p in list)
            {
                foreach (var v in dom)
                {
                    if (next.Count >= ctx.MaxStates)
                        throw new ExpansionException($"Role task '{task.Name}' response domain exceeded MaxStates={ctx.MaxStates}.");
                    var copy = new Dictionary<string, object?>(p, StringComparer.Ordinal) { [rf.Name] = v };
                    next.Add(copy);
                }
            }
            list = next;
        }
        return list;
    }

    private static void ExpandTimers(CheckerContext ctx, WorldState curr, SuccessorBatch successors)
    {
        foreach (var tm in curr.ActiveTimers)
        {
            if (!ctx.Actors.TryGetValue(tm.ActorName, out var actor)) continue;
            var handler = actor.Handlers.FirstOrDefault(h => h.HandlerKind == "timer" && h.MsgType == OrgStepKernel.TimerMsgType(tm.Name));

            // Choice A: the timer fires (up to MaxRepeatTicks times for repeating timers).
            var counter = new TickCounter(false, tm.ActorName, tm.Key, tm.Name);
            int firedCount = curr.RepeatingTickCounts.GetValueOrDefault(counter);
            if (handler is not null && (!tm.IsRepeating || firedCount < ctx.MaxRepeatTicks))
            {
                var fire = curr.Clone();
                if (!tm.IsRepeating) fire.ActiveTimers = fire.ActiveTimers.Remove(tm);
                else fire.RepeatingTickCounts = fire.RepeatingTickCounts.SetItem(counter, firedCount + 1);
                StartTick(ctx, curr, fire, actor, tm, handler, TurnKind.Timer, successors);
            }
            else if (handler is not null)
                ctx.Limit(RepeatTickLimitNote(ctx)); // an ephemeral timer may stop anyway (see choice B)

            // Choice B: the ephemeral timer is silently lost on actor deactivation / pod crash.
            var drop = curr.Clone();
            drop.ActiveTimers = drop.ActiveTimers.Remove(tm);
            successors.Add(new Successor
            {
                Next = drop,
                Principal = $"Timer:{tm.ActorName}[{tm.Key}]",
                Action = $"timer {tm.Name} lost (ephemeral crash/deactivation)",
                Event = new TickEvent(tm.ActorName, tm.Key, tm.Name, false, true, [], TurnOutcome.Dropped),
                Component = tm.Key
            });
        }
    }

    private static void ExpandReminders(CheckerContext ctx, WorldState curr, SuccessorBatch successors)
    {
        // Durable reminders survive crashes and are never dropped.
        foreach (var rm in curr.ActiveReminders)
        {
            if (!ctx.Actors.TryGetValue(rm.ActorName, out var actor)) continue;
            var handler = actor.Handlers.FirstOrDefault(h => h.HandlerKind == "reminder" && h.MsgType == OrgStepKernel.ReminderMsgType(rm.Name));
            if (handler is null) continue;
            var counter = new TickCounter(true, rm.ActorName, rm.Key, rm.Name);
            int firedCount = curr.RepeatingTickCounts.GetValueOrDefault(counter);
            if (rm.IsRepeating && firedCount >= ctx.MaxRepeatTicks)
            {
                ctx.Limit(RepeatTickLimitNote(ctx), suppressesFairStep: true);
                continue;
            }

            var fire = curr.Clone();
            if (!rm.IsRepeating) fire.ActiveReminders = fire.ActiveReminders.Remove(rm);
            else fire.RepeatingTickCounts = fire.RepeatingTickCounts.SetItem(counter, firedCount + 1);
            StartTick(ctx, curr, fire, actor, rm, handler, TurnKind.Reminder, successors);
        }
    }

    private static void StartTick(CheckerContext ctx, WorldState curr, WorldState fire, ActorDecl actor, ScheduledTick tick, ActorHandler handler, TurnKind kind, SuccessorBatch successors)
    {
        EnsureActorInstance(fire, actor, tick.Key);
        ctx.Cov?.HandlerInvoked(handler);
        string sender = kind == TurnKind.Timer ? OrgStepKernel.TimerSender : OrgStepKernel.ReminderSender;
        var run = new TurnRun
        {
            PreTurn = fire,
            Actor = actor,
            Key = tick.Key,
            Handler = handler,
            Kind = kind,
            TickName = tick.Name,
            ActionPrefix = kind == TurnKind.Timer ? $"on timer {tick.Name}" : $"on reminder {tick.Name}",
            Envelope = new OrgEnvelope("m", "c", sender, actor.Name, handler.MsgType, new Dictionary<string, object?>(StringComparer.Ordinal)),
            Corr = tick.Corr
        };
        StartTurn(ctx, run, successors);
    }

    private static void ExpandResumes(CheckerContext ctx, WorldState curr, SuccessorBatch successors)
    {
        for (int si = 0; si < curr.SuspendedTurns.Count; si++)
        {
            var susp = curr.SuspendedTurns[si];
            var session0 = susp.Session;
            var actor = session0.Actor;
            var handler = session0.Handler;
            var (kind, name, _, _, candidates, budgetExceeded) = ResolveEffect(ctx, session0, susp.Pending, curr.Tunables);
            if (budgetExceeded)
            {
                successors.Add(new Successor
                {
                    Next = curr,
                    Principal = $"{actor.Name}[{session0.EntityKey}]",
                    Action = $"resume reentrant {session0.Envelope.MsgType} [state limit exceeded while branching tunables for {name}]",
                    Event = new ActorResumeEvent(actor.Name, session0.EntityKey, new TraceMessage(session0.Envelope.Sender, actor.Name, session0.Envelope.MsgType, session0.Envelope.Payload), [], TurnOutcome.GuardBlocked),
                    FairClass = ctx.Fairness.ForHandler(handler, session0.EntityKey),
                    Component = session0.EntityKey,
                    Failure = $"StateLimitExceeded (maxStates={ctx.MaxStates})",
                    FailureKind = "StateLimitExceeded"
                });
                continue;
            }

            foreach (var (value, label, tunables, nextStateTunables, _) in candidates)
            {
                var resumed = curr.Clone();
                resumed.Tunables = nextStateTunables;
                resumed.SuspendedTurns = resumed.SuspendedTurns.RemoveAt(si);
                EnsureActorInstance(resumed, actor, session0.EntityKey);
                var session = session0.Fork();
                // The runtime re-acquires the actor lock and rebases the turn onto the latest committed state.
                session.RebaseState(resumed.ActorStates[actor.Name][session0.EntityKey].ForTurn());
                var run = new TurnRun
                {
                    PreTurn = resumed,
                    Actor = actor,
                    Key = session0.EntityKey,
                    Handler = handler,
                    Kind = TurnKind.Resume,
                    SuspendedIndex = si,
                    ActionPrefix = $"resume reentrant {session0.Envelope.MsgType} [{(label.Length > 0 ? label.Trim(' ', '[', ']') : name)}]",
                    Envelope = session0.Envelope,
                    Corr = susp.Corr
                };
                var guards = ctx.RecordGuards ? new List<GuardEvaluation>() : null;
                var first = Observe(ctx, guards, () => session.Resume(susp.Pending.ContinuationId, value));
                Drive(ctx, run, session, first, 0.0, [new EffectResult(kind, name, value, tunables)], "", guards, nextStateTunables, successors);
            }
        }
    }
}
