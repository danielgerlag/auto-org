using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class TlaEmitter
{
    /// <summary>
    /// One leaf of an action. An assignment supplies both the primed target and the frame exclusion.
    /// Existential choices bind local values, and each alternative closes its own frame before it is
    /// joined to its siblings. Neither choices nor sibling updates can change this branch's frame.
    /// </summary>
    internal sealed class ActionBranch(IReadOnlyList<string> variables)
    {
        private const string Parity = "stepParity";
        private sealed record Update(string Target, string Value, string? LineBreak);

        private readonly List<string> _guards = [];
        private readonly List<Update> _updates = [];

        public ActionBranch When(string condition)
        {
            _guards.Add(condition);
            return this;
        }

        public ActionBranch Assign(string target, string value, string? lineBreak = null)
        {
            if (!variables.Contains(target, StringComparer.Ordinal))
                throw new TlaEmitException($"Action updates undeclared variable '{target}'.");
            if (target == Parity || _updates.Any(u => u.Target == target))
                throw new TlaEmitException($"Action defines '{target}' more than once.");
            _updates.Add(new Update(target, value, lineBreak));
            return this;
        }

        public string Render(string indent, string newline = "\n")
        {
            var text = new StringBuilder();
            foreach (var guard in _guards)
                text.Append(indent).Append("/\\ ").Append(guard).Append(newline);
            foreach (var update in _updates)
                text.Append(indent).Append("/\\ ").Append(update.Target).Append("' = ")
                    .Append(update.Value).Append(update.LineBreak ?? newline);

            var kept = variables.Where(v => v != Parity && !_updates.Any(u => u.Target == v)).ToList();
            bool flip = variables.Contains(Parity);
            text.Append(indent);
            if (flip) text.Append("/\\ stepParity' = 1 - stepParity");
            if (kept.Count != 0)
            {
                if (flip) text.Append(' ');
                text.Append("/\\ UNCHANGED <<").AppendJoin(", ", kept).Append(">>");
            }
            else if (!flip) text.Append("/\\ TRUE");
            return text.ToString();
        }

        public string Alternative(string indent, string newline = "\n") =>
            $"({Render(indent, newline).TrimStart()})";

        public string Quantified(IReadOnlyList<string> bindings, string indent, string newline) =>
            $"(\\E {string.Join(", ", bindings)} :{newline}{Render(indent, newline)})";
    }

    private static (string Text, List<string> Steps, List<List<string>> Fairness, int Groups)
        RenderWorldActions(EmitEnv env, string pending)
    {
        var sb = new StringBuilder();
        var verify = env.Verify;
        var snowcatTyped = env.SnowcatTyped;
        var nextDisjuncts = new List<string>();
        var worldFairnessClasses = new List<List<string>>();
        sb.AppendLine(@"\* --- World External Input Steps (repeatable payloads; one counter per declaration and key) ---");
        int maxWorldPerKey = OrgModelChecker.IntBound(verify, OrgModelChecker.MaxWorldInputsPerKeyBound, OrgModelChecker.DefaultMaxWorldInputsPerKey);
        int worldInputId = 0;
        int worldGroupCount = 0;
        for (int wi = 0; wi < verify.ExternalEmits.Count; wi++)
        {
            var we = verify.ExternalEmits[wi];
            var mdecl = env.MsgByName[we.MsgType];
            var targetActor = env.ActorByName.GetValueOrDefault(we.TargetActor);

            var payloads = EnumerateTlaPayloads(env.Emission, mdecl, verify, env.Spec, env.Domains, env.FloatEnc, we.TargetActor);
            var groupIds = new Dictionary<string, int>(StringComparer.Ordinal);
            // Optional declarations still contribute every step to Next, but none to Fairness.
            var worldClass = new List<string>();
            if (!we.Optional) worldFairnessClasses.Add(worldClass);
            foreach (var pl in payloads)
            {
                var keyExpr = targetActor is not null ? RuntimeKeyExpr(targetActor, mdecl, pl) : Quote(OrgStepKernel.SingletonKey);
                // Same grouping as the BFS checker: the target actor's key, else the payload's Id fields.
                var group = targetActor is not null
                    ? keyExpr
                    : string.Join(",", mdecl.Fields.Where(f => f.TypeName == "Id").Select(f => pl[f.Name]));
                if (!groupIds.TryGetValue(group, out int groupId))
                    groupIds[group] = groupId = ++worldGroupCount;

                var stepName = $"World_{worldInputId++}_{SafeId(we.ExternalName)}_{SafeId(we.MsgType)}_Step";
                nextDisjuncts.Add(stepName);
                worldClass.Add(stepName);

                var payloadStr = mdecl.Fields.Count == 0
                    ? "[_empty |-> TRUE]"
                    : "[" + string.Join(", ", mdecl.Fields.Select(f => $"{env.Emission.PayloadId(f.Name, f.TypeName)} |-> {pl[f.Name]}")) + "]";

                // Each world input starts a new request; its id is unique per declaration group and firing.
                var worldEnvMsg = MsgEnvelope(Quote(we.ExternalName), Quote(we.TargetActor), Quote(we.MsgType), keyExpr, payloadStr, snowcatTyped,
                    env.TrackCorr ? $"{(groupId - 1) * maxWorldPerKey + 1} + worldFired[{groupId}]" : null);
                var step = new ActionBranch(env.AllVars)
                    .When($"worldFired[{groupId}] < {maxWorldPerKey}")
                    .When($"{(snowcatTyped ? "pendingCount" : pending)} < MaxMailboxes")
                    .Assign("worldFired", $"[worldFired EXCEPT ![{groupId}] = @ + 1]")
                    .Assign("mailboxes", AddToMailbox("mailboxes", snowcatTyped ? MsgChannelField(we.MsgType) : null, [worldEnvMsg], snowcatTyped));
                if (snowcatTyped) step.Assign("pendingCount", "pendingCount + 1");
                sb.AppendLine($"{stepName} ==");
                sb.AppendLine(step.Render("  ", Environment.NewLine));
                sb.AppendLine();
            }
        }
        return (sb.ToString(), nextDisjuncts, worldFairnessClasses, worldGroupCount);
    }

    private static (string Text, List<string> Fairness) RenderRoleActions(
        EmitEnv env, IReadOnlyList<(ActorDecl Actor, RoleTaskDecl Task)> assignedPairs, string pending)
    {
        var sb = new StringBuilder();
        var spec = env.Spec;
        var typed = env.SnowcatTyped;
        var roleFairness = new List<string>();
        var escalatableRoles = spec.Roles
            .Where(r => r.TimeoutAction == "escalate" && !string.IsNullOrWhiteSpace(r.EscalateTarget))
            .ToList();

        List<Dictionary<string, string>> EnumerateTlaRoleTaskResponses(RoleTaskDecl rt)
        {
            var list = new List<Dictionary<string, string>> { new(StringComparer.Ordinal) };
            foreach (var rf in rt.ResponseFields)
            {
                var dom = FormatDomain(env.Emission, Checked(() => env.Domains.RoleTaskFieldDomain(rt, rf)), rf.TypeName, $"domain of {rt.Name}.{rf.Name}", spec, env.Verify, env.FloatEnc);
                var next = new List<Dictionary<string, string>>();
                foreach (var p in list)
                {
                    foreach (var v in dom)
                    {
                        var copy = new Dictionary<string, string>(p, StringComparer.Ordinal) { [rf.Name] = v };
                        next.Add(copy);
                    }
                }
                list = next;
            }
            return list;
        }

        var remove = typed ? "_ao_BagRemoveOne(roleTasks, _ao_pa)" : "roleTasks (-) SetToBag({_ao_pa})";
        var corr = env.TrackCorr ? "_ao_pa.corr" : null;
        var nonEscalating = escalatableRoles.Count == 0 ? null
            : $"_ao_pa.role \\notin {{{string.Join(", ", escalatableRoles.Select(r => Quote(r.Name)))}}}";

        ActionBranch ForTask(ActorDecl actor, RoleTaskDecl task, bool timeout)
        {
            var branch = new ActionBranch(env.AllVars);
            if (timeout && nonEscalating is not null) branch.When(nonEscalating);
            return branch.When($"_ao_pa.actor = {Quote(actor.Name)} /\\ _ao_pa.task = {Quote(task.Name)}");
        }

        // A response or handled timeout consumes one task and queues one message. Ordinary role
        // envelopes have no agent turn fields, whereas typed messages share the channel record.
        ActionBranch Respond(ActionBranch branch, string sender, string type, string payload, string channel)
        {
            var message = typed
                ? MsgEnvelope(sender, "_ao_pa.actor", Quote(type), "_ao_pa.key", payload, typed, corr)
                : $"[src |-> {sender}, dst |-> _ao_pa.actor, type |-> {Quote(type)}, key |-> _ao_pa.key{CorrField(corr)}, payload |-> {payload}]";
            branch.When($"{(typed ? "pendingCount" : pending)} < MaxMailboxes")
                .Assign("roleTasks", remove)
                .Assign("mailboxes", AddToMailbox("mailboxes", channel, [message], typed));
            if (typed) branch.Assign("pendingCount", "pendingCount + 1");
            return branch;
        }

        void AppendResolution(string? role)
        {
            var branches = new List<ActionBranch>();
            foreach (var (actor, task) in assignedPairs)
                foreach (var response in EnumerateTlaRoleTaskResponses(task))
                    branches.Add(Respond(ForTask(actor, task, timeout: false), "_ao_pa.role", task.Name,
                        RoleTaskPayloadRecord(env.Emission, actor, task, response), RoleTaskChannelField(actor.Name, task.Name)));

            foreach (var er in escalatableRoles)
            {
                var reassigned = typed
                    ? $"_ao_BagAdd(_ao_BagRemoveOne(roleTasks, _ao_pa), _ao_BagSingle([_ao_pa EXCEPT !.role = {Quote(er.EscalateTarget!)}]))"
                    : $"(roleTasks (-) SetToBag({{_ao_pa}})) (+) SetToBag({{[_ao_pa EXCEPT !.role = {Quote(er.EscalateTarget!)}]}})";
                branches.Add(new ActionBranch(env.AllVars)
                    .When($"_ao_pa.role = {Quote(er.Name)}")
                    .Assign("roleTasks", reassigned));
            }
            foreach (var (actor, task) in assignedPairs)
            {
                var branch = ForTask(actor, task, timeout: true);
                var timeout = OrgStepKernel.RoleTaskTimeoutMsgType(task.Name);
                if (actor.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeout))
                    branches.Add(Respond(branch, Quote(OrgStepKernel.RoleTaskTimeoutSender), timeout,
                        RoleTaskTimeoutPayloadRecord(env.Emission, actor, task.Name), RoleTaskTimeoutChannelField(actor.Name, task.Name)));
                else
                    branches.Add(branch.Assign("roleTasks", remove).Assign("escalated", "escalated \\cup {_ao_pa.key}"));
            }

            sb.AppendLine("  \\E _ao_pa \\in DOMAIN roleTasks :");
            if (role is not null) sb.AppendLine($"    /\\ _ao_pa.role = {Quote(role)}");
            sb.AppendLine("    /\\ (\\/ " + string.Join("\n        \\/ ", branches.Select(b => b.Alternative("            "))) + ")");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Role Task Response & SLA Timeout/Escalation Steps ---");
        sb.AppendLine("Role_Task_Step ==");
        AppendResolution(null);
        // Fairness class role(R): resolve some pending role task currently assigned to R.
        foreach (var r in spec.Roles)
        {
            var opName = $"Role_Task_Role_{SafeId(r.Name)}";
            sb.AppendLine($"{opName} ==");
            AppendResolution(r.Name);
            roleFairness.Add(opName);
        }
        return (sb.ToString(), roleFairness);
    }

    private static (string Text, List<string> Steps) RenderAgentActions(EmitEnv env, int maxAgentSteps)
    {
        var sb = new StringBuilder();
        var steps = new List<string>();
        var spec = env.Spec;
        var verify = env.Verify;
        var emission = env.Emission;
        bool snowcatTyped = env.SnowcatTyped;
        sb.AppendLine(@"\* --- Demonic Nondeterministic Agent Abstractions ---");
        int agentStepCostCents = verify.Bounds.TryGetValue("AgentStepCostUsd", out var acv) && acv.Count > 0
            ? ToCents(Convert.ToDouble(acv[0], CultureInfo.InvariantCulture), "AgentStepCostUsd")
            : 25;
        int agentStepTokens = verify.Bounds.TryGetValue("AgentStepTokens", out var atv) && atv.Count > 0
            ? Convert.ToInt32(atv[0], CultureInfo.InvariantCulture)
            : 1000;

        // Agents imply per-correlation tallies: an activation's steps, cost and budgets are its own request's.
        const string agentCorr = "_ao_msg.corr";
        string agentStepsOf = Spent("agentSteps", agentCorr);
        // Budgets in declaration order: the first one the next step would exceed applies its own action.
        var budgetChecks = new List<(string Ok, bool Escalates)>();
        foreach (var b in spec.Budgets)
        {
            var guards = new List<string>();
            if (b.MaxUsdPerCorrelation is double mu)
                guards.Add($"{Spent("correlationCostCents", agentCorr)} + {agentStepCostCents} <= {ToCents(mu, "max_usd_per_correlation")}");
            if (b.MaxTokensPerCorrelation is int mt)
                guards.Add($"{Spent("correlationTokens", agentCorr)} + {agentStepTokens} <= {mt}");
            if (guards.Count == 0) continue;
            bool escalates = string.Equals(b.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && b.EscalateRole is not null;
            budgetChecks.Add(("(" + string.Join(" /\\ ", guards) + ")", escalates));
        }
        string budgetOkExpr = budgetChecks.Count > 0 ? string.Join(" /\\ ", budgetChecks.Select(c => c.Ok)) : "TRUE";

        // Keep the original LF separators inside the three-line spend update on every platform.
        void ChargeAgentStep(ActionBranch step, string extraCents) =>
            step.Assign("agentSteps", $"_ao_Add(agentSteps, {agentCorr}, 1)", "\n")
                .Assign("correlationCostCents", $"_ao_Add(correlationCostCents, {agentCorr}, {agentStepCostCents}{extraCents})", "\n")
                .Assign("correlationTokens", $"_ao_Add(correlationTokens, {agentCorr}, {agentStepTokens})");

        string agentEscKey = AgentEscalationKeyExpr(emission, env.MsgByName.Values);

        foreach (var ag in spec.Agents)
        {
            var stepName = $"Agent_{IdPart(ag.Name)}_Step";
            steps.Add(stepName);

            bool pinKeys = !(verify.Bounds.TryGetValue(OrgModelChecker.AgentKeyPinningBound, out var pk) && pk.Count > 0 && !ExprEvaluator.ToBool(pk[0]));
            var spendSet = $"Agent_{IdPart(ag.Name)}_Spends";
            List<OrgModelChecker.AgentSpend> spends;
            try { spends = maxAgentSteps > 0 ? OrgModelChecker.AgentToolSpends(ag, spec, OrgModelChecker.IntBound(verify, "MaxStates", int.MaxValue)) : []; }
            catch (OrgModelChecker.ExpansionException ex) { throw new TlaEmitException(ex.Message); }
            bool priced = spends.Count > 1;
            if (priced)
            {
                var choices = spends.Select(s => $"[cents |-> {ToCents(s.Usd, $"tool spend of agent {ag.Name}")}, calls |-> {s.Calls}]");
                sb.AppendLine($"{spendSet} == {{{string.Join(", ", choices)}}}");
            }
            // A paid escalation (the activation never emitted) may follow up to `turns` priced tool calls.
            var escSpendSet = $"Agent_{IdPart(ag.Name)}_EscalationSpends";
            List<OrgModelChecker.AgentSpend> escSpends;
            try { escSpends = OrgModelChecker.AgentToolSpends(ag, spec, OrgModelChecker.IntBound(verify, "MaxStates", int.MaxValue), ag.MaxTurns).Where(s => s.Calls <= Math.Max(ag.MaxTurns, 0)).ToList(); }
            catch (OrgModelChecker.ExpansionException ex) { throw new TlaEmitException(ex.Message); }
            bool escalationPriced = escSpends.Count > 1 || escSpends.Any(s => s.Usd != 0);
            if (escalationPriced)
            {
                var choices = escSpends.Select(s => $"[cents |-> {ToCents(s.Usd, $"tool spend of agent {ag.Name}")}]").Distinct();
                sb.AppendLine($"{escSpendSet} == {{{string.Join(", ", choices)}}}");
            }
            int maxEmits = OrgModelChecker.IntBound(verify, OrgModelChecker.MaxAgentEmitsPerActivationBound, OrgModelChecker.DefaultMaxAgentEmitsPerActivation);

            string RenderAgentBody(MsgDecl? inMsg, string indent)
            {
                string? inCh = inMsg is not null ? MsgChannelField(inMsg.Name) : null;
                string mbDom = inCh is not null ? $"mailboxes.{inCh}" : "mailboxes";
                string consumedMsg = RemoveFromMailbox("mailboxes", inCh, "_ao_msg", snowcatTyped);
                string escKey;
                if (inMsg is null)
                {
                    escKey = agentEscKey;
                }
                else if (OrgStepKernel.CorrelationKeyField(inMsg) is { } cf)
                {
                    var inField = inMsg.Fields.FirstOrDefault(f => f.Name == cf);
                    var ft = inField is not null ? TypeOfDecl(inField.TypeName) : VType.Str;
                    var access = $"_ao_msg.payload.{emission.PayloadId(cf, ft)}";
                    escKey = ft.Kind == VKind.Str
                        ? $"(IF {access} \\notin {{\"\", {NullValue}}} THEN {access} ELSE {Quote(OrgStepKernel.GlobalCorrelationKey)})"
                        : ToStr(access, ft, $"correlation key of {inMsg.Name}");
                }
                else
                {
                    escKey = Quote(OrgStepKernel.GlobalCorrelationKey);
                }

                const string pcConsume = "(IF _ao_msg.turn = 0 THEN 1 ELSE 0)";
                var escalated = $"escalated \\cup {{{escKey}}}";
                var nl = Environment.NewLine;
                var armIndent = indent + "          ";
                var nestedIndent = indent + "                  ";

                ActionBranch Consume(ActionBranch branch)
                {
                    branch.Assign("mailboxes", consumedMsg);
                    if (snowcatTyped) branch.Assign("pendingCount", $"pendingCount - {pcConsume}");
                    return branch;
                }

                ActionBranch Escalate() => Consume(new ActionBranch(env.AllVars).Assign("escalated", escalated));

                // Each disjunct closes its own frame, including those inside the normal step below.
                var alternatives = new List<string>
                {
                    Escalate().When($"{agentStepsOf} >= MaxAgentSteps").Alternative(armIndent, nl)
                };
                for (int bi = 0; bi < budgetChecks.Count; bi++)
                {
                    var exceeded = string.Concat(budgetChecks.Take(bi).Select(c => $" /\\ {c.Ok}")) + $" /\\ ~{budgetChecks[bi].Ok}";
                    var denied = Consume(new ActionBranch(env.AllVars).When($"{agentStepsOf} < MaxAgentSteps{exceeded}"));
                    if (budgetChecks[bi].Escalates) denied.Assign("escalated", escalated);
                    alternatives.Add(denied.Alternative(armIndent, nl));
                }

                // Both emits and priced calls consume the same activation's turn budget.
                string turnExpr = snowcatTyped
                    ? "_ao_msg.turn"
                    : "(IF \"_ao_turn\" \\in DOMAIN _ao_msg.payload THEN _ao_msg.payload[\"_ao_turn\"] ELSE 0)";

                // Disjunct 3: Normal demonic agent step within step & budget caps. Escalating is a paid model call when
                // the activation never emitted (it may also have spent its turns on priced tools first); after an
                // emit it only ends the activation.
                var paid = Escalate();
                ChargeAgentStep(paid, escalationPriced ? " + _ao_ec.cents" : "");
                var choices = new List<string>
                {
                    $"(/\\ {turnExpr} = 0{nl}" +
                    (escalationPriced ? $"{nestedIndent}/\\ \\E _ao_ec \\in {escSpendSet} :{nl}" : "") +
                    paid.Render(escalationPriced ? nestedIndent + "     " : nestedIndent, nl) + ")",
                    Escalate().When($"{turnExpr} > 0").Alternative(nestedIndent, nl)
                };
                string turnsUsed = priced ? $"{turnExpr} + _ao_msg.toolCalls + _ao_tc.calls + 1" : $"{turnExpr} + 1";
                string updateCalls = priced ? ", !.toolCalls = @ + _ao_tc.calls" : "";
                string continued = snowcatTyped
                    ? $"[_ao_msg EXCEPT !.turn = @ + 1{updateCalls}]"
                    : $"[_ao_msg EXCEPT !.payload = (\"_ao_turn\" :> {turnExpr} + 1) @@ _ao_msg.payload{updateCalls}]";

                foreach (var route in ag.Emits)
                {
                    var mdecl = env.MsgByName[route.MsgType];
                    foreach (var tgt in route.Targets)
                    {
                        // Same choices as the BFS checker: optional priced tool spend, and whether the activation keeps going
                        // after this emit (`_ao_cont`, only while another agent step remains).
                        var quantifiers = new List<string>();
                        if (priced) quantifiers.Add($"_ao_tc \\in {spendSet}");
                        quantifiers.Add("_ao_cont \\in BOOLEAN");
                        string remaining = snowcatTyped
                            ? $"(IF _ao_cont THEN [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({continued}))] ELSE {consumedMsg})"
                            : $"(IF _ao_cont THEN {AddToBag(consumedMsg, [continued])} ELSE {consumedMsg})";
                        string mailboxUpdate;

                        if (tgt == "External")
                        {
                            mailboxUpdate = remaining;
                        }
                        else
                        {
                            var tgtActor = env.ActorByName.GetValueOrDefault(tgt);
                            var fieldExprs = new List<(string Name, string Expr)>();
                            foreach (var f in mdecl.Fields)
                            {
                                var dom = DomainForField(emission, mdecl, f, verify, spec, env.Domains, env.FloatEnc, tgt);
                                var sid = emission.PayloadId(f.Name, VType.Str);
                                var qv = $"_ao_v_{SafeId(f.Name)}";
                                if (f.TypeName == "Id" && pinKeys)
                                {
                                    if (!snowcatTyped)
                                    {
                                        // The BFS checker pins the raw inbound value; a number in an Id slot would mix types in TLC.
                                        if (PossibleInboundMsgTypes(spec, verify, ag.Name).Select(m => (m, fd: m.Fields.FirstOrDefault(x => x.Name == f.Name)))
                                                .FirstOrDefault(p => p.fd is not null && TypeOfDecl(p.fd.TypeName).Kind != VKind.Str) is { fd: { } badField } bad)
                                            throw new TlaEmitException(
                                                $"agent '{ag.Name}' pins outbound Id field '{mdecl.Name}.{f.Name}' from non-string inbound field '{bad.m.Name}.{badField.Name}' ({badField.TypeName}); TLA+ cannot represent it exactly; use the BFS checker");
                                        // Correlation-key pinning: a same-named inbound field fixes the value; otherwise it is free.
                                        quantifiers.Add($"{qv} \\in (IF \"{sid}\" \\in DOMAIN _ao_msg.payload /\\ _ao_msg.payload.{sid} \\notin {{\"\", {NullValue}}} THEN {{_ao_msg.payload.{sid}}} ELSE {{{string.Join(", ", dom)}}})");
                                        fieldExprs.Add((f.Name, qv));
                                    }
                                    else if (inMsg?.Fields.FirstOrDefault(x => x.Name == f.Name) is { } inField)
                                    {
                                        var inType = TypeOfDecl(inField.TypeName);
                                        if (inType.Kind == VKind.Str)
                                        {
                                            quantifiers.Add($"{qv} \\in (IF _ao_msg.payload.{sid} \\notin {{\"\", {NullValue}}} THEN {{_ao_msg.payload.{sid}}} ELSE {{{string.Join(", ", dom)}}})");
                                            fieldExprs.Add((f.Name, qv));
                                        }
                                        else
                                        {
                                            throw new TlaEmitException(
                                                $"agent '{ag.Name}' pins outbound Id field '{mdecl.Name}.{f.Name}' from non-string inbound field '{inMsg.Name}.{inField.Name}' ({inField.TypeName}); the Snowcat-typed TLA+ backend only supports string/Id correlation-key pinning.");
                                        }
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
                                ? RuntimeKeyExpr(tgtActor, mdecl, fieldExprs.ToDictionary(fe => fe.Name, fe => fe.Expr, StringComparer.Ordinal))
                                : Quote(OrgStepKernel.SingletonKey);
                            var pStr = fieldExprs.Count == 0 ? "[_empty |-> TRUE]" : "[" + string.Join(", ", fieldExprs.Select(fe => $"{emission.PayloadId(fe.Name, mdecl.Fields.First(x => x.Name == fe.Name).TypeName)} |-> {fe.Expr}")) + "]";
                            var newMsg = MsgEnvelope(Quote(ag.Name), Quote(tgt), Quote(route.MsgType), keyExpr, pStr, snowcatTyped, agentCorr);
                            if (snowcatTyped)
                            {
                                var outCh = MsgChannelField(route.MsgType);
                                mailboxUpdate = outCh == inCh
                                    ? $"(IF _ao_cont THEN [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({continued})), _ao_BagSingle({newMsg}))] ELSE [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({newMsg}))])"
                                    : $"(IF _ao_cont THEN [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({continued})), !.{outCh} = _ao_BagAdd(@, _ao_BagSingle({newMsg}))] ELSE [mailboxes EXCEPT !.{inCh} = _ao_BagRemoveOne(@, _ao_msg), !.{outCh} = _ao_BagAdd(@, _ao_BagSingle({newMsg}))])";
                            }
                            else
                            {
                                mailboxUpdate = AddToBag(remaining, [newMsg]);
                            }
                        }

                        var emit = new ActionBranch(env.AllVars)
                            .When($"{turnsUsed} <= {ag.MaxTurns}")
                            .When($"(_ao_cont => ({agentStepsOf} + 1 < MaxAgentSteps /\\ {turnExpr} + 1 < {maxEmits} /\\ {turnsUsed} < {ag.MaxTurns}))");
                        ChargeAgentStep(emit, priced ? " + _ao_tc.cents" : "");
                        emit.Assign("mailboxes", mailboxUpdate);
                        if (snowcatTyped)
                            emit.Assign("pendingCount", $"pendingCount - {pcConsume}{(tgt == "External" ? "" : " + 1")}");
                        choices.Add(emit.Quantified(quantifiers, indent + "                    ", nl));
                    }
                }
                var budgetGuard = budgetChecks.Count > 0 ? $" /\\ {budgetOkExpr}" : "";
                alternatives.Add($"(/\\ {agentStepsOf} < MaxAgentSteps{budgetGuard}{nl}" +
                    $"{armIndent}/\\ (\\/ " + string.Join($"{nl}{indent}              \\/ ", choices) + $"{nl}{indent}             ))");
                return $"{indent}\\E _ao_msg \\in DOMAIN {mbDom} :{nl}" +
                    $"{indent}  /\\ _ao_msg.dst = {Quote(ag.Name)}{nl}" +
                    $"{indent}  /\\ (\\/ " + string.Join($"{nl}{indent}      \\/ ", alternatives) + ")";
            }

            sb.AppendLine($"{stepName} ==");
            if (!snowcatTyped)
            {
                sb.AppendLine(RenderAgentBody(null, "  "));
            }
            else
            {
                var inboundMsgs = PossibleInboundMsgTypes(spec, verify, ag.Name);
                if (inboundMsgs.Count == 0)
                    sb.AppendLine("  FALSE");
                else if (inboundMsgs.Count == 1)
                    sb.AppendLine(RenderAgentBody(inboundMsgs[0], "  "));
                else
                    sb.AppendLine("  \\/ " + string.Join("\n  \\/ ", inboundMsgs.Select(m => "(\n" + RenderAgentBody(m, "      ") + "\n     )")));
            }
            sb.AppendLine();
        }
        return (sb.ToString(), steps);
    }
}
