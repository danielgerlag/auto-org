using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record VerificationStep(string Principal, string Action, string StateSummary);

public sealed record VerificationReport(
    string VerifyName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty,
    string? FailureKind, // "SafetyInvariant" | "TemporalLiveness"
    IReadOnlyList<VerificationStep>? CounterexampleTrace);

public static class OrgModelChecker
{
    private sealed record MsgEnvelope(string Sender, string Target, string MsgType, Dictionary<string, object?> Payload);
    private sealed record PendingApproval(string ActorName, string Key, string RoleName, string BoundHash);
    private sealed record ScheduledTick(string ActorName, string Key, string Name, bool IsRepeating);
    private sealed record SuspendedReentrantTurn(
        string ActorName,
        string Key,
        string MsgType,
        string Sender,
        string ParamName,
        Dictionary<string, object?> Payload,
        IReadOnlyList<ActorStmt> RemainingStmts,
        int ResumeIdx,
        Dictionary<string, object?> Locals,
        string PendingKind, // "call" | "judge" | "extern"
        string? PendingVarName,
        string PendingTargetName,
        string? PendingOpName);

    private sealed class WorldState
    {
        // ActorName -> Key -> Field -> Value
        public Dictionary<string, Dictionary<string, Dictionary<string, object?>>> ActorStates { get; init; } = new(StringComparer.Ordinal);
        public List<MsgEnvelope> Mailbox { get; init; } = [];
        public List<PendingApproval> Approvals { get; init; } = [];
        public HashSet<ScheduledTick> ActiveTimers { get; init; } = [];
        public HashSet<ScheduledTick> ActiveReminders { get; init; } = [];
        public HashSet<string> FiredRepeatingTicks { get; init; } = new(StringComparer.Ordinal);
        public List<SuspendedReentrantTurn> SuspendedTurns { get; init; } = [];
        public HashSet<string> FiredWorldInputs { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> EscalatedKeys { get; init; } = new(StringComparer.Ordinal);
        public int AgentStepCount { get; init; }
        public double CorrelationCostUsd { get; set; }
        public int CorrelationTokens { get; set; }

        public WorldState Clone()
        {
            var actorsCopy = new Dictionary<string, Dictionary<string, Dictionary<string, object?>>>(StringComparer.Ordinal);
            foreach (var (an, byKey) in ActorStates)
            {
                var kc = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
                foreach (var (k, fields) in byKey)
                {
                    var fc = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (fn, fv) in fields)
                        fc[fn] = fv is HashSet<string> hs ? new HashSet<string>(hs, StringComparer.Ordinal) : fv;
                    kc[k] = fc;
                }
                actorsCopy[an] = kc;
            }
            return new WorldState
            {
                ActorStates = actorsCopy,
                Mailbox = new List<MsgEnvelope>(Mailbox),
                Approvals = new List<PendingApproval>(Approvals),
                ActiveTimers = new HashSet<ScheduledTick>(ActiveTimers),
                ActiveReminders = new HashSet<ScheduledTick>(ActiveReminders),
                FiredRepeatingTicks = new HashSet<string>(FiredRepeatingTicks, StringComparer.Ordinal),
                SuspendedTurns = new List<SuspendedReentrantTurn>(SuspendedTurns),
                FiredWorldInputs = new HashSet<string>(FiredWorldInputs, StringComparer.Ordinal),
                EscalatedKeys = new HashSet<string>(EscalatedKeys, StringComparer.Ordinal),
                AgentStepCount = AgentStepCount,
                CorrelationCostUsd = CorrelationCostUsd,
                CorrelationTokens = CorrelationTokens
            };
        }

        public string Fingerprint()
        {
            var sb = new StringBuilder();
            foreach (var an in ActorStates.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                sb.Append(an).Append('{');
                foreach (var k in ActorStates[an].Keys.OrderBy(x => x, StringComparer.Ordinal))
                {
                    sb.Append(k).Append(':');
                    foreach (var fn in ActorStates[an][k].Keys.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        var val = ActorStates[an][k][fn];
                        var vs = val is IEnumerable<string> set
                            ? "[" + string.Join(",", set.OrderBy(x => x, StringComparer.Ordinal)) + "]"
                            : val?.ToString() ?? "null";
                        sb.Append(fn).Append('=').Append(vs).Append(';');
                    }
                }
                sb.Append('}');
            }
            sb.Append("|M:");
            foreach (var m in Mailbox)
            {
                sb.Append(m.Sender).Append("->").Append(m.Target).Append(':').Append(m.MsgType).Append('(');
                foreach (var kv in m.Payload.OrderBy(x => x.Key, StringComparer.Ordinal))
                    sb.Append(kv.Key).Append('=').Append(kv.Value).Append(',');
                sb.Append(");");
            }
            sb.Append("|A:");
            foreach (var a in Approvals.OrderBy(x => $"{x.ActorName}:{x.Key}:{x.RoleName}:{x.BoundHash}", StringComparer.Ordinal))
                sb.Append($"{a.ActorName}:{a.Key}:{a.RoleName}:{a.BoundHash};");
            if (ActiveTimers.Count > 0)
            {
                sb.Append("|TM:");
                foreach (var t in ActiveTimers.OrderBy(x => $"{x.ActorName}:{x.Key}:{x.Name}", StringComparer.Ordinal))
                    sb.Append($"{t.ActorName}:{t.Key}:{t.Name}:{(t.IsRepeating ? 1 : 0)};");
            }
            if (ActiveReminders.Count > 0)
            {
                sb.Append("|RM:");
                foreach (var r in ActiveReminders.OrderBy(x => $"{x.ActorName}:{x.Key}:{x.Name}", StringComparer.Ordinal))
                    sb.Append($"{r.ActorName}:{r.Key}:{r.Name}:{(r.IsRepeating ? 1 : 0)};");
            }
            if (FiredRepeatingTicks.Count > 0)
                sb.Append("|FT:").Append(string.Join(",", FiredRepeatingTicks.OrderBy(x => x, StringComparer.Ordinal)));
            if (SuspendedTurns.Count > 0)
            {
                sb.Append("|ST:");
                foreach (var s in SuspendedTurns)
                {
                    sb.Append($"{s.ActorName}:{s.Key}:{s.MsgType}@{s.ResumeIdx}(");
                    foreach (var kv in s.Payload.OrderBy(x => x.Key, StringComparer.Ordinal))
                        sb.Append(kv.Key).Append('=').Append(kv.Value).Append(',');
                    sb.Append('|');
                    foreach (var kv in s.Locals.OrderBy(x => x.Key, StringComparer.Ordinal))
                        sb.Append(kv.Key).Append('=').Append(kv.Value).Append(',');
                    sb.Append(");");
                }
            }
            sb.Append("|W:").Append(string.Join(",", FiredWorldInputs.OrderBy(x => x, StringComparer.Ordinal)));
            sb.Append("|E:").Append(string.Join(",", EscalatedKeys.OrderBy(x => x, StringComparer.Ordinal)));
            sb.Append("|S:").Append(AgentStepCount);
            sb.Append("|C:").Append(CorrelationCostUsd.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append("|T:").Append(CorrelationTokens);
            return sb.ToString();
        }

        public string Summarize()
        {
            var parts = new List<string>();
            foreach (var (an, byKey) in ActorStates)
            {
                foreach (var (k, fields) in byKey)
                {
                    var fstr = string.Join(", ", fields.Select(kv =>
                        kv.Value is IEnumerable<string> hs
                            ? $"{kv.Key}={{{string.Join(",", hs)}}}"
                            : $"{kv.Key}={kv.Value}"));
                    parts.Add($"{an}[{k}]({fstr})");
                }
            }
            if (EscalatedKeys.Count > 0)
                parts.Add($"Escalated={{{string.Join(",", EscalatedKeys)}}}");
            return string.Join(" | ", parts);
        }
    }

    public static VerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStates = 50_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var agents = spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var judges = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        var roles = spec.Roles.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);

        int maxMailbox = verify.Bounds.TryGetValue("MaxMailboxes", out var mb) ? Convert.ToInt32(mb[0]) : 4;
        int maxAgentSteps = verify.Bounds.TryGetValue("MaxAgentSteps", out var mas) ? Convert.ToInt32(mas[0]) : 4;

        var initial = BuildInitialState(spec, verify);
        var initFp = initial.Fingerprint();
        var visited = new HashSet<string>(StringComparer.Ordinal) { initFp };
        var stateByFp = new Dictionary<string, (WorldState State, List<VerificationStep> Trace)>(StringComparer.Ordinal)
        {
            [initFp] = (initial, [])
        };
        var reverseAdj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var queue = new Queue<(WorldState State, List<VerificationStep> Trace)>();
        queue.Enqueue((initial, []));

        int transitions = 0;

        while (queue.Count > 0 && visited.Count < maxStates)
        {
            var (curr, trace) = queue.Dequeue();
            var currFp = curr.Fingerprint();

            // 1. Check all safety invariants (`always`) on current state
            var violatedInv = CheckAssertions(curr, verify.Invariants);
            if (violatedInv is not null)
            {
                sw.Stop();
                return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                    violatedInv, "SafetyInvariant", trace);
            }

            var successors = new List<(WorldState Next, VerificationStep Step)>();

            // 2. External world stimuli (each bounded payload fired at most once)
            if (curr.Mailbox.Count < maxMailbox)
            {
                foreach (var ext in verify.ExternalEmits)
                {
                    if (!msgs.TryGetValue(ext.MsgType, out var mdecl)) continue;
                    foreach (var payload in EnumerateMessagePayloads(mdecl, verify, enums))
                    {
                        var keyTag = $"{ext.ExternalName}:{ext.MsgType}:" +
                                     string.Join(",", payload.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
                        if (curr.FiredWorldInputs.Contains(keyTag)) continue;

                        var ns = curr.Clone();
                        ns.FiredWorldInputs.Add(keyTag);
                        ns.Mailbox.Add(new MsgEnvelope(ext.ExternalName, ext.TargetActor, ext.MsgType, payload));
                        successors.Add((ns, new VerificationStep(
                            $"World:{ext.ExternalName}",
                            $"emit {ext.MsgType}({FormatPayload(payload)}) -> {ext.TargetActor}",
                            ns.Summarize())));
                    }
                }
            }

            // 3. Process Mailbox messages (Actors deterministically + Judge/Tool branching; Agents nondeterministically)
            for (int mi = 0; mi < curr.Mailbox.Count; mi++)
            {
                var env = curr.Mailbox[mi];

                if (actors.TryGetValue(env.Target, out var actor))
                {
                    var handler = actor.Handlers.FirstOrDefault(h =>
                        h.MsgType == env.MsgType && (env.Sender == "*" || h.AllowedSources.Contains(env.Sender) || h.AllowedSources.Contains("*")));

                    var baseNext = curr.Clone();
                    baseNext.Mailbox.RemoveAt(mi);

                    if (handler is null)
                    {
                        successors.Add((baseNext, new VerificationStep(actor.Name, $"drop unhandled {env.MsgType}", baseNext.Summarize())));
                        continue;
                    }

                    string instanceKey = ResolveActorKey(actor, env.Payload);
                    EnsureActorInstance(baseNext, actor, instanceKey);
                    var rollbackSnapshot = baseNext.Clone();

                    foreach (var (afterActor, desc) in ExecuteActorStatements(
                        baseNext, rollbackSnapshot, actor, instanceKey, handler.ParamName, env.Payload,
                        handler.Body, 0, new Dictionary<string, object?>(StringComparer.Ordinal),
                        spec, verify, decisions, judges, enums,
                        allowReentrantYield: (actor.IsReentrant || handler.IsReentrant) && curr.SuspendedTurns.Count < 2,
                        msgType: env.MsgType,
                        sender: env.Sender))
                    {
                        if (afterActor.Mailbox.Count <= maxMailbox)
                        {
                            successors.Add((afterActor, new VerificationStep(
                                $"{actor.Name}[{instanceKey}]",
                                $"on {env.MsgType} from {env.Sender}{desc}",
                                afterActor.Summarize())));
                        }
                    }
                }
                else if (agents.TryGetValue(env.Target, out var agent))
                {
                    var baseNext = curr.Clone();
                    baseNext.Mailbox.RemoveAt(mi);

                    // Harness turn/step cap ensures bounded execution -> deterministic escalation!
                    if (curr.AgentStepCount >= maxAgentSteps)
                    {
                        var escState = curr.Clone();
                        escState.Mailbox.RemoveAt(mi);
                        var corrKey = env.Payload.Values.FirstOrDefault()?.ToString() ?? "global";
                        escState.EscalatedKeys.Add($"{agent.EscalatesToRole}:{corrKey}");
                        successors.Add((escState, new VerificationStep(
                            $"Harness:{agent.Name}",
                            $"max_turns_reached -> escalate {agent.EscalatesToRole}",
                            escState.Summarize())));
                        continue;
                    }

                    // Formal budget cap enforcement: if next agent step would breach a declared `budget`, halt/escalate instead!
                    double stepCostUsd = verify.Bounds.TryGetValue("AgentStepCostUsd", out var costVals) && costVals.Count > 0
                        ? Convert.ToDouble(costVals[0], System.Globalization.CultureInfo.InvariantCulture)
                        : 0.25;
                    int stepTokens = verify.Bounds.TryGetValue("AgentStepTokens", out var tokVals) && tokVals.Count > 0
                        ? Convert.ToInt32(tokVals[0], System.Globalization.CultureInfo.InvariantCulture)
                        : 1000;
                    double nextCost = Math.Round(curr.CorrelationCostUsd + stepCostUsd, 6);
                    int nextTokens = curr.CorrelationTokens + stepTokens;

                    var breachedBudget = spec.Budgets.FirstOrDefault(b =>
                        (b.MaxUsdPerCorrelation is double mu && nextCost > mu + 1e-9)
                        || (b.MaxTokensPerCorrelation is int mt && nextTokens > mt));
                    if (breachedBudget is not null)
                    {
                        var bState = curr.Clone();
                        bState.Mailbox.RemoveAt(mi);
                        var corrKey = env.Payload.Values.FirstOrDefault()?.ToString() ?? "global";
                        if (string.Equals(breachedBudget.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && breachedBudget.EscalateRole is not null)
                            bState.EscalatedKeys.Add($"{breachedBudget.EscalateRole}:{corrKey}");
                        successors.Add((bState, new VerificationStep(
                            $"Budget:{breachedBudget.Name}",
                            $"budget_cap -> {breachedBudget.OnExceededAction}({breachedBudget.EscalateRole ?? "halt"})",
                            bState.Summarize())));
                        continue;
                    }

                    // Demonic non-determinism Choice A: Agent emits ANY declared outbound message with ANY bounded values!
                    foreach (var route in agent.Emits)
                    {
                        if (!msgs.TryGetValue(route.MsgType, out var outDecl)) continue;
                        foreach (var outPayload in EnumerateMessagePayloads(outDecl, verify, enums, pinKeyFrom: env.Payload))
                        {
                            foreach (var tgt in route.Targets)
                            {
                                var ns = new WorldState
                                {
                                    ActorStates = baseNext.Clone().ActorStates,
                                    Mailbox = new List<MsgEnvelope>(baseNext.Mailbox) { new(agent.Name, tgt, route.MsgType, outPayload) },
                                    Approvals = new List<PendingApproval>(baseNext.Approvals),
                                    FiredWorldInputs = new HashSet<string>(baseNext.FiredWorldInputs, StringComparer.Ordinal),
                                    EscalatedKeys = new HashSet<string>(baseNext.EscalatedKeys, StringComparer.Ordinal),
                                    AgentStepCount = curr.AgentStepCount + 1,
                                    CorrelationCostUsd = nextCost,
                                    CorrelationTokens = nextTokens
                                };
                                if (ns.Mailbox.Count <= maxMailbox)
                                {
                                    successors.Add((ns, new VerificationStep(
                                        $"Agent:{agent.Name}",
                                        $"nondet emit {route.MsgType}({FormatPayload(outPayload)}) -> {tgt}",
                                        ns.Summarize())));
                                }
                            }
                        }
                    }

                    // Demonic non-determinism Choice B: Agent voluntarily escalates to its declared human Role
                    {
                        var esc = baseNext.Clone();
                        var corrKey = env.Payload.Values.FirstOrDefault()?.ToString() ?? "global";
                        esc.EscalatedKeys.Add($"{agent.EscalatesToRole}:{corrKey}");
                        successors.Add((esc, new VerificationStep(
                            $"Agent:{agent.Name}",
                            $"escalate -> {agent.EscalatesToRole}",
                            esc.Summarize())));
                    }
                }
            }

            // 4. Human Role Non-Determinism (Approve, Reject, or SLA Timeout!)
            for (int ai = 0; ai < curr.Approvals.Count; ai++)
            {
                var pending = curr.Approvals[ai];

                // Choice 1: Role approves on bound hash
                if (curr.Mailbox.Count < maxMailbox)
                {
                    var approveState = curr.Clone();
                    approveState.Approvals.RemoveAt(ai);
                    approveState.Mailbox.Add(new MsgEnvelope(
                        pending.RoleName,
                        pending.ActorName,
                        "ApprovalGranted",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["task_id"] = pending.Key,
                            ["role"] = pending.RoleName,
                            ["payload_hash"] = pending.BoundHash
                        }));
                    successors.Add((approveState, new VerificationStep(
                        $"Role:{pending.RoleName}",
                        $"approve({pending.Key}, hash={pending.BoundHash})",
                        approveState.Summarize())));
                }

                // Choice 2: Role rejects or hits SLA timeout
                var timeoutState = curr.Clone();
                timeoutState.Approvals.RemoveAt(ai);
                if (roles.TryGetValue(pending.RoleName, out var rdecl) && rdecl.TimeoutAction == "escalate" && rdecl.EscalateTarget is not null)
                {
                    timeoutState.Approvals.Add(pending with { RoleName = rdecl.EscalateTarget });
                    successors.Add((timeoutState, new VerificationStep(
                        $"Role:{pending.RoleName}",
                        $"sla_timeout -> escalate({rdecl.EscalateTarget})",
                        timeoutState.Summarize())));
                }
                else
                {
                    timeoutState.EscalatedKeys.Add($"{pending.RoleName}:{pending.Key}");
                    successors.Add((timeoutState, new VerificationStep(
                        $"Role:{pending.RoleName}",
                        $"reject_or_sla_default_reject({pending.Key})",
                        timeoutState.Summarize())));
                }
            }

            // 4b. Ephemeral Timers (nondeterministically Fire OR Drop on crash/deactivation!)
            foreach (var tm in curr.ActiveTimers.ToList())
            {
                if (!actors.TryGetValue(tm.ActorName, out var tActor)) continue;
                var tHandler = tActor.Handlers.FirstOrDefault(h =>
                    h.HandlerKind == "timer" && h.MsgType == OrgStepKernel.TimerMsgType(tm.Name));

                // Choice A: Timer fires
                var tickTag = $"tm:{tm.ActorName}:{tm.Key}:{tm.Name}";
                if (tHandler is not null && (!tm.IsRepeating || !curr.FiredRepeatingTicks.Contains(tickTag)))
                {
                    var fireState = curr.Clone();
                    if (!tm.IsRepeating) fireState.ActiveTimers.Remove(tm);
                    else fireState.FiredRepeatingTicks.Add(tickTag);
                    EnsureActorInstance(fireState, tActor, tm.Key);
                    var rb = fireState.Clone();
                    var emptyPayload = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (afterTick, desc) in ExecuteActorStatements(
                        fireState, rb, tActor, tm.Key, tHandler.ParamName, emptyPayload,
                        tHandler.Body, 0, new Dictionary<string, object?>(StringComparer.Ordinal),
                        spec, verify, decisions, judges, enums,
                        allowReentrantYield: (tActor.IsReentrant || tHandler.IsReentrant) && curr.SuspendedTurns.Count < 2,
                        msgType: tHandler.MsgType,
                        sender: OrgStepKernel.TimerSender))
                    {
                        if (afterTick.Mailbox.Count <= maxMailbox)
                            successors.Add((afterTick, new VerificationStep($"{tm.ActorName}[{tm.Key}]", $"on timer {tm.Name}{desc}", afterTick.Summarize())));
                    }
                }

                // Choice B: Ephemeral timer silently lost on actor deactivation / pod crash!
                var dropState = curr.Clone();
                dropState.ActiveTimers.Remove(tm);
                successors.Add((dropState, new VerificationStep($"Timer:{tm.ActorName}[{tm.Key}]", $"timer {tm.Name} lost (ephemeral crash/deactivation)", dropState.Summarize())));
            }

            // 4c. Durable Reminders (survive crashes; fire with fairness — never dropped!)
            foreach (var rm in curr.ActiveReminders.ToList())
            {
                if (!actors.TryGetValue(rm.ActorName, out var rActor)) continue;
                var rHandler = rActor.Handlers.FirstOrDefault(h =>
                    h.HandlerKind == "reminder" && h.MsgType == OrgStepKernel.ReminderMsgType(rm.Name));
                if (rHandler is null) continue;

                var tickTag = $"rm:{rm.ActorName}:{rm.Key}:{rm.Name}";
                if (rm.IsRepeating && curr.FiredRepeatingTicks.Contains(tickTag)) continue;

                var fireState = curr.Clone();
                if (!rm.IsRepeating) fireState.ActiveReminders.Remove(rm);
                else fireState.FiredRepeatingTicks.Add(tickTag);
                EnsureActorInstance(fireState, rActor, rm.Key);
                var rb = fireState.Clone();
                var emptyPayload = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (afterTick, desc) in ExecuteActorStatements(
                    fireState, rb, rActor, rm.Key, rHandler.ParamName, emptyPayload,
                    rHandler.Body, 0, new Dictionary<string, object?>(StringComparer.Ordinal),
                    spec, verify, decisions, judges, enums,
                    allowReentrantYield: (rActor.IsReentrant || rHandler.IsReentrant) && curr.SuspendedTurns.Count < 2,
                    msgType: rHandler.MsgType,
                    sender: OrgStepKernel.ReminderSender))
                {
                    if (afterTick.Mailbox.Count <= maxMailbox)
                        successors.Add((afterTick, new VerificationStep($"{rm.ActorName}[{rm.Key}]", $"on reminder {rm.Name}{desc}", afterTick.Summarize())));
                }
            }

            // 4d. Resume Suspended Reentrant Turns (interleaving continuation after external call/judge/extern!)
            for (int si = 0; si < curr.SuspendedTurns.Count; si++)
            {
                var susp = curr.SuspendedTurns[si];
                if (!actors.TryGetValue(susp.ActorName, out var sActor)) continue;

                var outcomes = new List<(object? Val, string Tag)>();
                if (susp.PendingKind == "call")
                {
                    var keyName = susp.PendingOpName ?? susp.PendingTargetName;
                    var vals = verify.Bounds.TryGetValue(keyName, out var tv) ? tv : ["OK"];
                    foreach (var v in vals) outcomes.Add((v, $"[resume {keyName}=>{v}]"));
                }
                else if (susp.PendingKind == "extern")
                {
                    var vals = verify.Bounds.TryGetValue(susp.PendingTargetName, out var ev) ? ev : [0];
                    foreach (var v in vals) outcomes.Add((v, $"[resume extern {susp.PendingTargetName}=>{v}]"));
                }
                else if (susp.PendingKind == "judge" && judges.TryGetValue(susp.PendingTargetName, out var sJudge))
                {
                    foreach (var jCell in EnumerateJudgeEquivalenceCells(sJudge, spec.Decisions))
                        outcomes.Add((jCell, $"[resume judge:{FormatPayload(jCell)}]"));
                }
                else
                {
                    outcomes.Add((null, $"[resume {susp.PendingTargetName}]"));
                }

                foreach (var (val, tag) in outcomes)
                {
                    var resumed = curr.Clone();
                    resumed.SuspendedTurns.RemoveAt(si);
                    EnsureActorInstance(resumed, sActor, susp.Key);
                    var rb = resumed.Clone();
                    var nextLocals = new Dictionary<string, object?>(susp.Locals, StringComparer.Ordinal);
                    if (susp.PendingVarName is not null) nextLocals[susp.PendingVarName] = val;

                    foreach (var (afterResume, desc) in ExecuteActorStatements(
                        resumed, rb, sActor, susp.Key, susp.ParamName, susp.Payload,
                        susp.RemainingStmts, susp.ResumeIdx, nextLocals,
                        spec, verify, decisions, judges, enums,
                        allowReentrantYield: false,
                        msgType: susp.MsgType,
                        sender: susp.Sender))
                    {
                        if (afterResume.Mailbox.Count <= maxMailbox)
                            successors.Add((afterResume, new VerificationStep(
                                $"{susp.ActorName}[{susp.Key}]",
                                $"resume reentrant {susp.MsgType} {tag}{desc}",
                                afterResume.Summarize())));
                    }
                }
            }

            // 5. If quiescent (no pending messages, approvals, durable reminders, or suspended reentrant turns), check Liveness (`temporal`)!
            var unfiredReminders = curr.ActiveReminders.Any(r => !r.IsRepeating || !curr.FiredRepeatingTicks.Contains($"rm:{r.ActorName}:{r.Key}:{r.Name}"));
            if (curr.FiredWorldInputs.Count > 0 && curr.Mailbox.Count == 0 && curr.Approvals.Count == 0 && !unfiredReminders && curr.SuspendedTurns.Count == 0)
            {
                var violatedTemp = CheckAssertions(curr, verify.Temporals);
                if (violatedTemp is not null)
                {
                    sw.Stop();
                    return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                        violatedTemp, "TemporalLiveness", trace);
                }
            }

            foreach (var (ns, step) in successors)
            {
                transitions++;
                var fp = ns.Fingerprint();
                if (!reverseAdj.TryGetValue(fp, out var preds))
                {
                    preds = [];
                    reverseAdj[fp] = preds;
                }
                preds.Add(currFp);
                if (visited.Add(fp))
                {
                    var nextTrace = new List<VerificationStep>(trace) { step };
                    stateByFp[fp] = (ns, nextTrace);
                    queue.Enqueue((ns, nextTrace));
                }
            }
        }

        // Fail closed if state-space budget was exhausted before queue drained!
        if (queue.Count > 0)
        {
            sw.Stop();
            return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                $"StateLimitExceeded (maxStates={maxStates}, remaining={queue.Count})", "StateLimitExceeded", null);
        }

        // Exact temporal liveness reachability check: catches livelocks & non-quiescent cycles too!
        if (verify.Temporals.Count > 0)
        {
            foreach (var temp in verify.Temporals)
            {
                var canReachGood = new HashSet<string>(StringComparer.Ordinal);
                var revQ = new Queue<string>();
                foreach (var (fp, entry) in stateByFp)
                {
                    if (CheckAssertions(entry.State, [temp]) is null)
                    {
                        canReachGood.Add(fp);
                        revQ.Enqueue(fp);
                    }
                }
                while (revQ.Count > 0)
                {
                    var goodFp = revQ.Dequeue();
                    if (!reverseAdj.TryGetValue(goodFp, out var preds)) continue;
                    foreach (var p in preds)
                    {
                        if (canReachGood.Add(p))
                            revQ.Enqueue(p);
                    }
                }
                foreach (var (fp, entry) in stateByFp)
                {
                    if (entry.State.FiredWorldInputs.Count > 0 && !canReachGood.Contains(fp))
                    {
                        sw.Stop();
                        return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                            temp.Name, "TemporalLiveness", entry.Trace);
                    }
                }
            }
        }

        sw.Stop();
        return new VerificationReport(verify.Name, true, visited.Count, transitions, sw.ElapsedMilliseconds, null, null, null);
    }

    private static IEnumerable<(WorldState State, string Note)> ExecuteActorStatements(
        WorldState state,
        WorldState rollbackState,
        ActorDecl actor,
        string key,
        string msgParamName,
        Dictionary<string, object?> msgPayload,
        IReadOnlyList<ActorStmt> stmts,
        int idx,
        Dictionary<string, object?> locals,
        OrgSpec spec,
        VerifyDecl verify,
        Dictionary<string, DecisionDecl> decisions,
        Dictionary<string, JudgeDecl> judges,
        Dictionary<string, IReadOnlyList<string>> enums,
        bool allowReentrantYield = false,
        string msgType = "",
        string sender = "")
    {
        if (idx >= stmts.Count)
        {
            yield return (state, "");
            yield break;
        }

        var actorFields = state.ActorStates[actor.Name][key];
        var evalEnv = BuildEvalEnv(actorFields, msgParamName, msgPayload, locals, key, actor.KeyBy?.Name);
        var stmt = stmts[idx];

        switch (stmt)
        {
            case RequireStmt req:
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(req.Condition, evalEnv)))
                {
                    // Transactional rollback: discard any draft mutations made before failed `require`!
                    yield return (rollbackState.Clone(), " [guard-blocked]");
                    yield break;
                }
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case StashUntilStmt su:
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(su.Condition, evalEnv)))
                {
                    // Transactional rollback + re-enqueue original envelope at back of mailbox
                    var reQueued = rollbackState.Clone();
                    reQueued.Mailbox.Add(new MsgEnvelope("*", actor.Name, actor.Handlers.First(h => h.ParamName == msgParamName).MsgType, new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal)));
                    yield return (reQueued, " [stashed]");
                    yield break;
                }
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case AssignStmt assign:
                var val = ExprEvaluator.Evaluate(assign.Value, evalEnv);
                if (actorFields.ContainsKey(assign.TargetField))
                {
                    if (assign.SetAdd && actorFields[assign.TargetField] is HashSet<string> hs && val is not null)
                        hs.Add(val.ToString()!);
                    else
                        actorFields[assign.TargetField] = val is HashSet<string> s ? new HashSet<string>(s, StringComparer.Ordinal) : val;
                }
                else
                {
                    locals[assign.TargetField] = val;
                }
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case LetJudgeStmt lj:
                if (allowReentrantYield)
                {
                    var suspended = state.Clone();
                    suspended.SuspendedTurns.Add(new SuspendedReentrantTurn(
                        actor.Name, key, msgType, sender, msgParamName,
                        new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal),
                        stmts, idx + 1, new Dictionary<string, object?>(locals, StringComparer.Ordinal),
                        "judge", lj.VarName, lj.JudgeName, null));
                    yield return (suspended, $" [reentrant-yield judge:{lj.JudgeName}]");
                }
                // Threshold-Interval Partitioning: branch across finite symbolic equivalence classes of the Neural Judge!
                var jdecl = judges[lj.JudgeName];
                foreach (var jOut in EnumerateJudgeEquivalenceCells(jdecl, spec.Decisions))
                {
                    var branchState = state.Clone();
                    var branchLocals = new Dictionary<string, object?>(locals, StringComparer.Ordinal) { [lj.VarName] = jOut };
                    foreach (var (resState, note) in ExecuteActorStatements(branchState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, branchLocals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                        yield return (resState, $" [judge:{FormatPayload(jOut)}]{note}");
                }
                break;

            case LetDecideStmt ld:
                var dec = decisions[ld.DecisionName];
                var dEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < dec.Params.Count && i < ld.Args.Count; i++)
                    dEnv[dec.Params[i].Name] = ExprEvaluator.Evaluate(ld.Args[i], evalEnv);
                locals[ld.VarName] = ExprEvaluator.EvaluateDecision(dec, dEnv, allDecisions: decisions);
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case LetExternStmt le:
                if (allowReentrantYield)
                {
                    var suspended = state.Clone();
                    suspended.SuspendedTurns.Add(new SuspendedReentrantTurn(
                        actor.Name, key, msgType, sender, msgParamName,
                        new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal),
                        stmts, idx + 1, new Dictionary<string, object?>(locals, StringComparer.Ordinal),
                        "extern", le.VarName, le.ExternName, null));
                    yield return (suspended, $" [reentrant-yield extern:{le.ExternName}]");
                }
                var extDecl = spec.ExternFunctions.First(f => f.Name == le.ExternName);
                var extVals = verify.Bounds.TryGetValue(le.ExternName, out var extBound)
                    ? extBound
                    : (extDecl.ReturnType == "Bool" ? [false, true] : (IReadOnlyList<object>)["extern_ok"]);
                foreach (var candidateVal in extVals)
                {
                    if (extDecl.Ensures is not null)
                    {
                        var checkEnv = new Dictionary<string, object?>(StringComparer.Ordinal) { ["result"] = candidateVal };
                        for (int i = 0; i < extDecl.Params.Count && i < le.Args.Count; i++)
                            checkEnv[extDecl.Params[i].Name] = ExprEvaluator.Evaluate(le.Args[i], evalEnv);
                        if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(extDecl.Ensures, checkEnv)))
                            continue;
                    }
                    var branchState = state.Clone();
                    var branchLocals = new Dictionary<string, object?>(locals, StringComparer.Ordinal) { [le.VarName] = candidateVal };
                    foreach (var (resState, note) in ExecuteActorStatements(branchState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, branchLocals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                        yield return (resState, $" [extern:{le.ExternName}=>{candidateVal}]{note}");
                }
                break;

            case LetCallStmt lc:
                var toolDecl = spec.Tools.FirstOrDefault(t => t.Name == lc.ToolName);
                var toolCost = toolDecl?.CostUsd ?? 0.0;
                if (allowReentrantYield && toolDecl?.Effect != EffectKind.ExternalIrreversible)
                {
                    var suspended = state.Clone();
                    suspended.CorrelationCostUsd = Math.Round(suspended.CorrelationCostUsd + toolCost, 6);
                    suspended.SuspendedTurns.Add(new SuspendedReentrantTurn(
                        actor.Name, key, msgType, sender, msgParamName,
                        new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal),
                        stmts, idx + 1, new Dictionary<string, object?>(locals, StringComparer.Ordinal),
                        "call", lc.VarName, lc.ToolName, lc.OpName));
                    yield return (suspended, $" [reentrant-yield call:{lc.ToolName}.{lc.OpName}]");
                }
                if (lc.VarName is null)
                {
                    var callState = state.Clone();
                    callState.CorrelationCostUsd = Math.Round(callState.CorrelationCostUsd + toolCost, 6);
                    foreach (var r in ExecuteActorStatements(callState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                        yield return r;
                }
                else
                {
                    // Nondeterministically explore tool return outcomes (e.g., CI Passed vs Failed)
                    var outcomes = verify.Bounds.TryGetValue(lc.OpName, out var b)
                        ? b
                        : (IReadOnlyList<object>)["Passed", "Failed"];
                    foreach (var outcome in outcomes)
                    {
                        var branchState = state.Clone();
                        branchState.CorrelationCostUsd = Math.Round(branchState.CorrelationCostUsd + toolCost, 6);
                        var branchLocals = new Dictionary<string, object?>(locals, StringComparer.Ordinal) { [lc.VarName] = outcome };
                        foreach (var (resState, note) in ExecuteActorStatements(branchState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, branchLocals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                            yield return (resState, $" [{lc.OpName}=>{outcome}]{note}");
                    }
                }
                break;

            case AppendMemoryStmt:
            case CurateMemoryStmt:
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case ScheduleTimerStmt st:
                state.ActiveTimers.RemoveWhere(t => t.ActorName == actor.Name && t.Key == key && t.Name == st.TimerName);
                state.FiredRepeatingTicks.Remove($"tm:{actor.Name}:{key}:{st.TimerName}");
                state.ActiveTimers.Add(new ScheduledTick(actor.Name, key, st.TimerName, st.EveryDuration is not null));
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case CancelTimerStmt ctStmt:
                state.ActiveTimers.RemoveWhere(t => t.ActorName == actor.Name && t.Key == key && t.Name == ctStmt.TimerName);
                state.FiredRepeatingTicks.Remove($"tm:{actor.Name}:{key}:{ctStmt.TimerName}");
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case ScheduleReminderStmt sr:
                state.ActiveReminders.RemoveWhere(r0 => r0.ActorName == actor.Name && r0.Key == key && r0.Name == sr.ReminderName);
                state.FiredRepeatingTicks.Remove($"rm:{actor.Name}:{key}:{sr.ReminderName}");
                state.ActiveReminders.Add(new ScheduledTick(actor.Name, key, sr.ReminderName, sr.EveryDuration is not null));
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case CancelReminderStmt crStmt:
                state.ActiveReminders.RemoveWhere(r0 => r0.ActorName == actor.Name && r0.Key == key && r0.Name == crStmt.ReminderName);
                state.FiredRepeatingTicks.Remove($"rm:{actor.Name}:{key}:{crStmt.ReminderName}");
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case EmitStmt em:
                var mdecl = spec.Messages.First(m => m.Name == em.MsgType);
                var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < mdecl.Fields.Count && i < em.Args.Count; i++)
                    payload[mdecl.Fields[i].Name] = ExprEvaluator.Evaluate(em.Args[i], evalEnv);
                foreach (var tgt in em.Targets)
                {
                    if (tgt != "External")
                        state.Mailbox.Add(new MsgEnvelope(actor.Name, tgt, em.MsgType, new Dictionary<string, object?>(payload, StringComparer.Ordinal)));
                }
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case RequestApprovalStmt ra:
                var rolesVal = ExprEvaluator.Evaluate(ra.RolesExpr, evalEnv);
                var hashVal = ExprEvaluator.Evaluate(ra.PayloadHashExpr, evalEnv)?.ToString() ?? "";
                var roleSet = rolesVal is IEnumerable<string> rs ? rs.ToList() : rolesVal is not null ? [rolesVal.ToString()!] : [];
                foreach (var rname in roleSet)
                {
                    var pa = new PendingApproval(actor.Name, key, rname, hashVal);
                    if (!state.Approvals.Contains(pa)) state.Approvals.Add(pa);
                }
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case EscalateStmt esc:
                state.EscalatedKeys.Add($"{esc.RoleName}:{key}");
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case IfStmt ifs:
                var branch = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(ifs.Condition, evalEnv)) ? ifs.ThenBranch : ifs.ElseBranch;
                var combined = new List<ActorStmt>(branch);
                combined.AddRange(stmts.Skip(idx + 1));
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, combined, 0, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;
        }
    }

    private static List<object?> PartitionProbabilityThresholds(string questionName, IReadOnlyList<DecisionDecl> decisions)
    {
        var cuts = new SortedSet<double> { 0.0, 1.0 };
        void Scan(Expr e)
        {
            switch (e)
            {
                case BinaryExpr b:
                    if (MentionsMember(b.Left, questionName) || MentionsMember(b.Right, questionName))
                    {
                        AddThreshold(b.Left);
                        AddThreshold(b.Right);
                    }
                    Scan(b.Left);
                    Scan(b.Right);
                    break;
                case UnaryExpr u: Scan(u.Operand); break;
                case CallExpr c: foreach (var a in c.Args) Scan(a); break;
            }
        }
        void AddThreshold(Expr e)
        {
            if (e is LiteralExpr { Value: double d } && d is >= 0.0 and <= 1.0) cuts.Add(d);
            else if (e is TunableExpr t) { cuts.Add(Math.Clamp(t.MinVal, 0, 1)); cuts.Add(Math.Clamp(t.DefaultVal, 0, 1)); cuts.Add(Math.Clamp(t.MaxVal, 0, 1)); }
        }
        static bool MentionsMember(Expr e, string name) => e switch
        {
            MemberExpr m => m.Member == name || MentionsMember(m.Target, name),
            _ => false
        };
        foreach (var dec in decisions)
            foreach (var r in dec.Rows)
                Scan(r.Condition);

        var sorted = cuts.ToList();
        var samples = new List<object?>();
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            var mid = Math.Round((sorted[i] + sorted[i + 1]) / 2.0, 4);
            if (mid > sorted[i] && mid < sorted[i + 1]) samples.Add(mid);
        }
        return samples.Count >= 2 ? samples : [0.05, 0.50, 0.95];
    }

    private static List<Dictionary<string, object?>> EnumerateJudgeEquivalenceCells(JudgeDecl judge, IReadOnlyList<DecisionDecl> decisions)
    {
        // Collect static + tunable thresholds per question name -> partitions [0, 1] across ALL actual predicate bands!
        var dims = new List<(string Name, List<object?> Values)>();
        foreach (var q in judge.Questions)
        {
            switch (q)
            {
                case NoulQuestion nq:
                    dims.Add((nq.Name, PartitionProbabilityThresholds(nq.Name, decisions)));
                    break;
                case ChoiceQuestion cq:
                    var choiceCells = new List<object?>();
                    foreach (var opt in cq.Options.Keys)
                    {
                        choiceCells.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = opt, ["confidence"] = 0.90 });
                    }
                    // Include 1 low-confidence cell to verify abstention handling!
                    choiceCells.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = cq.Options.Keys.First(), ["confidence"] = 0.30 });
                    dims.Add((cq.Name, choiceCells));
                    break;
                case ScoreQuestion sq:
                    dims.Add((sq.Name, [0.0, (double)(sq.Levels.Count - 1)]));
                    break;
            }
        }

        var cells = new List<Dictionary<string, object?>> { new(StringComparer.Ordinal) { ["status"] = "Ok" } };
        foreach (var (name, vals) in dims)
        {
            var next = new List<Dictionary<string, object?>>();
            foreach (var c in cells)
            {
                foreach (var v in vals)
                {
                    var copy = new Dictionary<string, object?>(c, StringComparer.Ordinal) { [name] = v };
                    next.Add(copy);
                }
            }
            cells = next;
        }
        return cells;
    }

    private static string? CheckAssertions(WorldState state, IReadOnlyList<NamedAssertion> assertions)
    {
        foreach (var a in assertions)
        {
            if (a.TargetCollection == "__global__")
            {
                var gEnv = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["correlation_cost"] = state.CorrelationCostUsd,
                    ["correlation_tokens"] = state.CorrelationTokens,
                    ["agent_steps"] = state.AgentStepCount
                };
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(a.Predicate, gEnv)))
                    return a.Name;
                continue;
            }
            if (!state.ActorStates.TryGetValue(a.TargetCollection, out var instances)) continue;
            foreach (var (key, fields) in instances)
            {
                var instanceView = new Dictionary<string, object?>(fields, StringComparer.Ordinal)
                {
                    ["escalated"] = state.EscalatedKeys.Any(e => e.EndsWith($":{key}", StringComparison.Ordinal))
                };
                var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [a.QuantifierVar] = instanceView };
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(a.Predicate, env)))
                    return a.Name;
            }
        }
        return null;
    }

    private static WorldState BuildInitialState(OrgSpec spec, VerifyDecl verify)
    {
        var ws = new WorldState();
        foreach (var actor in spec.Actors)
        {
            ws.ActorStates[actor.Name] = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            if (actor.KeyBy is null)
                EnsureActorInstance(ws, actor, "singleton");
        }
        return ws;
    }

    private static void EnsureActorInstance(WorldState ws, ActorDecl actor, string key)
    {
        if (!ws.ActorStates.TryGetValue(actor.Name, out var byKey))
        {
            byKey = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            ws.ActorStates[actor.Name] = byKey;
        }
        if (!byKey.ContainsKey(key))
        {
            var emptyEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var sf in actor.StateFields)
                fields[sf.Name] = ExprEvaluator.Evaluate(sf.DefaultValue, emptyEnv);
            byKey[key] = fields;
        }
    }

    private static string ResolveActorKey(ActorDecl actor, Dictionary<string, object?> payload)
    {
        if (actor.KeyBy is null) return "singleton";
        if (payload.TryGetValue(actor.KeyBy.Name, out var kv) && kv is not null) return kv.ToString()!;
        return payload.Values.FirstOrDefault()?.ToString() ?? "default";
    }

    private static Dictionary<string, object?> BuildEvalEnv(
        Dictionary<string, object?> actorFields,
        string msgParamName,
        Dictionary<string, object?> msgPayload,
        Dictionary<string, object?> locals,
        string key,
        string? keyFieldName)
    {
        var env = new Dictionary<string, object?>(actorFields, StringComparer.Ordinal)
        {
            [msgParamName] = msgPayload
        };
        if (keyFieldName is not null) env[keyFieldName] = key;
        foreach (var (lk, lv) in locals) env[lk] = lv;
        return env;
    }

    private static List<Dictionary<string, object?>> EnumerateMessagePayloads(
        MsgDecl msg,
        VerifyDecl verify,
        Dictionary<string, IReadOnlyList<string>> enums,
        Dictionary<string, object?>? pinKeyFrom = null)
    {
        var list = new List<Dictionary<string, object?>> { new(StringComparer.Ordinal) };
        foreach (var f in msg.Fields)
        {
            IReadOnlyList<object> domain;
            if (pinKeyFrom is not null && f.TypeName == "Id" && pinKeyFrom.TryGetValue(f.Name, out var pinned) && pinned is not null)
                domain = [pinned];
            else if (verify.Bounds.TryGetValue(f.Name, out var byField))
                domain = byField;
            else if (verify.Bounds.TryGetValue(f.TypeName, out var byType))
                domain = byType;
            else if (f.TypeName == "Bool")
                domain = [false, true];
            else if (enums.TryGetValue(f.TypeName, out var evals))
                domain = evals.Cast<object>().ToList();
            else
                domain = [$"{f.Name}_val"];

            var next = new List<Dictionary<string, object?>>();
            foreach (var partial in list)
            {
                foreach (var v in domain)
                {
                    var copy = new Dictionary<string, object?>(partial, StringComparer.Ordinal) { [f.Name] = v };
                    next.Add(copy);
                }
            }
            list = next;
        }
        return list;
    }

    private static string FormatPayload(Dictionary<string, object?> p) =>
        string.Join(", ", p.Select(kv => kv.Value is IReadOnlyDictionary<string, object?> sub
            ? $"{kv.Key}={sub.GetValueOrDefault("value")}(c={sub.GetValueOrDefault("confidence")})"
            : $"{kv.Key}={kv.Value}"));
}
