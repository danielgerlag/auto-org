using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed partial record VerificationStep(string Principal, string Action, string StateSummary);

public sealed record VerificationReport(
    string VerifyName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty,
    string? FailureKind, // "SafetyInvariant" | "TemporalLiveness" | "StateLimitExceeded" | "MailboxLimitExceeded"
    IReadOnlyList<VerificationStep>? CounterexampleTrace,
    double MaxObservedCostUsd = 0.0,
    int MaxObservedTokens = 0,
    int MaxObservedAgentSteps = 0);

public static partial class OrgModelChecker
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
        string? PendingOpName,
        Dictionary<string, object?> PreYieldFieldWrites,
        IReadOnlyList<object?> PendingExternArgs);

    private sealed partial class WorldState
    {
        // ActorName -> Key -> Field -> Value
        public Dictionary<string, Dictionary<string, Dictionary<string, object?>>> ActorStates { get; init; } = new(StringComparer.Ordinal);
        public List<MsgEnvelope> Mailbox { get; init; } = [];
        public List<PendingApproval> Approvals { get; init; } = [];
        public HashSet<ScheduledTick> ActiveTimers { get; init; } = [];
        public HashSet<ScheduledTick> ActiveReminders { get; init; } = [];
        public Dictionary<string, int> RepeatingTickCounts { get; init; } = new(StringComparer.Ordinal);
        public List<SuspendedReentrantTurn> SuspendedTurns { get; init; } = [];
        public HashSet<string> FiredWorldInputs { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> EscalatedKeys { get; init; } = new(StringComparer.Ordinal);
        public int AgentStepCount { get; set; }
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
                RepeatingTickCounts = new Dictionary<string, int>(RepeatingTickCounts, StringComparer.Ordinal),
                SuspendedTurns = new List<SuspendedReentrantTurn>(SuspendedTurns),
                FiredWorldInputs = new HashSet<string>(FiredWorldInputs, StringComparer.Ordinal),
                EscalatedKeys = new HashSet<string>(EscalatedKeys, StringComparer.Ordinal),
                AgentStepCount = AgentStepCount,
                CorrelationCostUsd = CorrelationCostUsd,
                CorrelationTokens = CorrelationTokens,
                GuardLog = GuardLog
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
                        sb.Append(fn).Append('=').Append(FormatValue(ActorStates[an][k][fn])).Append(';');
                    }
                }
                sb.Append('}');
            }
            sb.Append("|M:");
            foreach (var m in Mailbox)
            {
                sb.Append(m.Sender).Append("->").Append(m.Target).Append(':').Append(m.MsgType).Append('(');
                foreach (var kv in m.Payload.OrderBy(x => x.Key, StringComparer.Ordinal))
                    sb.Append(kv.Key).Append('=').Append(FormatValue(kv.Value)).Append(',');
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
            if (RepeatingTickCounts.Count > 0)
                sb.Append("|FT:").Append(string.Join(",", RepeatingTickCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")));
            if (SuspendedTurns.Count > 0)
            {
                sb.Append("|ST:");
                foreach (var s in SuspendedTurns)
                {
                    sb.Append($"{s.ActorName}:{s.Key}:{s.MsgType}@{s.ResumeIdx}(");
                    foreach (var kv in s.Payload.OrderBy(x => x.Key, StringComparer.Ordinal))
                        sb.Append(kv.Key).Append('=').Append(FormatValue(kv.Value)).Append(',');
                    sb.Append('|');
                    foreach (var kv in s.Locals.OrderBy(x => x.Key, StringComparer.Ordinal))
                        sb.Append(kv.Key).Append('=').Append(FormatValue(kv.Value)).Append(',');
                    sb.Append('|');
                    foreach (var kv in s.PreYieldFieldWrites.OrderBy(x => x.Key, StringComparer.Ordinal))
                        sb.Append(kv.Key).Append('=').Append(FormatValue(kv.Value)).Append(',');
                    if (s.PendingExternArgs.Count > 0)
                        sb.Append('|').Append(string.Join(",", s.PendingExternArgs.Select(FormatValue)));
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

        /// <summary>Canonical, order-independent, culture-invariant rendering of a state value for fingerprints.</summary>
        private static string FormatValue(object? v) => v switch
        {
            null => "null",
            string str => QuoteString(str),
            IEnumerable<string> set => "[" + string.Join(",", set.OrderBy(x => x, StringComparer.Ordinal).Select(QuoteString)) + "]",
            IReadOnlyDictionary<string, object?> dict => "{" + string.Join(",", dict.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={FormatValue(kv.Value)}")) + "}",
            IDictionary<string, object?> dict => "{" + string.Join(",", dict.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={FormatValue(kv.Value)}")) + "}",
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable fmt => fmt.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            System.Collections.IEnumerable seq => "<" + string.Join(",", seq.Cast<object?>().Select(FormatValue)) + ">",
            _ => v.ToString() ?? "null"
        };

        private static string QuoteString(string s) => System.Text.Json.JsonSerializer.Serialize(s);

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
        int maxRepeatTicks = verify.Bounds.TryGetValue("MaxRepeatTicks", out var mrt) ? Convert.ToInt32(mrt[0]) : 2;

        var initial = BuildInitialState(spec, verify, msgs);
        var initFp = initial.Fingerprint();
        var visited = new HashSet<string>(StringComparer.Ordinal) { initFp };
        var stateByFp = new Dictionary<string, (WorldState State, List<VerificationStep> Trace)>(StringComparer.Ordinal)
        {
            [initFp] = (initial, [])
        };
        var forwardAdj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var queue = new Queue<(WorldState State, List<VerificationStep> Trace)>();
        queue.Enqueue((initial, []));

        int transitions = 0;
        double maxObservedCost = 0.0;
        int maxObservedTokens = 0;
        int maxObservedAgentSteps = 0;

        while (queue.Count > 0 && visited.Count < maxStates)
        {
            var (curr, trace) = queue.Dequeue();
            var currFp = curr.Fingerprint();
            if (curr.CorrelationCostUsd > maxObservedCost) maxObservedCost = curr.CorrelationCostUsd;
            if (curr.CorrelationTokens > maxObservedTokens) maxObservedTokens = curr.CorrelationTokens;
            if (curr.AgentStepCount > maxObservedAgentSteps) maxObservedAgentSteps = curr.AgentStepCount;

            // 1. Check all safety invariants (`always`) on current state
            var violatedInv = CheckAssertions(curr, verify.Invariants);
            if (violatedInv is not null)
            {
                sw.Stop();
                return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                    violatedInv, "SafetyInvariant", trace, maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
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
                        if (afterActor.Mailbox.Count > maxMailbox)
                        {
                            sw.Stop();
                            return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                                $"MailboxLimitExceeded (maxMailboxes={maxMailbox}, produced={afterActor.Mailbox.Count})",
                                "MailboxLimitExceeded", trace, maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                        }
                        successors.Add((afterActor, new VerificationStep(
                            $"{actor.Name}[{instanceKey}]",
                            $"on {env.MsgType} from {env.Sender}{desc}",
                            afterActor.Summarize())));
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
                                var ns = baseNext.Clone();
                                ns.AgentStepCount = curr.AgentStepCount + 1;
                                ns.CorrelationCostUsd = nextCost;
                                ns.CorrelationTokens = nextTokens;
                                if (tgt != "External")
                                    ns.Mailbox.Add(new(agent.Name, tgt, route.MsgType, outPayload));
                                if (ns.Mailbox.Count > maxMailbox)
                                {
                                    sw.Stop();
                                    return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                                        $"MailboxLimitExceeded (maxMailboxes={maxMailbox}, produced={ns.Mailbox.Count})",
                                        "MailboxLimitExceeded", trace, maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                                }
                                successors.Add((ns, new VerificationStep(
                                    $"Agent:{agent.Name}",
                                    $"nondet emit {route.MsgType}({FormatPayload(outPayload)}) -> {tgt}",
                                    ns.Summarize())));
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
                        BuildApprovalPayload(pending, msgs)));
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

                // Choice A: Timer fires (up to maxRepeatTicks for repeating timers)
                var tickTag = $"tm:{tm.ActorName}:{tm.Key}:{tm.Name}";
                int firedCount = curr.RepeatingTickCounts.GetValueOrDefault(tickTag);
                if (tHandler is not null && (!tm.IsRepeating || firedCount < maxRepeatTicks))
                {
                    var fireState = curr.Clone();
                    if (!tm.IsRepeating) fireState.ActiveTimers.Remove(tm);
                    else fireState.RepeatingTickCounts[tickTag] = firedCount + 1;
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
                        if (afterTick.Mailbox.Count > maxMailbox)
                        {
                            sw.Stop();
                            return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                                $"MailboxLimitExceeded (maxMailboxes={maxMailbox}, produced={afterTick.Mailbox.Count})",
                                "MailboxLimitExceeded", trace, maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                        }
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
                int firedCount = curr.RepeatingTickCounts.GetValueOrDefault(tickTag);
                if (rm.IsRepeating && firedCount >= maxRepeatTicks) continue;

                var fireState = curr.Clone();
                if (!rm.IsRepeating) fireState.ActiveReminders.Remove(rm);
                else fireState.RepeatingTickCounts[tickTag] = firedCount + 1;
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
                    if (afterTick.Mailbox.Count > maxMailbox)
                    {
                        sw.Stop();
                        return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                            $"MailboxLimitExceeded (maxMailboxes={maxMailbox}, produced={afterTick.Mailbox.Count})",
                            "MailboxLimitExceeded", trace, maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                    }
                    successors.Add((afterTick, new VerificationStep($"{rm.ActorName}[{rm.Key}]", $"on reminder {rm.Name}{desc}", afterTick.Summarize())));
                }
            }

            // 4d. Resume Suspended Reentrant Turns (rebase pre-yield writes onto fresh committed state!)
            for (int si = 0; si < curr.SuspendedTurns.Count; si++)
            {
                var susp = curr.SuspendedTurns[si];
                if (!actors.TryGetValue(susp.ActorName, out var sActor)) continue;

                var outcomes = new List<(object? Val, string Tag)>();
                if (susp.PendingKind == "call")
                {
                    var keyName = susp.PendingOpName ?? susp.PendingTargetName;
                    var vals = verify.Bounds.TryGetValue(keyName, out var tv) ? tv : ["Passed", "Failed"];
                    foreach (var v in vals) outcomes.Add((v, $"[resume {keyName}=>{v}]"));
                }
                else if (susp.PendingKind == "extern")
                {
                    var extDecl = spec.ExternFunctions.FirstOrDefault(f => f.Name == susp.PendingTargetName);
                    var vals = verify.Bounds.TryGetValue(susp.PendingTargetName, out var ev)
                        ? ev
                        : (extDecl?.ReturnType == "Bool" ? [false, true] : (IReadOnlyList<object>)["extern_ok"]);
                    foreach (var v in vals)
                    {
                        if (extDecl?.Ensures is not null)
                        {
                            var checkEnv = new Dictionary<string, object?>(StringComparer.Ordinal) { ["result"] = v };
                            for (int pi = 0; pi < extDecl.Params.Count && pi < susp.PendingExternArgs.Count; pi++)
                                checkEnv[extDecl.Params[pi].Name] = susp.PendingExternArgs[pi];
                            if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(extDecl.Ensures, checkEnv)))
                                continue;
                        }
                        outcomes.Add((v, $"[resume extern {susp.PendingTargetName}=>{v}]"));
                    }
                }
                else if (susp.PendingKind == "judge" && judges.TryGetValue(susp.PendingTargetName, out var sJudge))
                {
                    foreach (var jCell in EnumerateJudgeEquivalenceCells(sJudge, spec))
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
                    // Rollback target on post-yield `require` failure is the fresh committed state (preserves other turns!)
                    var rb = resumed.Clone();
                    // Reapply pre-yield field writes from this turn on top of fresh committed state
                    var freshFields = resumed.ActorStates[susp.ActorName][susp.Key];
                    foreach (var (wf, wv) in susp.PreYieldFieldWrites)
                        freshFields[wf] = wv is HashSet<string> hs ? new HashSet<string>(hs, StringComparer.Ordinal) : wv;
                    var nextLocals = new Dictionary<string, object?>(susp.Locals, StringComparer.Ordinal);
                    if (susp.PendingVarName is not null) nextLocals[susp.PendingVarName] = val;

                    foreach (var (afterResume, desc) in ExecuteActorStatements(
                        resumed, rb, sActor, susp.Key, susp.ParamName, susp.Payload,
                        susp.RemainingStmts, susp.ResumeIdx, nextLocals,
                        spec, verify, decisions, judges, enums,
                        allowReentrantYield: (sActor.IsReentrant || sActor.Handlers.Any(h => h.MsgType == susp.MsgType && h.IsReentrant)) && resumed.SuspendedTurns.Count < 2,
                        msgType: susp.MsgType,
                        sender: susp.Sender))
                    {
                        if (afterResume.Mailbox.Count > maxMailbox)
                        {
                            sw.Stop();
                            return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                                $"MailboxLimitExceeded (maxMailboxes={maxMailbox}, produced={afterResume.Mailbox.Count})",
                                "MailboxLimitExceeded", trace, maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                        }
                        successors.Add((afterResume, new VerificationStep(
                            $"{susp.ActorName}[{susp.Key}]",
                            $"resume reentrant {susp.MsgType} {tag}{desc}",
                            afterResume.Summarize())));
                    }
                }
            }

            if (!forwardAdj.TryGetValue(currFp, out var outs))
            {
                outs = [];
                forwardAdj[currFp] = outs;
            }

            foreach (var (ns, step) in successors)
            {
                transitions++;
                var fp = ns.Fingerprint();
                outs.Add(fp);
                if (visited.Add(fp))
                {
                    var nextTrace = new List<VerificationStep>(trace) { AttachTraceContext(step, curr, ns, spec, verify) };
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
                $"StateLimitExceeded (maxStates={maxStates}, remaining={queue.Count})", "StateLimitExceeded", null,
                maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
        }

        // Exact LTL `<>P` (AF P) temporal liveness check:
        // Violated iff there is a path from init staying entirely in `~P` that either
        // (a) reaches a terminal state (0 outgoing transitions), or (b) enters a nontrivial cycle (SCC) in `~P`!
        if (verify.Temporals.Count > 0)
        {
            foreach (var temp in verify.Temporals)
            {
                if (CheckAssertions(initial, [temp]) is null)
                    continue; // Holds at initial state -> `<>P` is satisfied on all paths!

                var badReachable = new HashSet<string>(StringComparer.Ordinal) { initFp };
                var badQ = new Queue<string>();
                badQ.Enqueue(initFp);
                while (badQ.Count > 0)
                {
                    var u = badQ.Dequeue();
                    if (!forwardAdj.TryGetValue(u, out var nbrs)) continue;
                    foreach (var v in nbrs)
                    {
                        if (badReachable.Contains(v)) continue;
                        if (CheckAssertions(stateByFp[v].State, [temp]) is null) continue; // Good state stops bad path
                        badReachable.Add(v);
                        badQ.Enqueue(v);
                    }
                }

                // Witness (a): Terminal (quiescent/deadlocked) ~P state
                foreach (var u in badReachable)
                {
                    if (!forwardAdj.TryGetValue(u, out var nbrs) || nbrs.Count == 0)
                    {
                        sw.Stop();
                        return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                            temp.Name, "TemporalLiveness", stateByFp[u].Trace,
                            maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                    }
                }

                // Witness (b): Nontrivial cycle (SCC with size > 1 or self-loop) entirely within `badReachable` (Tarjan)
                var cycleWitness = FindCycleWitnessInSubgraph(badReachable, forwardAdj);
                if (cycleWitness is not null)
                {
                    sw.Stop();
                    return new VerificationReport(verify.Name, false, visited.Count, transitions, sw.ElapsedMilliseconds,
                        temp.Name, "TemporalLiveness", stateByFp[cycleWitness].Trace,
                        maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
                }
            }
        }

        sw.Stop();
        return new VerificationReport(verify.Name, true, visited.Count, transitions, sw.ElapsedMilliseconds, null, null, null,
            maxObservedCost, maxObservedTokens, maxObservedAgentSteps);
    }

    private static string? FindCycleWitnessInSubgraph(HashSet<string> nodes, Dictionary<string, List<string>> forwardAdj)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowlink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        int nextIndex = 0;

        foreach (var start in nodes)
        {
            if (index.ContainsKey(start)) continue;
            // Iterative Tarjan SCC to avoid stack overflow on deep graphs
            var callStack = new Stack<(string Node, int EdgeIdx)>();
            index[start] = lowlink[start] = nextIndex++;
            stack.Push(start);
            onStack.Add(start);
            callStack.Push((start, 0));

            while (callStack.Count > 0)
            {
                var (u, ei) = callStack.Pop();
                var nbrs = forwardAdj.TryGetValue(u, out var list) ? list : [];
                if (ei < nbrs.Count)
                {
                    callStack.Push((u, ei + 1));
                    var v = nbrs[ei];
                    if (!nodes.Contains(v)) continue;
                    if (!index.ContainsKey(v))
                    {
                        index[v] = lowlink[v] = nextIndex++;
                        stack.Push(v);
                        onStack.Add(v);
                        callStack.Push((v, 0));
                    }
                    else if (onStack.Contains(v))
                    {
                        lowlink[u] = Math.Min(lowlink[u], index[v]);
                    }
                }
                else
                {
                    if (lowlink[u] == index[u])
                    {
                        var comp = new List<string>();
                        while (true)
                        {
                            var w = stack.Pop();
                            onStack.Remove(w);
                            comp.Add(w);
                            if (w == u) break;
                        }
                        if (comp.Count > 1) return comp[0];
                        if (nbrs.Contains(u)) return u; // Self-loop cycle
                    }
                    if (callStack.Count > 0)
                    {
                        var parent = callStack.Peek().Node;
                        lowlink[parent] = Math.Min(lowlink[parent], lowlink[u]);
                    }
                }
            }
        }
        return null;
    }

    private static Dictionary<string, object?> BuildApprovalPayload(PendingApproval pending, Dictionary<string, MsgDecl> msgs)
    {
        if (msgs.TryGetValue("ApprovalGranted", out var agDecl) && agDecl.Fields.Count > 0)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var f in agDecl.Fields)
            {
                if (f.TypeName == "Id") dict[f.Name] = pending.Key;
                else if (f.Name == "role") dict[f.Name] = pending.RoleName;
                else if (f.Name == "payload_hash" || f.TypeName == "Hash") dict[f.Name] = pending.BoundHash;
                else dict[f.Name] = "ok";
            }
            return dict;
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["task_id"] = pending.Key,
            ["role"] = pending.RoleName,
            ["payload_hash"] = pending.BoundHash
        };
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
            {
                bool reqOk = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(req.Condition, evalEnv));
                state.GuardLog = new GuardLogEntry(req, req.Condition, "require", reqOk, evalEnv, state.GuardLog);
                if (!reqOk)
                {
                    // Transactional rollback: discard any draft mutations made before failed `require`!
                    var blocked = rollbackState.Clone();
                    blocked.GuardLog = state.GuardLog;
                    yield return (blocked, " [guard-blocked]");
                    yield break;
                }
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;
            }

            case StashUntilStmt su:
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(su.Condition, evalEnv)))
                {
                    // Guard not yet satisfied: leave message stashed in mailbox (no state mutation, no self-loop spin)
                    yield break;
                }
                state.GuardLog = new GuardLogEntry(su, su.Condition, "stash_until", true, evalEnv, state.GuardLog);
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case AssignStmt assign:
                var val = ExprEvaluator.Evaluate(assign.Value, evalEnv);
                if (actorFields.ContainsKey(assign.TargetField))
                {
                    // Copy-on-write so values already captured (emitted payloads, locals) never observe the mutation.
                    if (assign.SetAdd && actorFields[assign.TargetField] is HashSet<string> hs && val is not null)
                        actorFields[assign.TargetField] = new HashSet<string>(hs, StringComparer.Ordinal) { val.ToString()! };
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
                    var suspended = rollbackState.Clone();
                    var preWrites = ComputePreYieldFieldWrites(rollbackState.ActorStates[actor.Name][key], actorFields);
                    suspended.SuspendedTurns.Add(new SuspendedReentrantTurn(
                        actor.Name, key, msgType, sender, msgParamName,
                        new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal),
                        stmts, idx + 1, new Dictionary<string, object?>(locals, StringComparer.Ordinal),
                        "judge", lj.VarName, lj.JudgeName, null, preWrites, []));
                    yield return (suspended, $" [reentrant-yield judge:{lj.JudgeName}]");
                }
                // Threshold-Interval Partitioning: branch across finite symbolic equivalence classes of the Neural Judge!
                var jdecl = judges[lj.JudgeName];
                foreach (var jOut in EnumerateJudgeEquivalenceCells(jdecl, spec))
                {
                    var branchState = state.Clone();
                    var branchLocals = new Dictionary<string, object?>(locals, StringComparer.Ordinal) { [lj.VarName] = jOut };
                    foreach (var (resState, note) in ExecuteActorStatements(branchState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, branchLocals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                        yield return (resState, $" [judge:{FormatPayload(jOut)}]{note}");
                }
                break;

            case LetDecideStmt ld:
            {
                var dec = decisions[ld.DecisionName];
                var dEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < dec.Params.Count && i < ld.Args.Count; i++)
                    dEnv[dec.Params[i].Name] = ExprEvaluator.Evaluate(ld.Args[i], evalEnv);
                var distinctOutputs = EvaluateDecisionAcrossTunableEnvelope(dec, dEnv, decisions);
                if (distinctOutputs.Count <= 1)
                {
                    locals[ld.VarName] = distinctOutputs.Count == 1 ? distinctOutputs[0] : null;
                    foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                        yield return r;
                }
                else
                {
                    foreach (var decVal in distinctOutputs)
                    {
                        var branchState = state.Clone();
                        var branchLocals = new Dictionary<string, object?>(locals, StringComparer.Ordinal) { [ld.VarName] = decVal };
                        foreach (var (resState, note) in ExecuteActorStatements(branchState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, branchLocals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                            yield return (resState, $" [decide:{ld.DecisionName}=>{decVal}]{note}");
                    }
                }
                break;
            }

            case LetExternStmt le:
            {
                var evaluatedArgs = le.Args.Select(a => ExprEvaluator.Evaluate(a, evalEnv)).ToList();
                if (allowReentrantYield)
                {
                    var suspended = rollbackState.Clone();
                    var preWrites = ComputePreYieldFieldWrites(rollbackState.ActorStates[actor.Name][key], actorFields);
                    suspended.SuspendedTurns.Add(new SuspendedReentrantTurn(
                        actor.Name, key, msgType, sender, msgParamName,
                        new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal),
                        stmts, idx + 1, new Dictionary<string, object?>(locals, StringComparer.Ordinal),
                        "extern", le.VarName, le.ExternName, null, preWrites, evaluatedArgs));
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
                        for (int i = 0; i < extDecl.Params.Count && i < evaluatedArgs.Count; i++)
                            checkEnv[extDecl.Params[i].Name] = evaluatedArgs[i];
                        if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(extDecl.Ensures, checkEnv)))
                            continue;
                    }
                    var branchState = state.Clone();
                    var branchLocals = new Dictionary<string, object?>(locals, StringComparer.Ordinal) { [le.VarName] = candidateVal };
                    foreach (var (resState, note) in ExecuteActorStatements(branchState, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, branchLocals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                        yield return (resState, $" [extern:{le.ExternName}=>{candidateVal}]{note}");
                }
                break;
            }

            case LetCallStmt lc:
                var toolDecl = spec.Tools.FirstOrDefault(t => t.Name == lc.ToolName);
                var toolCost = toolDecl?.CostUsd ?? 0.0;
                if (allowReentrantYield && toolDecl?.Effect != EffectKind.ExternalIrreversible)
                {
                    var suspended = rollbackState.Clone();
                    suspended.CorrelationCostUsd = Math.Round(state.CorrelationCostUsd + toolCost, 6);
                    var preWrites = ComputePreYieldFieldWrites(rollbackState.ActorStates[actor.Name][key], actorFields);
                    suspended.SuspendedTurns.Add(new SuspendedReentrantTurn(
                        actor.Name, key, msgType, sender, msgParamName,
                        new Dictionary<string, object?>(msgPayload, StringComparer.Ordinal),
                        stmts, idx + 1, new Dictionary<string, object?>(locals, StringComparer.Ordinal),
                        "call", lc.VarName, lc.ToolName, lc.OpName, preWrites, []));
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
                state.RepeatingTickCounts.Remove($"tm:{actor.Name}:{key}:{st.TimerName}");
                state.ActiveTimers.Add(new ScheduledTick(actor.Name, key, st.TimerName, st.EveryDuration is not null));
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case CancelTimerStmt ctStmt:
                state.ActiveTimers.RemoveWhere(t => t.ActorName == actor.Name && t.Key == key && t.Name == ctStmt.TimerName);
                state.RepeatingTickCounts.Remove($"tm:{actor.Name}:{key}:{ctStmt.TimerName}");
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case ScheduleReminderStmt sr:
                state.ActiveReminders.RemoveWhere(r0 => r0.ActorName == actor.Name && r0.Key == key && r0.Name == sr.ReminderName);
                state.RepeatingTickCounts.Remove($"rm:{actor.Name}:{key}:{sr.ReminderName}");
                state.ActiveReminders.Add(new ScheduledTick(actor.Name, key, sr.ReminderName, sr.EveryDuration is not null));
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case CancelReminderStmt crStmt:
                state.ActiveReminders.RemoveWhere(r0 => r0.ActorName == actor.Name && r0.Key == key && r0.Name == crStmt.ReminderName);
                state.RepeatingTickCounts.Remove($"rm:{actor.Name}:{key}:{crStmt.ReminderName}");
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, stmts, idx + 1, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;

            case EmitStmt em:
                var mdecl = spec.Messages.First(m => m.Name == em.MsgType);
                var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < mdecl.Fields.Count && i < em.Args.Count; i++)
                {
                    var argVal = ExprEvaluator.Evaluate(em.Args[i], evalEnv);
                    payload[mdecl.Fields[i].Name] = argVal is HashSet<string> argSet ? new HashSet<string>(argSet, StringComparer.Ordinal) : argVal;
                }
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
                bool ifTaken = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(ifs.Condition, evalEnv));
                state.GuardLog = new GuardLogEntry(ifs, ifs.Condition, "if", ifTaken, evalEnv, state.GuardLog);
                var branch = ifTaken ? ifs.ThenBranch : ifs.ElseBranch;
                var combined = new List<ActorStmt>(branch);
                combined.AddRange(stmts.Skip(idx + 1));
                foreach (var r in ExecuteActorStatements(state, rollbackState, actor, key, msgParamName, msgPayload, combined, 0, locals, spec, verify, decisions, judges, enums, allowReentrantYield, msgType, sender))
                    yield return r;
                break;
        }
    }

    private static Dictionary<string, object?> ComputePreYieldFieldWrites(
        Dictionary<string, object?> committedFields,
        Dictionary<string, object?> draftFields)
    {
        var writes = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (fn, dv) in draftFields)
        {
            committedFields.TryGetValue(fn, out var cv);
            if (!ExprEvaluator.ValuesEqual(cv, dv))
                writes[fn] = dv is HashSet<string> hs ? new HashSet<string>(hs, StringComparer.Ordinal) : dv;
        }
        return writes;
    }

    private static List<object?> EvaluateDecisionAcrossTunableEnvelope(
        DecisionDecl dec,
        Dictionary<string, object?> dEnv,
        Dictionary<string, DecisionDecl> allDecisions)
    {
        var tunableExprs = dec.Utility is not null
            ? dec.Utility.HardConstraints.Concat(dec.Utility.Terms.Select(t => t.ValueExpr))
            : dec.Rows.SelectMany(r => new[] { r.Condition, r.Result });
        var tunables = tunableExprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder).ToList();

        if (tunables.Count == 0)
            return [ExprEvaluator.EvaluateDecision(dec, dEnv, allDecisions: allDecisions)];

        var maps = new List<Dictionary<string, double>> { new(StringComparer.Ordinal) };
        for (int i = 0; i < tunables.Count; i++)
        {
            var t = tunables[i];
            var candidates = new[] { t.MinVal, t.DefaultVal, t.MaxVal }.Distinct().ToList();
            var next = new List<Dictionary<string, double>>();
            foreach (var m in maps)
            {
                foreach (var c in candidates)
                    next.Add(new Dictionary<string, double>(m, StringComparer.Ordinal) { [$"{dec.Name}#{i}"] = c });
            }
            maps = next;
        }

        var distinct = new List<object?>();
        foreach (var tunMap in maps)
        {
            var res = ExprEvaluator.EvaluateDecision(dec, dEnv, tunableOverrides: tunMap, allDecisions: allDecisions);
            if (!distinct.Any(prev => ExprEvaluator.ValuesEqual(prev, res)))
                distinct.Add(res);
        }
        return distinct;
    }

    internal static List<double> PartitionProbabilityThresholds(string memberName, OrgSpec spec)
    {
        var cuts = new SortedSet<double> { 0.0, 1.0 };
        void ScanExpr(Expr e)
        {
            switch (e)
            {
                case BinaryExpr b:
                    if (MentionsMember(b.Left, memberName) || MentionsMember(b.Right, memberName))
                    {
                        AddThreshold(b.Left);
                        AddThreshold(b.Right);
                    }
                    ScanExpr(b.Left);
                    ScanExpr(b.Right);
                    break;
                case UnaryExpr u: ScanExpr(u.Operand); break;
                case CallExpr c: foreach (var a in c.Args) ScanExpr(a); break;
                case MemberExpr m: ScanExpr(m.Target); break;
            }
        }
        void ScanStmts(IReadOnlyList<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                switch (s)
                {
                    case RequireStmt req: ScanExpr(req.Condition); break;
                    case StashUntilStmt su: ScanExpr(su.Condition); break;
                    case AssignStmt a: ScanExpr(a.Value); break;
                    case EmitStmt em: foreach (var arg in em.Args) ScanExpr(arg); break;
                    case IfStmt ifs:
                        ScanExpr(ifs.Condition);
                        ScanStmts(ifs.ThenBranch);
                        ScanStmts(ifs.ElseBranch);
                        break;
                }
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
        foreach (var dec in spec.Decisions)
            foreach (var r in dec.Rows)
                ScanExpr(r.Condition);
        foreach (var act in spec.Actors)
            foreach (var h in act.Handlers)
                ScanStmts(h.Body);

        var sorted = cuts.ToList();
        var samples = new List<double>();
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            var mid = Math.Round((sorted[i] + sorted[i + 1]) / 2.0, 4);
            if (mid > sorted[i] && mid < sorted[i + 1]) samples.Add(mid);
        }
        return samples.Count >= 2 ? samples : [0.02, 0.50, 0.98];
    }

    internal static List<Dictionary<string, object?>> EnumerateJudgeEquivalenceCells(JudgeDecl judge, OrgSpec spec)
    {
        // Collect static + tunable thresholds per question name across Decisions AND Actor handlers!
        var dims = new List<(string Name, List<object?> Values)>();
        var confSamples = PartitionProbabilityThresholds("confidence", spec);
        foreach (var q in judge.Questions)
        {
            switch (q)
            {
                case NoulQuestion nq:
                    dims.Add((nq.Name, PartitionProbabilityThresholds(nq.Name, spec).Cast<object?>().ToList()));
                    break;
                case ChoiceQuestion cq:
                    var choiceCells = new List<object?>();
                    foreach (var opt in cq.Options.Keys)
                    {
                        foreach (var conf in confSamples)
                            choiceCells.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = opt, ["confidence"] = conf });
                    }
                    dims.Add((cq.Name, choiceCells));
                    break;
                case ScoreQuestion sq:
                    var scoreVals = Enumerable.Range(0, Math.Max(1, sq.Levels.Count)).Select(i => (object?)(double)i).ToList();
                    dims.Add((sq.Name, scoreVals));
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
                var instanceView = new Dictionary<string, object?>(fields, StringComparer.Ordinal);
                if (!instanceView.ContainsKey("escalated"))
                    instanceView["escalated"] = state.EscalatedKeys.Any(e => e.EndsWith($":{key}", StringComparison.Ordinal));
                var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [a.QuantifierVar] = instanceView };
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(a.Predicate, env)))
                    return a.Name;
            }
        }
        return null;
    }

    private static WorldState BuildInitialState(OrgSpec spec, VerifyDecl verify, Dictionary<string, MsgDecl> msgs)
    {
        var ws = new WorldState();
        foreach (var actor in spec.Actors)
        {
            ws.ActorStates[actor.Name] = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            if (actor.KeyBy is null)
            {
                EnsureActorInstance(ws, actor, "singleton");
            }
            else
            {
                foreach (var k in ResolveBoundedActorKeys(actor, verify, msgs))
                    EnsureActorInstance(ws, actor, k);
            }
        }
        return ws;
    }

    private static IReadOnlyList<string> ResolveBoundedActorKeys(ActorDecl actor, VerifyDecl verify, Dictionary<string, MsgDecl> msgs)
    {
        if (actor.KeyBy is null) return ["singleton"];
        if (verify.Bounds.TryGetValue(actor.KeyBy.Name, out var byField) && byField.Count > 0)
            return byField.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal).ToList();
        if (verify.Bounds.TryGetValue("Id", out var byId) && byId.Count > 0)
            return byId.Select(v => v.ToString()!).Distinct(StringComparer.Ordinal).ToList();
        // Check if any world_emit targeting this actor has an explicit bound on its key-like field
        var inferred = new List<string>();
        foreach (var ext in verify.ExternalEmits.Where(e => e.TargetActor == actor.Name))
        {
            if (!msgs.TryGetValue(ext.MsgType, out var md)) continue;
            var kf = md.Fields.FirstOrDefault(f => f.Name == actor.KeyBy.Name) ?? md.Fields.FirstOrDefault(f => f.TypeName == "Id");
            if (kf is not null && verify.Bounds.TryGetValue(kf.Name, out var kvals))
                inferred.AddRange(kvals.Select(v => v.ToString()!));
        }
        if (inferred.Count > 0) return inferred.Distinct(StringComparer.Ordinal).ToList();
        return ["K1"];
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
