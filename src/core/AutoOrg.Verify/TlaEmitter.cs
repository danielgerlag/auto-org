using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Compiles any `.aorg` specification + `verify` block into a complete, TLC-runnable TLA+ module and `.cfg` file.
/// Translates `decision` tables (including tunable ranges and partial tables), `judge` equivalence cells
/// (using exact milli-unit threshold partitioning across decisions &amp; handlers), keyed &amp; singleton `actor` handlers
/// (with SSA locals, TLA+ keyword escaping, repeating timers/reminders, and reentrant suspend/resume rebasing),
/// demonic nondeterministic `agent` transitions (with MaxAgentSteps &amp; budget caps), per-payload `world_emit` inputs,
/// human `role` approvals/SLA escalation chains, safety invariants, and temporal liveness properties.
/// </summary>
public static class TlaEmitter
{
    private const int FloatScale = 1000;

    private static readonly HashSet<string> ReservedTlaIds = new(StringComparer.Ordinal)
    {
        // TLA+ keywords & built-ins
        "ASSUME", "ASSUMPTION", "AXIOM", "BOOLEAN", "BY", "CASE", "CHOOSE", "CONSTANT", "CONSTANTS",
        "COROLLARY", "DEF", "DEFINE", "DEFS", "DOMAIN", "ELSE", "ENABLED", "EXCEPT", "EXTENDS",
        "FALSE", "HAVE", "HIDE", "IF", "IN", "INSTANCE", "LAMBDA", "LEMMA", "LET", "LOCAL",
        "MODULE", "NEW", "OBVIOUS", "OMITTED", "ONLY", "OTHER", "PICK", "PROOF", "PROPOSITION",
        "PROVE", "QED", "RECURSIVE", "SF", "STATE", "STRING", "SUBSET", "SUFFICES", "TAKE",
        "TEMPORAL", "THEOREM", "THEN", "TRUE", "UNCHANGED", "UNION", "USE", "VARIABLE", "VARIABLES",
        "WF", "WITH", "WITNESS", "ACTION",
        // Top-level emitter variables & constants
        "Init", "Next", "Spec", "vars", "Ids", "Hashes", "MaxAgentSteps", "MaxMailboxes", "MaxRepeatTicks",
        "mailboxes", "approvals", "escalated", "worldFired", "agentSteps",
        "correlationCostCents", "correlationTokens", "stepParity", "suspended",
        "Fairness", "PendingMessages", "PendingCount", "DropTicks", "MailboxLimitExceeded",
        // Operators from the standard Bags module
        "IsABag", "BagToSet", "SetToBag", "BagIn", "EmptyBag", "BagUnion", "SubBag", "BagOfAll", "BagCardinality", "CopiesIn"
    };

    /// <summary>A TLA+ bag holding one copy of each message expression.</summary>
    private static string BagOf(IEnumerable<string> msgs) =>
        string.Join(" (+) ", msgs.Select(m => $"SetToBag({{{m}}})"));

    private static string AddToBag(string bag, IEnumerable<string> msgs) => $"({bag} (+) {BagOf(msgs)})";

    private static string RemoveOneCopy(string bag, string msg) => $"({bag} (-) SetToBag({{{msg}}}))";

    /// <summary>
    /// The instance key an agent escalation marks, as the BFS checker and the runtime replay attribute it: the first
    /// payload field of the agent's inbound message (its correlation id), not the mailbox routing key of that message.
    /// </summary>
    private static string AgentEscalationKeyExpr(IEnumerable<MsgDecl> msgs)
    {
        var arms = msgs.Where(m => m.Fields.Count > 0).Select(m =>
        {
            var first = m.Fields[0];
            var access = $"_ao_msg.payload.{SafeId(first.Name)}";
            // Escalated keys are strings; the checker uses the value's string form for non-string fields.
            var key = first.TypeName is "Int" or "Float" or "Bool" ? $"ToString({access})" : access;
            return $"_ao_msg.type = {Quote(m.Name)} -> {key}";
        }).ToList();
        return arms.Count == 0 ? Quote("global") : $"(CASE {string.Join(" [] ", arms)} [] OTHER -> {Quote("global")})";
    }

    /// <summary>
    /// The instance an actor message addresses, by the runtime rule (<see cref="OrgStepKernel.ResolveEntityKey"/>):
    /// the payload's <c>keyed_by</c> field, else <see cref="OrgStepKernel.SingletonKey"/>.
    /// </summary>
    private static string RuntimeKeyExpr(ActorDecl actor, IReadOnlyDictionary<string, string> payloadFieldExprs) =>
        actor.KeyBy is not null && payloadFieldExprs.TryGetValue(actor.KeyBy.Name, out var k)
            ? k
            : Quote(OrgStepKernel.SingletonKey);

    /// <summary>
    /// The runtime's `ApprovalGranted` payload (ActorStateCodec.Materialize): the requesting actor's key field (or
    /// `task_id` when unkeyed) holding its instance key, the approving role and the bound payload hash.
    /// </summary>
    private static string ApprovalPayloadRecord(ActorDecl actor) =>
        $"[{SafeId(actor.KeyBy?.Name ?? "task_id")} |-> _ao_pa.key, {SafeId("role")} |-> _ao_pa.role, {SafeId("payload_hash")} |-> _ao_pa.hash]";

    /// <summary>
    /// The frame condition closing every step: variables not in <paramref name="modified"/> stay unchanged, and
    /// `stepParity` (when present) flips.
    /// </summary>
    private static string UnchangedClause(IReadOnlyList<string> allVars, IEnumerable<string> modified)
    {
        var modSet = new HashSet<string>(modified, StringComparer.Ordinal) { "stepParity" };
        var kept = allVars.Where(v => !modSet.Contains(v)).ToList();
        var parity = allVars.Contains("stepParity") ? "/\\ stepParity' = 1 - stepParity " : "";
        return kept.Count > 0 ? $"{parity}/\\ UNCHANGED <<{string.Join(", ", kept)}>>" : parity.Length > 0 ? parity.TrimEnd() : "/\\ TRUE";
    }

    /// <summary>Whether handler <paramref name="h"/> accepts `_ao_msg` (its type, from an allowed source; `*` allows any).</summary>
    private static string HandlerAccepts(ActorHandler h) =>
        h.AllowedSources.Contains("*")
            ? $"(_ao_msg.type = {Quote(h.MsgType)})"
            : $"(_ao_msg.type = {Quote(h.MsgType)} /\\ _ao_msg.src \\in {{{string.Join(", ", h.AllowedSources.Select(Quote))}}})";

    private static bool ContainsApprovalRequest(IEnumerable<ActorStmt> stmts) => stmts.Any(s => s switch
    {
        RequestApprovalStmt => true,
        IfStmt ifs => ContainsApprovalRequest(ifs.ThenBranch) || ContainsApprovalRequest(ifs.ElseBranch),
        _ => false
    });

    /// <summary>
    /// Whether some message can reach a keyed actor without its key field (a handled message type that lacks it, or an
    /// emit that omits it), so the runtime routes it to the singleton instance. Approvals always carry the key field.
    /// </summary>
    private static bool KeyedActorReceivesUnkeyedMessages(OrgSpec spec, ActorDecl actor, Dictionary<string, MsgDecl> msgByName)
    {
        var keyName = actor.KeyBy!.Name;
        foreach (var h in actor.Handlers)
        {
            if (h.HandlerKind is "timer" or "reminder" || h.MsgType == "ApprovalGranted") continue;
            if (msgByName.TryGetValue(h.MsgType, out var mdecl) && mdecl.Fields.All(f => f.Name != keyName)) return true;
        }

        bool EmitOmitsKey(IEnumerable<ActorStmt> stmts) => stmts.Any(s => s switch
        {
            EmitStmt em => em.Targets.Contains(actor.Name)
                           && msgByName.TryGetValue(em.MsgType, out var md)
                           && md.Fields.ToList().FindIndex(f => f.Name == keyName) is var ki && ki >= 0 && ki >= em.Args.Count,
            IfStmt ifs => EmitOmitsKey(ifs.ThenBranch) || EmitOmitsKey(ifs.ElseBranch),
            _ => false
        });
        return spec.Actors.Any(a => a.Handlers.Any(h => EmitOmitsKey(h.Body)));
    }

    private static string SafeId(string name)
    {
        var clean = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));
        if (string.IsNullOrEmpty(clean) || char.IsDigit(clean[0])) clean = "u_" + clean;
        if (ReservedTlaIds.Contains(clean) || clean.StartsWith("_ao_", StringComparison.Ordinal))
            return "u_" + clean;
        return clean;
    }

    private sealed record YieldResumeSpec(
        ActorDecl Actor,
        int HandlerIdx,
        int YieldId,
        string ParamName,
        IReadOnlyList<ActorStmt> RemainingStmts,
        ActorStmt YieldStmt,
        IReadOnlyList<string> CapturedLocals,
        IReadOnlyList<string> CapturedExternArgNames);

    private sealed record DecisionTunableInfo(IReadOnlyList<TunableExpr> Tunables);

    public static string EmitTlaModule(OrgSpec spec, VerifyDecl verify)
    {
        var sb = new StringBuilder();
        var roleNames = spec.Roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var enumValues = spec.Enums.SelectMany(e => e.Values).ToHashSet(StringComparer.Ordinal);
        var msgByName = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var actorByName = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var judgeByName = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        var toolByName = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var externByName = spec.ExternFunctions.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var decisionByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var decisionTunables = spec.Decisions.ToDictionary(d => d.Name, d => new DecisionTunableInfo(CollectDecisionTunables(d)), StringComparer.Ordinal);

        int maxAgentSteps = ExtractIntBound(verify, "MaxAgentSteps", VerificationDefaults.MaxAgentSteps);
        int maxMailboxes = ExtractIntBound(verify, "MaxMailboxes", VerificationDefaults.MaxMailboxes);
        int maxRepeatTicks = ExtractIntBound(verify, "MaxRepeatTicks", VerificationDefaults.MaxRepeatTicks);
        var idValues = ExtractSetValues(verify, "Id", ["\"K1\""]);
        var hashValues = ExtractSetValues(verify, "Hash", ["\"H1\"", "\"H2\""]);

        bool hasReentrant = spec.Actors.Any(a => a.IsReentrant || a.Handlers.Any(h => h.IsReentrant));
        // Every step flips `stepParity`, so a step that leaves the org state unchanged (e.g. a handler that consumes a
        // message and re-emits an identical one) still counts as its fairness class being taken, as in the BFS checker.
        bool useStepParity = verify.Temporals.Count > 0;

        sb.AppendLine($"---- MODULE {spec.Name}_{verify.Name} ----");
        sb.AppendLine("EXTENDS Integers, Sequences, FiniteSets, Bags, TLC");
        sb.AppendLine();

        sb.AppendLine($"Ids == {{{string.Join(", ", idValues)}}}");
        sb.AppendLine($"Hashes == {{{string.Join(", ", hashValues)}}}");
        sb.AppendLine($"MaxAgentSteps == {maxAgentSteps}");
        sb.AppendLine($"MaxMailboxes == {maxMailboxes}");
        sb.AppendLine($"MaxRepeatTicks == {maxRepeatTicks}");
        sb.AppendLine();

        // `mailboxes` is a bag (multiset) of [src, dst, type, key, payload] records, so identical in-flight messages stay distinct.
        // Pending messages exclude in-progress agent activations (`_ao_turn`) and timer/reminder ticks, which the BFS checker
        // keeps outside its mailbox.
        sb.AppendLine(@"\* --- Mailbox (bag of [src, dst, type, key, payload]) helpers ---");
        sb.AppendLine($"PendingMessages(B) == [_ao_m \\in {{_ao_x \\in DOMAIN B : \"_ao_turn\" \\notin DOMAIN _ao_x.payload /\\ _ao_x.src \\notin {{{Quote(OrgStepKernel.TimerSender)}, {Quote(OrgStepKernel.ReminderSender)}}}}} |-> B[_ao_m]]");
        sb.AppendLine("PendingCount(B) == BagCardinality(PendingMessages(B))");
        sb.AppendLine("DropTicks(B, d, k, t) == [_ao_m \\in {_ao_x \\in DOMAIN B : ~(_ao_x.dst = d /\\ _ao_x.key = k /\\ _ao_x.type = t)} |-> B[_ao_m]]");
        sb.AppendLine();

        var vars = new List<string> { "mailboxes", "approvals", "escalated", "worldFired", "agentSteps", "correlationCostCents", "correlationTokens" };
        if (hasReentrant) vars.Add("suspended");
        if (useStepParity) vars.Add("stepParity");
        foreach (var a in spec.Actors)
            vars.Add($"actor_{a.Name}");

        sb.AppendLine("VARIABLES " + string.Join(", ", vars));
        sb.AppendLine("vars == <<" + string.Join(", ", vars) + ">>");
        sb.AppendLine();

        string FormatUnchanged(params string[] omitted) => UnchangedClause(vars, omitted);

        sb.AppendLine(@"\* --- Pure Deterministic Decision Operators (floats/probabilities scaled *1000) ---");
        // `protocol` decisions call their approver decision, which TLA+ requires to be defined first.
        foreach (var d in spec.Decisions.OrderBy(x => x.HitPolicy == "protocol" ? 1 : 0))
        {
            var tunInfo = decisionTunables[d.Name];
            var paramAliases = d.Params.ToDictionary(p => p.Name, p => SafeId(p.Name), StringComparer.Ordinal);
            var psList = d.Params.Select(p => SafeId(p.Name)).ToList();
            for (int ti = 0; ti < tunInfo.Tunables.Count; ti++)
                psList.Add($"_ao_t{ti}");
            var ps = string.Join(", ", psList);
            int tunIdx = 0;
            var ctx = new ExprRenderContext(roleNames, enumValues, LocalAliases: paramAliases, NextTunableParam: () => $"_ao_t{tunIdx++}");
            sb.AppendLine($"Decision_{d.Name}({ps}) ==");
            sb.AppendLine("  " + RenderDecisionBody(d, ctx, decisionByName, decisionTunables));
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Neural Judge Equivalence-Interval Abstractions (probabilities scaled 0..1000) ---");
        var valueDomains = ValueDomains.For(spec, verify);
        List<int> ScaledSamples(string judgeName, string path, string legacy) =>
            valueDomains.JudgeProbabilitySamples(judgeName, path, legacy).Select(ScaleFloat).Distinct().OrderBy(x => x).ToList();
        foreach (var j in spec.Judges)
        {
            sb.AppendLine($"Judge_{j.Name}_Cells ==");
            var fields = new List<string> { $"status: {{{string.Join(", ", OrgModelChecker.JudgeStatusesFor(spec, verify).Select(Quote))}}}" };
            foreach (var q in j.Questions)
            {
                var qid = SafeId(q.Name);
                switch (q)
                {
                    case NoulQuestion nq:
                    {
                        var pts = ScaledSamples(j.Name, nq.Name, nq.Name);
                        fields.Add($"{qid}: {{{string.Join(", ", pts)}}}");
                        break;
                    }
                    case ChoiceQuestion cq:
                        var confCuts = ScaledSamples(j.Name, $"{cq.Name}.confidence", "confidence");
                        fields.Add($"{qid}: [value: {{{string.Join(", ", cq.Options.Keys.Select(Quote))}}}, confidence: {{{string.Join(", ", confCuts)}}}]");
                        break;
                    case ScoreQuestion sq:
                        fields.Add($"{qid}: 0..{Math.Max(0, sq.Levels.Count - 1)}");
                        break;
                    default:
                        fields.Add($"{qid}: BOOLEAN");
                        break;
                }
            }
            sb.AppendLine("  [" + string.Join(", ", fields) + "]");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Initial Actor States ---");
        foreach (var a in spec.Actors)
        {
            string keyDom;
            if (a.KeyBy is null)
            {
                keyDom = $"{{{Quote(OrgStepKernel.SingletonKey)}}}";
            }
            else
            {
                var keyVals = verify.Bounds.TryGetValue(a.KeyBy.Name, out var kb) && kb.Count > 0
                    ? kb.Select(FormatBoundValue).ToList()
                    : idValues;
                keyDom = ReferenceEquals(keyVals, idValues) ? "Ids" : "{" + string.Join(", ", keyVals) + "}";
                // Messages without the key field route to the singleton instance (string keys only: TLC cannot mix types in a set).
                if (keyVals.All(v => v.StartsWith('"')) && KeyedActorReceivesUnkeyedMessages(spec, a, msgByName))
                    keyDom += $" \\cup {{{Quote(OrgStepKernel.SingletonKey)}}}";
            }
            sb.AppendLine($"Keys_{a.Name} == {keyDom}");
            var fields = a.StateFields.Count > 0
                ? string.Join(", ", a.StateFields.Select(sf => $"{SafeId(sf.Name)} |-> {RenderExpr(sf.DefaultValue, new ExprRenderContext(roleNames, enumValues))}"))
                : "_dummy |-> TRUE";
            sb.AppendLine($"InitState_{a.Name} == [{fields}]");
        }
        sb.AppendLine();

        var nextDisjuncts = new List<string>();
        var worldFairnessClasses = new List<List<string>>();
        sb.AppendLine(@"\* --- World External Input Steps (one step per derived payload, at most MaxWorldInputsPerKey per key) ---");
        int maxWorldPerKey = OrgModelChecker.IntBound(verify, OrgModelChecker.MaxWorldInputsPerKeyBound, OrgModelChecker.DefaultMaxWorldInputsPerKey);
        int worldInputId = 0;
        for (int wi = 0; wi < verify.ExternalEmits.Count; wi++)
        {
            var we = verify.ExternalEmits[wi];
            var mdecl = msgByName[we.MsgType];
            var targetActor = actorByName.GetValueOrDefault(we.TargetActor);

            var payloads = EnumerateTlaPayloads(mdecl, verify, spec, idValues, hashValues);
            var steps = new List<(int Wid, string KeyExpr, string Group, Dictionary<string, string> Payload)>();
            // Fairness class world(i): every input step generated for this `world_emit` declaration.
            var worldClass = new List<string>();
            worldFairnessClasses.Add(worldClass);
            foreach (var pl in payloads)
            {
                var keyExpr = targetActor is not null ? RuntimeKeyExpr(targetActor, pl) : Quote(OrgStepKernel.SingletonKey);
                // Same grouping as the BFS checker: the target actor's key, else the payload's Id fields.
                var group = targetActor is not null
                    ? keyExpr
                    : string.Join(",", mdecl.Fields.Where(f => f.TypeName == "Id").Select(f => pl[f.Name]));
                steps.Add((worldInputId++, keyExpr, group, pl));
            }

            foreach (var (wid, keyExpr, group, pl) in steps)
            {
                var stepName = $"World_{wid}_{SafeId(we.ExternalName)}_{SafeId(we.MsgType)}_Step";
                nextDisjuncts.Add(stepName);
                worldClass.Add(stepName);
                var groupIds = steps.Where(s => s.Group == group).Select(s => s.Wid).ToList();

                var payloadStr = mdecl.Fields.Count == 0
                    ? "[_empty |-> TRUE]"
                    : "[" + string.Join(", ", mdecl.Fields.Select(f => $"{SafeId(f.Name)} |-> {pl[f.Name]}")) + "]";

                sb.AppendLine($"{stepName} ==");
                sb.AppendLine($"  /\\ {wid} \\notin worldFired");
                if (groupIds.Count > maxWorldPerKey)
                    sb.AppendLine($"  /\\ Cardinality(worldFired \\cap {{{string.Join(", ", groupIds)}}}) < {maxWorldPerKey}");
                sb.AppendLine("  /\\ PendingCount(mailboxes) < MaxMailboxes");
                sb.AppendLine($"  /\\ worldFired' = worldFired \\cup {{{wid}}}");
                sb.AppendLine($"  /\\ mailboxes' = {AddToBag("mailboxes", [$"[src |-> {Quote(we.ExternalName)}, dst |-> {Quote(we.TargetActor)}, type |-> {Quote(we.MsgType)}, key |-> {keyExpr}, payload |-> {payloadStr}]"])}");
                sb.AppendLine($"  {FormatUnchanged("worldFired", "mailboxes")}");
                sb.AppendLine();
            }
        }

        sb.AppendLine(@"\* --- Deterministic Actor Handler Steps ---");
        var resumeSpecs = new List<YieldResumeSpec>();
        // Fairness class handler(A,i): the handler's delivery step plus all of its resume steps.
        var handlerFairnessClasses = new Dictionary<(string Actor, int Handler), List<string>>();
        foreach (var a in spec.Actors)
        {
            var stateFieldSet = a.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            for (int hi = 0; hi < a.Handlers.Count; hi++)
            {
                var h = a.Handlers[hi];
                var safeMsgId = string.Concat(h.MsgType.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));
                var stepName = $"Actor_{a.Name}_H{hi}_{safeMsgId}_Step";
                nextDisjuncts.Add(stepName);
                handlerFairnessClasses[(a.Name, hi)] = [stepName];

                var paramAlias = $"_ao_p_{SafeId(h.ParamName)}";

                sb.AppendLine($"{stepName} ==");
                sb.AppendLine("  \\E _ao_msg \\in DOMAIN mailboxes :");
                sb.AppendLine($"    /\\ _ao_msg.dst = {Quote(a.Name)}");
                sb.AppendLine($"    /\\ {HandlerAccepts(h)}");
                sb.AppendLine($"    /\\ _ao_msg.key \\in Keys_{a.Name}");

                // For repeating timers/reminders, pre-enqueue next tick (tick+1 <= MaxRepeatTicks) into _ao_mb0;
                // cancel_timer/cancel_reminder inside the handler body cleanly removes it!
                var consumed = RemoveOneCopy("mailboxes", "_ao_msg");
                var nextTick = $"IF _ao_msg.payload.rep /\\ _ao_msg.payload.tick < MaxRepeatTicks THEN {AddToBag(consumed, ["[_ao_msg EXCEPT !.payload.tick = @ + 1]"])} ELSE {consumed}";
                string mb0Expr = h.HandlerKind == "reminder" ? nextTick : consumed;

                bool isRepeatingTimerHandler = h.HandlerKind == "timer";
                var localAliases = new Dictionary<string, string>(StringComparer.Ordinal) { [h.ParamName] = paramAlias };
                int counter = 0;
                bool canYield = hasReentrant && (a.IsReentrant || h.IsReentrant);

                if (isRepeatingTimerHandler)
                {
                    // Repeating timer: nondeterministically either queue next tick OR drop next tick!
                    var mb0Keep = nextTick;
                    var mb0Drop = consumed;
                    var bodyKeep = RenderHandlerStmts(
                        spec, verify, a, hi, h.ParamName, h.Body, 0,
                        "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", hasReentrant ? "_ao_su0" : null,
                        0, stateFieldSet, new Dictionary<string, string>(localAliases, StringComparer.Ordinal),
                        roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                        decisionByName, decisionTunables, idValues, hashValues, vars,
                        allowYield: canYield, resumeSpecs, ref counter, indent: "           ");
                    var bodyDrop = RenderHandlerStmts(
                        spec, verify, a, hi, h.ParamName, h.Body, 0,
                        "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", hasReentrant ? "_ao_su0" : null,
                        0, stateFieldSet, new Dictionary<string, string>(localAliases, StringComparer.Ordinal),
                        roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                        decisionByName, decisionTunables, idValues, hashValues, vars,
                        allowYield: false, resumeSpecs, ref counter, indent: "           ");

                    sb.AppendLine("    /\\ (\\/ (LET _ao_key == _ao_msg.key");
                    sb.AppendLine($"               {paramAlias} == _ao_msg.payload");
                    sb.AppendLine($"               _ao_st0 == actor_{a.Name}[_ao_key]");
                    sb.AppendLine($"               _ao_mb0 == {mb0Keep}");
                    sb.AppendLine("               _ao_ap0 == approvals");
                    sb.AppendLine("               _ao_es0 == escalated");
                    if (hasReentrant) sb.AppendLine("               _ao_su0 == suspended");
                    sb.AppendLine("           IN");
                    sb.AppendLine(bodyKeep + ")");
                    sb.AppendLine("        \\/ (LET _ao_key == _ao_msg.key");
                    sb.AppendLine($"               {paramAlias} == _ao_msg.payload");
                    sb.AppendLine($"               _ao_st0 == actor_{a.Name}[_ao_key]");
                    sb.AppendLine($"               _ao_mb0 == {mb0Drop}");
                    sb.AppendLine("               _ao_ap0 == approvals");
                    sb.AppendLine("               _ao_es0 == escalated");
                    if (hasReentrant) sb.AppendLine("               _ao_su0 == suspended");
                    sb.AppendLine("           IN");
                    sb.AppendLine(bodyDrop + "))");
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine("    /\\ LET _ao_key == _ao_msg.key");
                    sb.AppendLine($"           {paramAlias} == _ao_msg.payload");
                    sb.AppendLine($"           _ao_st0 == actor_{a.Name}[_ao_key]");
                    sb.AppendLine($"           _ao_mb0 == {mb0Expr}");
                    sb.AppendLine("           _ao_ap0 == approvals");
                    sb.AppendLine("           _ao_es0 == escalated");
                    if (hasReentrant) sb.AppendLine("           _ao_su0 == suspended");
                    sb.AppendLine("       IN");

                    var bodyTla = RenderHandlerStmts(
                        spec, verify, a, hi, h.ParamName, h.Body, 0,
                        "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", hasReentrant ? "_ao_su0" : null,
                        0, stateFieldSet, localAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName,
                        decisionByName, decisionTunables, idValues, hashValues, vars,
                        allowYield: canYield, resumeSpecs, ref counter, indent: "       ");
                    sb.AppendLine(bodyTla);
                    sb.AppendLine();
                }
            }
        }

        // Drop steps: the runtime's routing ACL discards a message addressed to an actor that none of its handlers accept.
        var dropSteps = new List<string>();
        sb.AppendLine(@"\* --- Unhandled Message Drop Steps ---");
        foreach (var a in spec.Actors)
        {
            var stepName = $"Actor_{a.Name}_Drop_Step";
            nextDisjuncts.Add(stepName);
            dropSteps.Add(stepName);
            var accepted = a.Handlers.Count == 0 ? "FALSE" : string.Join(" \\/ ", a.Handlers.Select(HandlerAccepts));
            sb.AppendLine($"{stepName} ==");
            sb.AppendLine("  \\E _ao_msg \\in DOMAIN mailboxes :");
            sb.AppendLine($"    /\\ _ao_msg.dst = {Quote(a.Name)}");
            sb.AppendLine($"    /\\ _ao_msg.src \\notin {{{Quote(OrgStepKernel.TimerSender)}, {Quote(OrgStepKernel.ReminderSender)}}}");
            sb.AppendLine($"    /\\ ~({accepted})");
            sb.AppendLine($"    /\\ mailboxes' = {RemoveOneCopy("mailboxes", "_ao_msg")}");
            sb.AppendLine($"    {FormatUnchanged("mailboxes")}");
            sb.AppendLine();
        }

        // Emit Reentrant Resume Steps
        if (resumeSpecs.Count > 0)
        {
            sb.AppendLine(@"\* --- Reentrant Actor Turn Resume Steps (with state rebasing) ---");
            foreach (var rs in resumeSpecs)
            {
                var stepName = $"Actor_{rs.Actor.Name}_H{rs.HandlerIdx}_Resume{rs.YieldId}_Step";
                nextDisjuncts.Add(stepName);
                handlerFairnessClasses[(rs.Actor.Name, rs.HandlerIdx)].Add(stepName);

                var stateFieldSet = rs.Actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var paramAlias = $"_ao_p_{SafeId(rs.ParamName)}";
                var localAliases = new Dictionary<string, string>(StringComparer.Ordinal) { [rs.ParamName] = paramAlias };
                int counter = 0;

                string rebasedSt = rs.Actor.StateFields.Count == 0
                    ? "_ao_fresh"
                    : "[" + string.Join(", ", rs.Actor.StateFields.Select(sf =>
                    {
                        var fid = SafeId(sf.Name);
                        return $"{fid} |-> IF _ao_s.preSt.{fid} # _ao_s.origSt.{fid} THEN _ao_s.preSt.{fid} ELSE _ao_fresh.{fid}";
                    })) + "]";

                sb.AppendLine($"{stepName} ==");
                sb.AppendLine("  \\E _ao_s \\in suspended :");
                sb.AppendLine($"    /\\ _ao_s.actor = {Quote(rs.Actor.Name)}");
                sb.AppendLine($"    /\\ _ao_s.hid = {rs.HandlerIdx}");
                sb.AppendLine($"    /\\ _ao_s.yid = {rs.YieldId}");
                sb.AppendLine("    /\\ LET _ao_key == _ao_s.key");
                sb.AppendLine($"           {paramAlias} == _ao_s.payload");
                sb.AppendLine($"           _ao_fresh == actor_{rs.Actor.Name}[_ao_key]");
                sb.AppendLine($"           _ao_st0 == {rebasedSt}");
                sb.AppendLine("           _ao_mb0 == mailboxes");
                sb.AppendLine("           _ao_ap0 == approvals");
                sb.AppendLine("           _ao_es0 == escalated");
                sb.AppendLine("           _ao_su0 == suspended \\ {_ao_s}");
                foreach (var locName in rs.CapturedLocals)
                {
                    if (locName == rs.ParamName) continue;
                    var alias = $"_ao_l_{SafeId(locName)}_{++counter}";
                    localAliases[locName] = alias;
                    sb.AppendLine($"           {alias} == _ao_s.locals.{SafeId(locName)}");
                }
                sb.AppendLine("       IN");

                string resumeBody;
                switch (rs.YieldStmt)
                {
                    case LetCallStmt lc:
                    {
                        if (lc.VarName is null)
                        {
                            resumeBody = RenderHandlerStmts(
                                spec, verify, rs.Actor, rs.HandlerIdx, rs.ParamName, rs.RemainingStmts, 0,
                                "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", "_ao_su0",
                                0, stateFieldSet, localAliases, roleNames, enumValues,
                                msgByName, actorByName, judgeByName, toolByName, externByName,
                                decisionByName, decisionTunables, idValues, hashValues, vars,
                                allowYield: false, resumeSpecs, ref counter, indent: "       ");
                        }
                        else
                        {
                            var retType = toolByName.GetValueOrDefault(lc.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)?.ReturnType ?? "Str";
                            var dom = DomainForToolReturn(lc.ToolName, lc.OpName, retType, verify, spec, idValues, hashValues);
                            var varAlias = $"_ao_l_{SafeId(lc.VarName)}_{++counter}";
                            localAliases[lc.VarName] = varAlias;
                            var rest = RenderHandlerStmts(
                                spec, verify, rs.Actor, rs.HandlerIdx, rs.ParamName, rs.RemainingStmts, 0,
                                "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", "_ao_su0",
                                0, stateFieldSet, localAliases, roleNames, enumValues,
                                msgByName, actorByName, judgeByName, toolByName, externByName,
                                decisionByName, decisionTunables, idValues, hashValues, vars,
                                allowYield: false, resumeSpecs, ref counter, indent: "         ");
                            resumeBody = $"       \\E {varAlias} \\in {{{string.Join(", ", dom)}}} :\n{rest}";
                        }
                        break;
                    }
                    case LetExternStmt le:
                    {
                        var extDecl = externByName.GetValueOrDefault(le.ExternName);
                        var dom = DomainForExternReturn(extDecl, le.ExternName, extDecl?.ReturnType ?? "Str", verify, spec, idValues, hashValues);
                        var varAlias = $"_ao_l_{SafeId(le.VarName)}_{++counter}";
                        localAliases[le.VarName] = varAlias;
                        var rest = RenderHandlerStmts(
                            spec, verify, rs.Actor, rs.HandlerIdx, rs.ParamName, rs.RemainingStmts, 0,
                            "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", "_ao_su0",
                            0, stateFieldSet, localAliases, roleNames, enumValues,
                            msgByName, actorByName, judgeByName, toolByName, externByName,
                            decisionByName, decisionTunables, idValues, hashValues, vars,
                            allowYield: false, resumeSpecs, ref counter, indent: "         ");
                        if (extDecl?.Ensures is not null)
                        {
                            var ensAliases = new Dictionary<string, string>(StringComparer.Ordinal) { ["result"] = varAlias };
                            for (int pi = 0; pi < extDecl.Params.Count && pi < rs.CapturedExternArgNames.Count; pi++)
                                ensAliases[extDecl.Params[pi].Name] = $"_ao_s.eargs.{SafeId(rs.CapturedExternArgNames[pi])}";
                            var ensTla = RenderExpr(extDecl.Ensures, new ExprRenderContext(roleNames, enumValues, LocalAliases: ensAliases));
                            resumeBody = $"       \\E {varAlias} \\in {{{string.Join(", ", dom)}}} :\n         (({ensTla}) /\\\n{rest})";
                        }
                        else
                        {
                            resumeBody = $"       \\E {varAlias} \\in {{{string.Join(", ", dom)}}} :\n{rest}";
                        }
                        break;
                    }
                    case LetJudgeStmt lj:
                    {
                        var varAlias = $"_ao_l_{SafeId(lj.VarName)}_{++counter}";
                        localAliases[lj.VarName] = varAlias;
                        var rest = RenderHandlerStmts(
                            spec, verify, rs.Actor, rs.HandlerIdx, rs.ParamName, rs.RemainingStmts, 0,
                            "_ao_st0", "_ao_st0", "_ao_mb0", "_ao_ap0", "_ao_es0", "_ao_su0",
                            0, stateFieldSet, localAliases, roleNames, enumValues,
                            msgByName, actorByName, judgeByName, toolByName, externByName,
                            decisionByName, decisionTunables, idValues, hashValues, vars,
                            allowYield: false, resumeSpecs, ref counter, indent: "         ");
                        resumeBody = $"       \\E {varAlias} \\in Judge_{lj.JudgeName}_Cells :\n{rest}";
                        break;
                    }
                    default:
                        resumeBody = "       FALSE";
                        break;
                }
                sb.AppendLine(resumeBody);
                sb.AppendLine();
            }
        }

        sb.AppendLine(@"\* --- Demonic Nondeterministic Agent Abstractions ---");
        int agentStepCostCents = verify.Bounds.TryGetValue("AgentStepCostUsd", out var acv) && acv.Count > 0
            ? (int)Math.Round(Convert.ToDouble(acv[0], CultureInfo.InvariantCulture) * 100.0)
            : 25;
        int agentStepTokens = verify.Bounds.TryGetValue("AgentStepTokens", out var atv) && atv.Count > 0
            ? Convert.ToInt32(atv[0], CultureInfo.InvariantCulture)
            : 1000;

        var budgetGuards = new List<string>();
        bool anyBudgetEscalates = false;
        foreach (var b in spec.Budgets)
        {
            if (b.MaxUsdPerCorrelation is double mu)
                budgetGuards.Add($"(correlationCostCents + {agentStepCostCents} <= {(int)Math.Round(mu * 100.0)})");
            if (b.MaxTokensPerCorrelation is int mt)
                budgetGuards.Add($"(correlationTokens + {agentStepTokens} <= {mt})");
            if (string.Equals(b.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && b.EscalateRole is not null)
                anyBudgetEscalates = true;
        }
        string budgetOkExpr = budgetGuards.Count > 0 ? string.Join(" /\\ ", budgetGuards) : "TRUE";
        string consumedAgentMsg = RemoveOneCopy("mailboxes", "_ao_msg");
        string agentEscKey = AgentEscalationKeyExpr(msgByName.Values);

        foreach (var ag in spec.Agents)
        {
            var stepName = $"Agent_{ag.Name}_Step";
            nextDisjuncts.Add(stepName);

            sb.AppendLine($"{stepName} ==");
            sb.AppendLine("  \\E _ao_msg \\in DOMAIN mailboxes :");
            sb.AppendLine($"    /\\ _ao_msg.dst = {Quote(ag.Name)}");
            // Disjunct 1: MaxAgentSteps reached -> escalate!
            sb.AppendLine("    /\\ (\\/ (/\\ agentSteps >= MaxAgentSteps");
            sb.AppendLine($"            /\\ escalated' = escalated \\cup {{{agentEscKey}}}");
            sb.AppendLine($"            /\\ mailboxes' = {consumedAgentMsg}");
            sb.AppendLine($"            {FormatUnchanged("escalated", "mailboxes")})");

            // Disjunct 2: Budget cap reached -> escalate or halt!
            if (budgetGuards.Count > 0)
            {
                sb.AppendLine($"        \\/ (/\\ agentSteps < MaxAgentSteps /\\ ~({budgetOkExpr})");
                sb.AppendLine($"            /\\ mailboxes' = {consumedAgentMsg}");
                if (anyBudgetEscalates)
                {
                    sb.AppendLine($"            /\\ escalated' = escalated \\cup {{{agentEscKey}}}");
                    sb.AppendLine($"            {FormatUnchanged("escalated", "mailboxes")})");
                }
                else
                {
                    sb.AppendLine($"            {FormatUnchanged("mailboxes")})");
                }
            }

            // Disjunct 3: Normal demonic agent step within step & budget caps
            sb.AppendLine($"        \\/ (/\\ agentSteps < MaxAgentSteps{(budgetGuards.Count > 0 ? $" /\\ {budgetOkExpr}" : "")}");
            sb.AppendLine($"            /\\ (\\/ (/\\ escalated' = escalated \\cup {{{agentEscKey}}}");
            sb.AppendLine($"                    /\\ mailboxes' = {consumedAgentMsg}");
            sb.AppendLine($"                    {FormatUnchanged("escalated", "mailboxes")})");

            bool pinKeys = !(verify.Bounds.TryGetValue(OrgModelChecker.AgentKeyPinningBound, out var pk) && pk.Count > 0 && !ExprEvaluator.ToBool(pk[0]));
            int toolSpendCents = (int)Math.Round(OrgModelChecker.AgentMaxToolSpendUsd(ag, spec) * 100.0);
            int maxEmits = OrgModelChecker.IntBound(verify, OrgModelChecker.MaxAgentEmitsPerActivationBound, OrgModelChecker.DefaultMaxAgentEmitsPerActivation);
            // A continuing activation keeps its inbound message, tagged with how many emits it has made so far.
            const string turnExpr = "(IF \"_ao_turn\" \\in DOMAIN _ao_msg.payload THEN _ao_msg.payload[\"_ao_turn\"] ELSE 0)";
            string continued = $"[_ao_msg EXCEPT !.payload = (\"_ao_turn\" :> {turnExpr} + 1) @@ _ao_msg.payload]";
            foreach (var route in ag.Emits)
            {
                var mdecl = msgByName[route.MsgType];
                foreach (var tgt in route.Targets)
                {
                    // Same choices as the BFS checker: optional priced tool spend, and whether the activation keeps going
                    // after this emit (`_ao_cont`, only while another agent step remains).
                    var quantifiers = new List<string>();
                    if (toolSpendCents > 0) quantifiers.Add($"_ao_tc \\in {{0, {toolSpendCents}}}");
                    quantifiers.Add("_ao_cont \\in BOOLEAN");
                    string remaining = $"(IF _ao_cont THEN {AddToBag(consumedAgentMsg, [continued])} ELSE {consumedAgentMsg})";
                    string mailboxUpdate;

                    if (tgt == "External")
                    {
                        mailboxUpdate = remaining;
                    }
                    else
                    {
                        var tgtActor = actorByName.GetValueOrDefault(tgt);
                        var fieldExprs = new List<(string Name, string Expr)>();
                        foreach (var f in mdecl.Fields)
                        {
                            var dom = DomainForField(mdecl, f, verify, spec, idValues, hashValues);
                            var sid = SafeId(f.Name);
                            var qv = $"_ao_v_{sid}";
                            if (f.TypeName == "Id" && pinKeys)
                            {
                                // Correlation-key pinning: a same-named inbound field fixes the value; otherwise it is free.
                                quantifiers.Add($"{qv} \\in (IF \"{sid}\" \\in DOMAIN _ao_msg.payload /\\ _ao_msg.payload.{sid} # \"\" THEN {{_ao_msg.payload.{sid}}} ELSE {{{string.Join(", ", dom)}}})");
                                fieldExprs.Add((f.Name, qv));
                            }
                            else if (dom.Count == 1)
                            {
                                fieldExprs.Add((f.Name, dom[0]));
                            }
                            else
                            {
                                quantifiers.Add($"{qv} \\in {{{string.Join(", ", dom)}}}");
                                fieldExprs.Add((f.Name, qv));
                            }
                        }

                        var keyExpr = tgtActor is not null
                            ? RuntimeKeyExpr(tgtActor, fieldExprs.ToDictionary(fe => fe.Name, fe => fe.Expr, StringComparer.Ordinal))
                            : Quote(OrgStepKernel.SingletonKey);
                        var pStr = fieldExprs.Count == 0 ? "[_empty |-> TRUE]" : "[" + string.Join(", ", fieldExprs.Select(fe => $"{SafeId(fe.Name)} |-> {fe.Expr}")) + "]";
                        var newMsg = $"[src |-> {Quote(ag.Name)}, dst |-> {Quote(tgt)}, type |-> {Quote(route.MsgType)}, key |-> {keyExpr}, payload |-> {pStr}]";
                        mailboxUpdate = AddToBag(remaining, [newMsg]);
                    }

                    sb.AppendLine($"                \\/ (\\E {string.Join(", ", quantifiers)} :");
                    sb.AppendLine($"                      /\\ (_ao_cont => (agentSteps + 1 < MaxAgentSteps /\\ {turnExpr} + 1 < {maxEmits}))");
                    sb.AppendLine("                      /\\ agentSteps' = agentSteps + 1");
                    sb.AppendLine($"                      /\\ correlationCostCents' = correlationCostCents + {agentStepCostCents}{(toolSpendCents > 0 ? " + _ao_tc" : "")}");
                    sb.AppendLine($"                      /\\ correlationTokens' = correlationTokens + {agentStepTokens}");
                    sb.AppendLine($"                      /\\ mailboxes' = {mailboxUpdate}");
                    sb.AppendLine($"                      {FormatUnchanged("agentSteps", "correlationCostCents", "correlationTokens", "mailboxes")})");
                }
            }
            sb.AppendLine("               )))");
            sb.AppendLine();
        }

        var roleFairness = new List<string>();
        var approvingActors = spec.Actors.Where(a => a.Handlers.Any(h => ContainsApprovalRequest(h.Body))).ToList();
        if (approvingActors.Count > 0 || msgByName.ContainsKey("ApprovalGranted"))
        {
            nextDisjuncts.Add("Human_Approval_Step");
            // The runtime routes ApprovalGranted back to the requesting instance with a fixed payload shape per actor.
            var approvalPayload = approvingActors.Count == 1
                ? ApprovalPayloadRecord(approvingActors[0])
                : "(CASE " + string.Join(" [] ", approvingActors.Select(a => $"_ao_pa.actor = {Quote(a.Name)} -> {ApprovalPayloadRecord(a)}")) + ")";

            var escalatableRoles = spec.Roles
                .Where(r => r.TimeoutAction == "escalate" && !string.IsNullOrWhiteSpace(r.EscalateTarget))
                .ToList();

            // Approve (only while the mailbox has room, as in the BFS checker), reject, or SLA-escalate one pending approval.
            void AppendResolution(string? role)
            {
                var branches = new List<string>();
                if (approvingActors.Count > 0)
                {
                    branches.Add(
                        "(/\\ PendingCount(mailboxes) < MaxMailboxes\n" +
                        "            /\\ approvals' = approvals \\ {_ao_pa}\n" +
                        $"            /\\ mailboxes' = {AddToBag("mailboxes", [$"[src |-> _ao_pa.role, dst |-> _ao_pa.actor, type |-> \"ApprovalGranted\", key |-> _ao_pa.key, payload |-> {approvalPayload}]"])}\n" +
                        $"            {FormatUnchanged("approvals", "mailboxes")})");
                }
                // Timeout/Reject branch: honor `on_timeout -> escalate(TargetRole)` chains!
                foreach (var er in escalatableRoles)
                {
                    branches.Add(
                        $"(/\\ _ao_pa.role = {Quote(er.Name)}\n" +
                        $"            /\\ approvals' = (approvals \\ {{_ao_pa}}) \\cup {{[_ao_pa EXCEPT !.role = {Quote(er.EscalateTarget!)}]}}\n" +
                        $"            {FormatUnchanged("approvals")})");
                }
                branches.Add(
                    (escalatableRoles.Count > 0
                        ? $"(/\\ _ao_pa.role \\notin {{{string.Join(", ", escalatableRoles.Select(r => Quote(r.Name)))}}}\n            /\\ approvals' = approvals \\ {{_ao_pa}}\n"
                        : "(/\\ approvals' = approvals \\ {_ao_pa}\n") +
                    "            /\\ escalated' = escalated \\cup {_ao_pa.key}\n" +
                    $"            {FormatUnchanged("approvals", "escalated")})");

                sb.AppendLine("  \\E _ao_pa \\in approvals :");
                if (role is not null) sb.AppendLine($"    /\\ _ao_pa.role = {Quote(role)}");
                sb.AppendLine("    /\\ (\\/ " + string.Join("\n        \\/ ", branches) + ")");
                sb.AppendLine();
            }

            sb.AppendLine(@"\* --- Human Role Approval & SLA Timeout/Escalation Steps ---");
            sb.AppendLine("Human_Approval_Step ==");
            AppendResolution(null);
            // Fairness class role(R): resolve some pending approval currently assigned to R.
            foreach (var r in spec.Roles)
            {
                var opName = $"Human_Approval_Role_{SafeId(r.Name)}";
                sb.AppendLine($"{opName} ==");
                AppendResolution(r.Name);
                roleFairness.Add(opName);
            }
        }

        sb.AppendLine(@"\* --- Specification (Init / Next / Fairness) ---");
        sb.AppendLine("Init ==");
        sb.AppendLine("  /\\ mailboxes = EmptyBag");
        sb.AppendLine("  /\\ approvals = {}");
        sb.AppendLine("  /\\ escalated = {}");
        sb.AppendLine("  /\\ worldFired = {}");
        sb.AppendLine("  /\\ agentSteps = 0");
        sb.AppendLine("  /\\ correlationCostCents = 0");
        sb.AppendLine("  /\\ correlationTokens = 0");
        if (hasReentrant) sb.AppendLine("  /\\ suspended = {}");
        if (useStepParity) sb.AppendLine("  /\\ stepParity = 0");
        foreach (var a in spec.Actors)
            sb.AppendLine($"  /\\ actor_{a.Name} = [_ao_k \\in Keys_{a.Name} |-> InitState_{a.Name}]");
        sb.AppendLine();

        sb.AppendLine("Next ==");
        sb.AppendLine(nextDisjuncts.Count > 0 ? "  \\/ " + string.Join("\n  \\/ ", nextDisjuncts) : "  UNCHANGED vars");
        sb.AppendLine();

        // Weak fairness per class, the same classes the BFS checker uses: handler(A,i) (delivery + resume steps), drop(A),
        // agent(G), role(R) and world(i) (all inputs of one `world_emit`). Only losing an ephemeral timer is unfair.
        var fairness = new List<string>();
        fairness.AddRange(handlerFairnessClasses.Values.Select(steps => $"WF_vars({string.Join(" \\/ ", steps)})"));
        fairness.AddRange(dropSteps.Select(step => $"WF_vars({step})"));
        fairness.AddRange(spec.Agents.Select(ag => $"WF_vars(Agent_{ag.Name}_Step)"));
        fairness.AddRange(roleFairness.Select(op => $"WF_vars({op})"));
        fairness.AddRange(worldFairnessClasses.Where(c => c.Count > 0).Select(steps => $"WF_vars({string.Join(" \\/ ", steps)})"));
        sb.AppendLine("Fairness ==");
        sb.AppendLine(fairness.Count > 0 ? "  /\\ " + string.Join("\n  /\\ ", fairness) : "  TRUE");
        sb.AppendLine();
        sb.AppendLine("Spec == Init /\\ [][Next]_vars /\\ Fairness");
        sb.AppendLine();

        sb.AppendLine(@"\* --- Safety Invariants & Temporal Properties ---");
        // An actor turn, timer, reminder, resume or agent emit that overflows the mailbox fails like the BFS checker's
        // MailboxLimitExceeded (world inputs and approvals are throttled instead, so they never overflow).
        sb.AppendLine("Inv_MailboxLimitExceeded ==");
        sb.AppendLine("  PendingCount(mailboxes) <= MaxMailboxes");
        sb.AppendLine();
        foreach (var inv in verify.Invariants)
        {
            sb.AppendLine($"Inv_{SafeId(inv.Name)} ==");
            if (string.Equals(inv.TargetCollection, "__global__", StringComparison.Ordinal))
            {
                var gCtx = new ExprRenderContext(roleNames, enumValues, IsGlobalInvariant: true);
                sb.AppendLine($"  {RenderExpr(inv.Predicate, gCtx)}");
            }
            else
            {
                var tgtFields = actorByName.GetValueOrDefault(inv.TargetCollection)?.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var qAlias = $"_ao_q_{SafeId(inv.QuantifierVar)}";
                var invCtx = new ExprRenderContext(roleNames, enumValues, QuantifierVar: inv.QuantifierVar, QuantifierAlias: qAlias, StateFields: tgtFields);
                sb.AppendLine($"  \\A _ao_k \\in Keys_{inv.TargetCollection} :");
                sb.AppendLine($"    LET {qAlias} == actor_{inv.TargetCollection}[_ao_k] IN {RenderExpr(inv.Predicate, invCtx)}");
            }
            sb.AppendLine();
        }

        foreach (var tmp in verify.Temporals)
        {
            sb.AppendLine($"Prop_{SafeId(tmp.Name)} ==");
            if (string.Equals(tmp.TargetCollection, "__global__", StringComparison.Ordinal))
            {
                var gCtx = new ExprRenderContext(roleNames, enumValues, IsGlobalInvariant: true);
                sb.AppendLine($"  <>({RenderExpr(tmp.Predicate, gCtx)})");
            }
            else
            {
                var tgtFields = actorByName.GetValueOrDefault(tmp.TargetCollection)?.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var qAlias = $"_ao_q_{SafeId(tmp.QuantifierVar)}";
                var tmpCtx = new ExprRenderContext(roleNames, enumValues, QuantifierVar: tmp.QuantifierVar, QuantifierAlias: qAlias, StateFields: tgtFields);
                sb.AppendLine($"  <>(\\A _ao_k \\in Keys_{tmp.TargetCollection} :");
                sb.AppendLine($"      LET {qAlias} == actor_{tmp.TargetCollection}[_ao_k] IN {RenderExpr(tmp.Predicate, tmpCtx)})");
            }
            sb.AppendLine();
        }

        sb.AppendLine("====");
        return sb.ToString();
    }

    public static string EmitTlcConfig(OrgSpec spec, VerifyDecl verify)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SPECIFICATION Spec");
        sb.AppendLine("INVARIANT Inv_MailboxLimitExceeded");
        foreach (var inv in verify.Invariants)
            sb.AppendLine($"INVARIANT Inv_{SafeId(inv.Name)}");
        foreach (var tmp in verify.Temporals)
            sb.AppendLine($"PROPERTY Prop_{SafeId(tmp.Name)}");
        return sb.ToString();
    }

    private static string RenderHandlerStmts(
        OrgSpec spec,
        VerifyDecl verify,
        ActorDecl actor,
        int handlerIdx,
        string handlerParamName,
        IReadOnlyList<ActorStmt> stmts,
        int index,
        string origStVar,
        string stVar,
        string mbVar,
        string apVar,
        string esVar,
        string? suVar,
        int pathToolCents,
        HashSet<string> stateFields,
        Dictionary<string, string> localAliases,
        HashSet<string> roleNames,
        HashSet<string> enumValues,
        Dictionary<string, MsgDecl> msgByName,
        Dictionary<string, ActorDecl> actorByName,
        Dictionary<string, JudgeDecl> judgeByName,
        Dictionary<string, ToolDecl> toolByName,
        Dictionary<string, ExternFnDecl> externByName,
        Dictionary<string, DecisionDecl> decisionByName,
        Dictionary<string, DecisionTunableInfo> decisionTunables,
        List<string> idValues,
        List<string> hashValues,
        List<string> allVars,
        bool allowYield,
        List<YieldResumeSpec> resumeSpecs,
        ref int counter,
        string indent)
    {
        var ctx = new ExprRenderContext(roleNames, enumValues, StateVar: stVar, StateFields: stateFields, KeyField: actor.KeyBy?.Name, LocalAliases: localAliases);

        string BuildUnchanged(params string[] modified) => UnchangedClause(allVars, modified);

        if (index >= stmts.Count)
        {
            var sbEnd = new StringBuilder();
            var mod = new List<string> { $"actor_{actor.Name}", "mailboxes", "approvals", "escalated" };
            sbEnd.AppendLine($"{indent}/\\ actor_{actor.Name}' = [actor_{actor.Name} EXCEPT ![_ao_key] = {stVar}]");
            sbEnd.AppendLine($"{indent}/\\ mailboxes' = {mbVar}");
            sbEnd.AppendLine($"{indent}/\\ approvals' = {apVar}");
            sbEnd.AppendLine($"{indent}/\\ escalated' = {esVar}");
            if (suVar is not null)
            {
                sbEnd.AppendLine($"{indent}/\\ suspended' = {suVar}");
                mod.Add("suspended");
            }
            if (pathToolCents > 0)
            {
                sbEnd.AppendLine($"{indent}/\\ correlationCostCents' = correlationCostCents + {pathToolCents}");
                mod.Add("correlationCostCents");
            }
            sbEnd.Append($"{indent}{BuildUnchanged(mod.ToArray())}");
            return sbEnd.ToString();
        }

        string BuildSuspendDisjunct(ActorStmt yieldStmt, int extraCostCents, IReadOnlyList<string> externArgExprs, IReadOnlyList<string> externArgNames)
        {
            int yid = resumeSpecs.Count;
            var captured = localAliases.Keys.Where(k => k != handlerParamName).OrderBy(k => k, StringComparer.Ordinal).ToList();
            resumeSpecs.Add(new YieldResumeSpec(
                actor, handlerIdx, yid, handlerParamName,
                stmts.Skip(index + 1).ToList(), yieldStmt, captured, externArgNames));

            var localsRec = captured.Count == 0
                ? "[_empty |-> TRUE]"
                : "[" + string.Join(", ", captured.Select(k => $"{SafeId(k)} |-> {localAliases[k]}")) + "]";
            var eargsPart = externArgExprs.Count > 0
                ? $", eargs |-> [" + string.Join(", ", externArgNames.Zip(externArgExprs, (n, ex) => $"{SafeId(n)} |-> {ex}")) + "]"
                : "";
            var suspRec = $"[actor |-> {Quote(actor.Name)}, key |-> _ao_key, hid |-> {handlerIdx}, yid |-> {yid}, payload |-> {localAliases[handlerParamName]}, preSt |-> {stVar}, origSt |-> {origStVar}, locals |-> {localsRec}{eargsPart}]";

            int totalCost = pathToolCents + extraCostCents;
            var mod = new List<string> { "mailboxes", "approvals", "escalated", "suspended" };
            var sbS = new StringBuilder();
            sbS.AppendLine($"{indent}  (/\\ Cardinality({suVar}) < 2");
            sbS.AppendLine($"{indent}   /\\ suspended' = {suVar} \\cup {{{suspRec}}}");
            sbS.AppendLine($"{indent}   /\\ mailboxes' = {mbVar}");
            sbS.AppendLine($"{indent}   /\\ approvals' = {apVar}");
            sbS.AppendLine($"{indent}   /\\ escalated' = {esVar}");
            if (totalCost > 0)
            {
                sbS.AppendLine($"{indent}   /\\ correlationCostCents' = correlationCostCents + {totalCost}");
                mod.Add("correlationCostCents");
            }
            sbS.Append($"{indent}   {BuildUnchanged(mod.ToArray())})");
            return sbS.ToString();
        }

        var stmt = stmts[index];
        switch (stmt)
        {
            case RequireStmt req:
            {
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                // A failed `require` ends the turn as GuardBlocked: the message (or tick / suspended turn) is consumed and
                // nothing else changes except the pre-commit tool spend so far, exactly like the kernel and BFS checker.
                var cond = RenderExpr(req.Condition, ctx);
                var blockedMod = new List<string> { "mailboxes" };
                var blocked = new StringBuilder();
                blocked.Append($"{indent}   /\\ mailboxes' = _ao_mb0");
                if (suVar is not null)
                {
                    blocked.Append($"\n{indent}   /\\ suspended' = _ao_su0");
                    blockedMod.Add("suspended");
                }
                if (pathToolCents > 0)
                {
                    blocked.Append($"\n{indent}   /\\ correlationCostCents' = correlationCostCents + {pathToolCents}");
                    blockedMod.Add("correlationCostCents");
                }
                blocked.Append($"\n{indent}   {BuildUnchanged(blockedMod.ToArray())}");
                return $"{indent}(\\/ (({cond}) /\\\n{rest})\n{indent} \\/ (~({cond}) /\\\n{blocked}))";
            }

            case StashUntilStmt su:
            {
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}(({RenderExpr(su.Condition, ctx)}) /\\\n{rest})";
            }

            case AssignStmt a:
            {
                if (stateFields.Contains(a.TargetField))
                {
                    var nextSt = $"_ao_st{++counter}";
                    var rhs = RenderExpr(a.Value, ctx);
                    var fid = SafeId(a.TargetField);
                    var update = a.SetAdd
                        ? $"[{stVar} EXCEPT !.{fid} = @ \\cup {{{rhs}}}]"
                        : $"[{stVar} EXCEPT !.{fid} = {rhs}]";
                    var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                        origStVar, nextSt, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                        idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                    return $"{indent}LET {nextSt} == {update} IN\n{rest}";
                }
                else
                {
                    // SSA-version local variable so reassigning `tmp = tmp + 5` never causes SANY duplicate-operator errors!
                    var ssaName = $"_ao_l_{SafeId(a.TargetField)}_{++counter}";
                    var rhs = RenderExpr(a.Value, ctx);
                    var nextAliases = new Dictionary<string, string>(localAliases, StringComparer.Ordinal) { [a.TargetField] = ssaName };
                    var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                        origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, nextAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                        idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                    return $"{indent}LET {ssaName} == {rhs} IN\n{rest}";
                }
            }

            case LetJudgeStmt lj:
            {
                var ssaName = $"_ao_l_{SafeId(lj.VarName)}_{++counter}";
                var nextAliases = new Dictionary<string, string>(localAliases, StringComparer.Ordinal) { [lj.VarName] = ssaName };
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, nextAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "    ");
                var atomic = $"{indent}  (\\E {ssaName} \\in Judge_{lj.JudgeName}_Cells :\n{rest})";
                if (allowYield && suVar is not null)
                {
                    var susp = BuildSuspendDisjunct(lj, 0, [], []);
                    return $"{indent}(\\/ {atomic.TrimStart()}\n{indent} \\/ {susp.TrimStart()})";
                }
                return $"{indent}\\E {ssaName} \\in Judge_{lj.JudgeName}_Cells :\n{rest}";
            }

            case LetDecideStmt ld:
            {
                var ssaName = $"_ao_l_{SafeId(ld.VarName)}_{++counter}";
                var nextAliases = new Dictionary<string, string>(localAliases, StringComparer.Ordinal) { [ld.VarName] = ssaName };
                var argsList = ld.Args.Select(arg => RenderExpr(arg, ctx)).ToList();
                var tunInfo = decisionTunables.GetValueOrDefault(ld.DecisionName);
                if (tunInfo is not null && tunInfo.Tunables.Count > 0)
                {
                    var tQuants = new List<string>();
                    for (int ti = 0; ti < tunInfo.Tunables.Count; ti++)
                    {
                        var tv = $"_ao_tv_{++counter}";
                        var t = tunInfo.Tunables[ti];
                        var vals = new[] { ScaleFloat(t.MinVal), ScaleFloat(t.DefaultVal), ScaleFloat(t.MaxVal) }.Distinct();
                        tQuants.Add($"{tv} \\in {{{string.Join(", ", vals)}}}");
                        argsList.Add(tv);
                    }
                    var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                        origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, nextAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                        idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "    ");
                    return $"{indent}\\E {string.Join(", ", tQuants)} :\n{indent}  LET {ssaName} == Decision_{ld.DecisionName}({string.Join(", ", argsList)}) IN\n{rest}";
                }
                else
                {
                    var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                        origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, nextAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                        idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                    return $"{indent}LET {ssaName} == Decision_{ld.DecisionName}({string.Join(", ", argsList)}) IN\n{rest}";
                }
            }

            case LetExternStmt le:
            {
                var extDecl = externByName.GetValueOrDefault(le.ExternName);
                var dom = DomainForExternReturn(extDecl, le.ExternName, extDecl?.ReturnType ?? "Str", verify, spec, idValues, hashValues);
                var ssaName = $"_ao_l_{SafeId(le.VarName)}_{++counter}";
                var nextAliases = new Dictionary<string, string>(localAliases, StringComparer.Ordinal) { [le.VarName] = ssaName };
                var renderedArgs = le.Args.Select(a => RenderExpr(a, ctx)).ToList();
                var argParamNames = extDecl is not null
                    ? extDecl.Params.Take(renderedArgs.Count).Select(p => p.Name).ToList()
                    : renderedArgs.Select((_, i) => $"arg{i}").ToList();

                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, nextAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "    ");

                string atomicBody;
                if (extDecl?.Ensures is not null)
                {
                    var ensAliases = new Dictionary<string, string>(StringComparer.Ordinal) { ["result"] = ssaName };
                    for (int pi = 0; pi < argParamNames.Count; pi++)
                        ensAliases[argParamNames[pi]] = renderedArgs[pi];
                    var ensTla = RenderExpr(extDecl.Ensures, new ExprRenderContext(roleNames, enumValues, LocalAliases: ensAliases));
                    atomicBody = $"\\E {ssaName} \\in {{{string.Join(", ", dom)}}} :\n{indent}    (({ensTla}) /\\\n{rest})";
                }
                else
                {
                    atomicBody = $"\\E {ssaName} \\in {{{string.Join(", ", dom)}}} :\n{rest}";
                }

                if (allowYield && suVar is not null)
                {
                    var susp = BuildSuspendDisjunct(le, 0, renderedArgs, argParamNames);
                    return $"{indent}(\\/ ({atomicBody})\n{indent} \\/ {susp.TrimStart()})";
                }
                return $"{indent}{atomicBody}";
            }

            case LetCallStmt lc:
            {
                var toolDecl = toolByName.GetValueOrDefault(lc.ToolName);
                int callCents = (int)Math.Round((toolDecl?.CostUsd ?? 0.0) * 100.0);
                bool canYieldHere = allowYield && suVar is not null && toolDecl?.Effect != EffectKind.ExternalIrreversible;

                if (lc.VarName is null)
                {
                    var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                        origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents + callCents, stateFields, localAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                        idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + (canYieldHere ? "    " : ""));
                    if (canYieldHere)
                    {
                        var susp = BuildSuspendDisjunct(lc, callCents, [], []);
                        return $"{indent}(\\/ ({rest.TrimStart()})\n{indent} \\/ {susp.TrimStart()})";
                    }
                    return rest;
                }
                var retType = toolDecl?.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)?.ReturnType ?? "Str";
                var dom = DomainForToolReturn(lc.ToolName, lc.OpName, retType, verify, spec, idValues, hashValues);
                var ssaName = $"_ao_l_{SafeId(lc.VarName)}_{++counter}";
                var nextAliases = new Dictionary<string, string>(localAliases, StringComparer.Ordinal) { [lc.VarName] = ssaName };
                var restBound = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents + callCents, stateFields, nextAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "    ");
                var atomic = $"\\E {ssaName} \\in {{{string.Join(", ", dom)}}} :\n{restBound}";
                if (canYieldHere)
                {
                    var susp = BuildSuspendDisjunct(lc, callCents, [], []);
                    return $"{indent}(\\/ ({atomic})\n{indent} \\/ {susp.TrimStart()})";
                }
                return $"{indent}{atomic}";
            }

            case AppendMemoryStmt:
            case CurateMemoryStmt:
                return RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent);

            case EmitStmt em:
            {
                var internalTargets = em.Targets.Where(t => t != "External").ToList();
                if (internalTargets.Count == 0)
                    return RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                        origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                        msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                        idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent);

                var mdecl = msgByName[em.MsgType];
                var payloadParts = new List<string>();
                for (int fi = 0; fi < mdecl.Fields.Count; fi++)
                {
                    var valExpr = fi < em.Args.Count ? RenderExpr(em.Args[fi], ctx) : "\"\"";
                    payloadParts.Add($"{SafeId(mdecl.Fields[fi].Name)} |-> {valExpr}");
                }
                var pStr = payloadParts.Count == 0 ? "[_empty |-> TRUE]" : "[" + string.Join(", ", payloadParts) + "]";
                var addedMsgs = new List<string>();
                foreach (var tgt in internalTargets)
                {
                    var tgtActor = actorByName.GetValueOrDefault(tgt);
                    string kExpr = "_ao_key";
                    if (tgtActor is not null)
                    {
                        var argExprs = new Dictionary<string, string>(StringComparer.Ordinal);
                        for (int fi = 0; fi < mdecl.Fields.Count && fi < em.Args.Count; fi++)
                            argExprs[mdecl.Fields[fi].Name] = RenderExpr(em.Args[fi], ctx);
                        kExpr = RuntimeKeyExpr(tgtActor, argExprs);
                    }
                    addedMsgs.Add($"[src |-> {Quote(actor.Name)}, dst |-> {Quote(tgt)}, type |-> {Quote(em.MsgType)}, key |-> {kExpr}, payload |-> {pStr}]");
                }
                var nextMb = $"_ao_mb{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, nextMb, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == {AddToBag(mbVar, addedMsgs)} IN\n{rest}";
            }

            case RequestApprovalStmt ra:
            {
                var rolesTla = RenderExpr(ra.RolesExpr, ctx);
                var hashTla = RenderExpr(ra.PayloadHashExpr, ctx);
                var nextAp = $"_ao_ap{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, nextAp, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}LET {nextAp} == {apVar} \\cup {{[actor |-> {Quote(actor.Name)}, key |-> _ao_key, role |-> _ao_r_ap, hash |-> {hashTla}] : _ao_r_ap \\in {rolesTla}}} IN\n{rest}";
            }

            case EscalateStmt:
            {
                var nextEs = $"_ao_es{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, nextEs, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}LET {nextEs} == {esVar} \\cup {{_ao_key}} IN\n{rest}";
            }

            case ScheduleTimerStmt st:
            {
                var nextMbFire = $"_ao_mb{++counter}";
                var repBool = st.EveryDuration is not null ? "TRUE" : "FALSE";
                var tickMsg = $"[src |-> {Quote(OrgStepKernel.TimerSender)}, dst |-> {Quote(actor.Name)}, type |-> {Quote(OrgStepKernel.TimerMsgType(st.TimerName))}, key |-> _ao_key, payload |-> [tick |-> 1, rep |-> {repBool}]]";
                var stripped = $"DropTicks({mbVar}, {Quote(actor.Name)}, _ao_key, {Quote(OrgStepKernel.TimerMsgType(st.TimerName))})";
                var nextMbDrop = $"_ao_mb{++counter}";
                var restFire = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, nextMbFire, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "    ");
                var restDrop = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, nextMbDrop, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "    ");
                // The ephemeral timer either stays scheduled or is lost (crash/deactivation) right away.
                return $"{indent}(\\/ (LET {nextMbFire} == {AddToBag(stripped, [tickMsg])} IN\n{restFire})\n{indent} \\/ (LET {nextMbDrop} == {stripped} IN\n{restDrop}))";
            }

            case CancelTimerStmt ctStmt:
            {
                var nextMb = $"_ao_mb{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, nextMb, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == DropTicks({mbVar}, {Quote(actor.Name)}, _ao_key, {Quote(OrgStepKernel.TimerMsgType(ctStmt.TimerName))}) IN\n{rest}";
            }

            case ScheduleReminderStmt sr:
            {
                var nextMb = $"_ao_mb{++counter}";
                var repBool = sr.EveryDuration is not null ? "TRUE" : "FALSE";
                var tickMsg = $"[src |-> {Quote(OrgStepKernel.ReminderSender)}, dst |-> {Quote(actor.Name)}, type |-> {Quote(OrgStepKernel.ReminderMsgType(sr.ReminderName))}, key |-> _ao_key, payload |-> [tick |-> 1, rep |-> {repBool}]]";
                var stripped = $"DropTicks({mbVar}, {Quote(actor.Name)}, _ao_key, {Quote(OrgStepKernel.ReminderMsgType(sr.ReminderName))})";
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, nextMb, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == {AddToBag(stripped, [tickMsg])} IN\n{rest}";
            }

            case CancelReminderStmt crStmt:
            {
                var nextMb = $"_ao_mb{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, nextMb, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == DropTicks({mbVar}, {Quote(actor.Name)}, _ao_key, {Quote(OrgStepKernel.ReminderMsgType(crStmt.ReminderName))}) IN\n{rest}";
            }

            case IfStmt ifs:
            {
                var tail = stmts.Skip(index + 1).ToList();
                var thenCombined = ifs.ThenBranch.Concat(tail).ToList();
                var elseCombined = ifs.ElseBranch.Concat(tail).ToList();
                var condTla = RenderExpr(ifs.Condition, ctx);
                var thenTla = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, thenCombined, 0,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, new Dictionary<string, string>(localAliases, StringComparer.Ordinal), roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                var elseTla = RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, elseCombined, 0,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, new Dictionary<string, string>(localAliases, StringComparer.Ordinal), roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent + "  ");
                return $"{indent}IF {condTla} THEN\n{thenTla}\n{indent}ELSE\n{elseTla}";
            }

            default:
                return RenderHandlerStmts(spec, verify, actor, handlerIdx, handlerParamName, stmts, index + 1,
                    origStVar, stVar, mbVar, apVar, esVar, suVar, pathToolCents, stateFields, localAliases, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName, decisionByName, decisionTunables,
                    idValues, hashValues, allVars, allowYield, resumeSpecs, ref counter, indent);
        }
    }

    private static List<TunableExpr> CollectDecisionTunables(DecisionDecl dec)
    {
        var list = new List<TunableExpr>();
        void Scan(Expr e)
        {
            switch (e)
            {
                case TunableExpr t: list.Add(t); break;
                case UnaryExpr u: Scan(u.Operand); break;
                case BinaryExpr b: Scan(b.Left); Scan(b.Right); break;
                case CallExpr c: foreach (var a in c.Args) Scan(a); break;
                case MemberExpr m: Scan(m.Target); break;
            }
        }
        foreach (var r in dec.Rows) { Scan(r.Condition); Scan(r.Result); }
        return list;
    }

    /// <summary>Decision body matching <see cref="ExprEvaluator.EvaluateDecision"/> for table, collect and protocol policies.</summary>
    private static string RenderDecisionBody(
        DecisionDecl d,
        ExprRenderContext ctx,
        Dictionary<string, DecisionDecl> decisionByName,
        Dictionary<string, DecisionTunableInfo> decisionTunables)
    {
        if (d.HitPolicy == "collect")
        {
            if (d.Rows.Count == 0) return "{}";
            return string.Join(" \\cup ", d.Rows.Select(r =>
            {
                var cond = RenderExpr(r.Condition, ctx);
                var res = RenderExpr(r.Result, ctx);
                var asSet = r.Result is SetLiteralExpr ? res : $"{{{res}}}";
                return $"(IF {cond} THEN {asSet} ELSE {{}})";
            }));
        }
        if (d.HitPolicy == "protocol" && d.Protocol is not null)
        {
            if (d.Protocol.ApproversDecisionName is { } innerName && decisionByName.TryGetValue(innerName, out var inner))
            {
                // The runtime evaluates the approver decision with the same named arguments and default tunables.
                var args = inner.Params.Select(p => d.Params.Any(op => op.Name == p.Name) ? SafeId(p.Name) : "\"\"")
                    .Concat(decisionTunables[inner.Name].Tunables.Select(t => ScaleFloat(t.DefaultVal).ToString(CultureInfo.InvariantCulture)));
                return $"Decision_{inner.Name}({string.Join(", ", args)})";
            }
            return "{" + string.Join(", ", d.Protocol.StaticApprovers.Select(Quote)) + "}";
        }
        return d.Rows.Count == 0 ? "\"\"" : RenderDecisionRows(d.Rows, 0, ctx);
    }

    private static string RenderDecisionRows(IReadOnlyList<DecisionRow> rows, int idx, ExprRenderContext ctx)
    {
        if (idx >= rows.Count) return "\"\"";
        var row = rows[idx];
        var res = RenderExpr(row.Result, ctx);
        if (idx == rows.Count - 1)
        {
            if (row.Condition is LiteralExpr { Value: true })
                return res;
            var lastCond = RenderExpr(row.Condition, ctx);
            return $"IF {lastCond} THEN {res} ELSE \"\"";
        }
        var cond = RenderExpr(row.Condition, ctx);
        var rest = RenderDecisionRows(rows, idx + 1, ctx);
        return $"IF {cond} THEN {res} ELSE {rest}";
    }

    private sealed record ExprRenderContext(
        HashSet<string> RoleNames,
        HashSet<string> EnumValues,
        string? StateVar = null,
        HashSet<string>? StateFields = null,
        string? KeyField = null,
        Dictionary<string, string>? LocalAliases = null,
        string? QuantifierVar = null,
        string? QuantifierAlias = null,
        bool IsGlobalInvariant = false,
        Func<string>? NextTunableParam = null);

    private static bool IsCorrelationCostIdent(Expr e)
        => e is IdentExpr id && string.Equals(id.Name, "correlation_cost", StringComparison.Ordinal);

    private static string RenderExpr(Expr e, ExprRenderContext ctx) => e switch
    {
        LiteralExpr l => RenderLiteral(l.Value),
        TunableExpr t => ctx.NextTunableParam is not null ? ctx.NextTunableParam() : ScaleFloat(t.DefaultVal).ToString(CultureInfo.InvariantCulture),
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_cost" => "correlationCostCents",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_tokens" => "correlationTokens",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "agent_steps" => "agentSteps",
        IdentExpr id => RenderIdent(id.Name, ctx),
        MemberExpr m when m.Member == "escalated" && m.Target is IdentExpr qid && qid.Name == ctx.QuantifierVar && (ctx.StateFields is null || !ctx.StateFields.Contains("escalated"))
            => "(_ao_k \\in escalated)",
        MemberExpr m => $"{RenderExpr(m.Target, ctx)}.{SafeId(m.Member)}",
        SetLiteralExpr s => "{" + string.Join(", ", s.Elements.Select(x => RenderExpr(x, ctx))) + "}",
        UnaryExpr u => u.Op == "-" ? $"(-({RenderExpr(u.Operand, ctx)}))" : $"~({RenderExpr(u.Operand, ctx)})",
        BinaryExpr b when ctx.IsGlobalInvariant && IsCorrelationCostIdent(b.Left) && b.Right is LiteralExpr rl && rl.Value is double or int or long or float
            => $"(correlationCostCents {MapOp(b.Op)} {(int)Math.Round(Convert.ToDouble(rl.Value, CultureInfo.InvariantCulture) * 100.0)})",
        BinaryExpr b when ctx.IsGlobalInvariant && IsCorrelationCostIdent(b.Right) && b.Left is LiteralExpr ll && ll.Value is double or int or long or float
            => $"({(int)Math.Round(Convert.ToDouble(ll.Value, CultureInfo.InvariantCulture) * 100.0)} {MapOp(b.Op)} correlationCostCents)",
        BinaryExpr b => $"({RenderExpr(b.Left, ctx)} {MapOp(b.Op)} {RenderExpr(b.Right, ctx)})",
        CallExpr c => RenderCall(c, ctx),
        _ => "TRUE"
    };

    private static string RenderCall(CallExpr c, ExprRenderContext ctx)
    {
        var args = c.Args.Select(a => RenderExpr(a, ctx)).ToList();
        return c.FuncName switch
        {
            "size" or "len" or "count" => $"Cardinality({string.Join(", ", args)})",
            "is_empty" => $"({args[0]} = {{}})",
            "not_empty" or "non_empty" => $"({args[0]} # {{}})",
            "min" when args.Count == 2 => $"(IF {args[0]} <= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "max" when args.Count == 2 => $"(IF {args[0]} >= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "abs" when args.Count == 1 => $"(IF {args[0]} < 0 THEN -({args[0]}) ELSE {args[0]})",
            _ => $"{SafeId(c.FuncName)}({string.Join(", ", args)})"
        };
    }

    private static string RenderIdent(string name, ExprRenderContext ctx)
    {
        if (ctx.QuantifierVar is not null && name == ctx.QuantifierVar) return ctx.QuantifierAlias ?? SafeId(name);
        if (ctx.KeyField is not null && name == ctx.KeyField) return "_ao_key";
        if (ctx.LocalAliases is not null && ctx.LocalAliases.TryGetValue(name, out var alias)) return alias;
        if (ctx.StateVar is not null && ctx.StateFields is not null && ctx.StateFields.Contains(name)) return $"{ctx.StateVar}.{SafeId(name)}";
        if (ctx.RoleNames.Contains(name) || ctx.EnumValues.Contains(name)) return Quote(name);
        return SafeId(name);
    }

    private static int ScaleFloat(double d) => (int)Math.Round(d * FloatScale);

    private static string RenderLiteral(object? value) => value switch
    {
        null => "\"\"",
        bool b => b ? "TRUE" : "FALSE",
        string s => Quote(s),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => ScaleFloat(d).ToString(CultureInfo.InvariantCulture),
        _ => Quote(value.ToString() ?? "")
    };

    private static List<Dictionary<string, string>> EnumerateTlaPayloads(
        MsgDecl mdecl,
        VerifyDecl verify,
        OrgSpec spec,
        List<string> idValues,
        List<string> hashValues)
    {
        var list = new List<Dictionary<string, string>> { new(StringComparer.Ordinal) };
        foreach (var f in mdecl.Fields)
        {
            var dom = DomainForField(mdecl, f, verify, spec, idValues, hashValues);
            var next = new List<Dictionary<string, string>>();
            foreach (var partial in list)
            {
                foreach (var v in dom)
                {
                    var copy = new Dictionary<string, string>(partial, StringComparer.Ordinal) { [f.Name] = v };
                    next.Add(copy);
                }
            }
            list = next;
        }
        return list;
    }

    private static bool IsDerivedType(string typeName) => typeName is "Int" or "Float" or "Str" or "Bool";

    /// <summary>Payload field domain; Int/Float/Str fields use the same auto-derived domains as the BFS checker.</summary>
    private static List<string> DomainForField(
        MsgDecl? msg,
        FieldDecl f,
        VerifyDecl verify,
        OrgSpec spec,
        List<string> idValues,
        List<string> hashValues)
    {
        if (msg is not null && f.TypeName is "Int" or "Float" or "Str")
            return ValueDomains.For(spec, verify).MessageFieldDomain(msg, f).Select(v => FormatBoundValueForType(v, f.TypeName)).ToList();
        if (verify.Bounds.TryGetValue(f.Name, out var exact) && exact.Count > 0)
            return exact.Select(v => FormatBoundValueForType(v, f.TypeName)).ToList();
        if (f.TypeName == "Id") return idValues;
        if (f.TypeName == "Hash") return hashValues;
        if (f.TypeName == "Bool") return ["TRUE", "FALSE"];
        if (f.TypeName == "Int") return ["1"];
        if (f.TypeName == "Float") return [ScaleFloat(1.0).ToString(CultureInfo.InvariantCulture)];
        var en = spec.Enums.FirstOrDefault(e => e.Name == f.TypeName);
        if (en is not null && en.Values.Count > 0)
            return en.Values.Select(Quote).ToList();
        return ["\"v\""];
    }

    private static List<string> DomainForToolReturn(
        string toolName,
        string opName,
        string returnType,
        VerifyDecl verify,
        OrgSpec spec,
        List<string> idValues,
        List<string> hashValues)
    {
        if (IsDerivedType(returnType))
            return ValueDomains.For(spec, verify).ToolReturnDomain(toolName, opName, returnType).Select(v => FormatBoundValueForType(v, returnType)).ToList();
        if (verify.Bounds.TryGetValue(opName, out var exact) && exact.Count > 0)
            return exact.Select(v => FormatBoundValueForType(v, returnType)).ToList();
        return DomainForField(null, new FieldDecl(opName, returnType), verify, spec, idValues, hashValues);
    }

    private static List<string> DomainForExternReturn(
        ExternFnDecl? extDecl,
        string fnName,
        string returnType,
        VerifyDecl verify,
        OrgSpec spec,
        List<string> idValues,
        List<string> hashValues)
    {
        if (IsDerivedType(returnType))
            return ValueDomains.For(spec, verify).ExternReturnDomain(extDecl, fnName).Select(v => FormatBoundValueForType(v, returnType)).ToList();
        if (verify.Bounds.TryGetValue(fnName, out var exact) && exact.Count > 0)
            return exact.Select(v => FormatBoundValueForType(v, returnType)).ToList();
        return DomainForField(null, new FieldDecl(fnName, returnType), verify, spec, idValues, hashValues);
    }

    private static List<string> ExtractSetValues(VerifyDecl verify, string key, List<string> fallback)
    {
        if (verify.Bounds.TryGetValue(key, out var vals) && vals.Count > 0)
            return vals.Select(FormatBoundValue).ToList();
        return fallback;
    }

    private static int ExtractIntBound(VerifyDecl verify, string key, int fallback)
    {
        if (verify.Bounds.TryGetValue(key, out var vals) && vals.Count > 0)
            return Convert.ToInt32(vals[0], CultureInfo.InvariantCulture);
        return fallback;
    }

    private static string FormatBoundValueForType(object v, string typeName) => v switch
    {
        bool b => b ? "TRUE" : "FALSE",
        int i => typeName == "Float" ? ScaleFloat(i).ToString(CultureInfo.InvariantCulture) : i.ToString(CultureInfo.InvariantCulture),
        long l => typeName == "Float" ? ScaleFloat(l).ToString(CultureInfo.InvariantCulture) : l.ToString(CultureInfo.InvariantCulture),
        double d => ScaleFloat(d).ToString(CultureInfo.InvariantCulture),
        string s => Quote(s),
        _ => Quote(v.ToString() ?? "")
    };

    private static string FormatBoundValue(object v) => FormatBoundValueForType(v, "");

    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var ch in s)
        {
            if (ch == '\\') sb.Append("\\\\");
            else if (ch == '"') sb.Append("\\\"");
            else if (ch == '\n') sb.Append("\\n");
            else if (ch == '\r') { }
            else if (ch == '\t') sb.Append("\\t");
            else if (ch is '\u2014' or '\u2013') sb.Append('-');
            else if (ch >= 32 && ch <= 126) sb.Append(ch);
            else sb.Append(' ');
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string MapOp(string op) => op switch
    {
        "&&" => "/\\",
        "||" => "\\/",
        "==" => "=",
        "!=" => "#",
        "implies" => "=>",
        "in" => "\\in",
        "subset_of" => "\\subseteq",
        _ => op
    };
}
