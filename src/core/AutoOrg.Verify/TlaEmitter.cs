using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Compiles any `.aorg` specification + `verify` block into a complete, TLC-runnable TLA+ module and `.cfg` file.
/// Translates `decision` tables (as exact first-match IF/ELSE chains), `judge` equivalence cells,
/// keyed &amp; singleton `actor` handlers (via continuation-passing `LET` state threading),
/// demonic nondeterministic `agent` transitions, `world_emit` inputs, human `role` approvals/timeouts,
/// safety invariants, and temporal liveness properties.
/// </summary>
public static class TlaEmitter
{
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

        int maxAgentSteps = ExtractIntBound(verify, "MaxAgentSteps", 3);
        int maxMailboxes = ExtractIntBound(verify, "MaxMailboxes", 5);
        var idValues = ExtractSetValues(verify, "Id", ["\"K1\""]);
        var hashValues = ExtractSetValues(verify, "Hash", ["\"H1\"", "\"H2\""]);

        sb.AppendLine($"---- MODULE {spec.Name}_{verify.Name} ----");
        sb.AppendLine("EXTENDS Integers, Sequences, FiniteSets, TLC");
        sb.AppendLine();

        sb.AppendLine($"Ids == {{{string.Join(", ", idValues)}}}");
        sb.AppendLine($"Hashes == {{{string.Join(", ", hashValues)}}}");
        sb.AppendLine($"MaxAgentSteps == {maxAgentSteps}");
        sb.AppendLine($"MaxMailboxes == {maxMailboxes}");
        sb.AppendLine();

        var vars = new List<string> { "mailboxes", "approvals", "escalated", "worldFired", "agentSteps", "correlationCostCents", "correlationTokens" };
        foreach (var a in spec.Actors)
            vars.Add($"actor_{a.Name}");

        sb.AppendLine("VARIABLES " + string.Join(", ", vars));
        sb.AppendLine("vars == <<" + string.Join(", ", vars) + ">>");
        sb.AppendLine();

        sb.AppendLine(@"\* --- Pure Deterministic Decision Operators (probabilities scaled 0..100) ---");
        foreach (var d in spec.Decisions)
        {
            var ps = string.Join(", ", d.Params.Select(p => p.Name));
            var ctx = new ExprRenderContext(roleNames, enumValues, ScaleProbabilities: true);
            sb.AppendLine($"Decision_{d.Name}({ps}) ==");
            sb.AppendLine(d.Rows.Count == 0 ? "  \"Default\"" : "  " + RenderDecisionRows(d.Rows, 0, ctx));
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Neural Judge Equivalence-Interval Abstractions ---");
        foreach (var j in spec.Judges)
        {
            sb.AppendLine($"Judge_{j.Name}_Cells ==");
            var fields = new List<string> { "status: {\"Ok\"}" };
            foreach (var q in j.Questions)
            {
                fields.Add(q switch
                {
                    NoulQuestion nq => $"{nq.Name}: {{10, 90}}",
                    ChoiceQuestion cq => $"{cq.Name}: [value: {{{string.Join(", ", cq.Options.Keys.Select(Quote))}}}, confidence: {{30, 90}}]",
                    ScoreQuestion sq => $"{sq.Name}: 0..{Math.Max(0, sq.Levels.Count - 1)}",
                    _ => $"{q.Name}: BOOLEAN"
                });
            }
            sb.AppendLine("  [" + string.Join(", ", fields) + "]");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Initial Actor States ---");
        foreach (var a in spec.Actors)
        {
            var keyDom = a.KeyBy is not null ? "Ids" : "{\"singleton\"}";
            sb.AppendLine($"Keys_{a.Name} == {keyDom}");
            var fields = a.StateFields.Count > 0
                ? string.Join(", ", a.StateFields.Select(sf => $"{sf.Name} |-> {RenderExpr(sf.DefaultValue, new ExprRenderContext(roleNames, enumValues))}"))
                : "_dummy |-> TRUE";
            sb.AppendLine($"InitState_{a.Name} == [{fields}]");
        }
        sb.AppendLine();

        var nextDisjuncts = new List<string>();
        sb.AppendLine(@"\* --- World External Input Steps ---");
        for (int wi = 0; wi < verify.ExternalEmits.Count; wi++)
        {
            var we = verify.ExternalEmits[wi];
            var stepName = $"World_{wi}_{we.ExternalName}_{we.MsgType}_Step";
            nextDisjuncts.Add(stepName);

            var mdecl = msgByName[we.MsgType];
            var targetActor = actorByName.GetValueOrDefault(we.TargetActor);
            var keyField = targetActor?.KeyBy?.Name;

            var quantifiers = new List<string>();
            var payloadParts = new List<string>();
            foreach (var f in mdecl.Fields)
            {
                var dom = DomainForField(f, verify, spec, idValues, hashValues);
                if (dom.Count == 1)
                {
                    payloadParts.Add($"{f.Name} |-> {dom[0]}");
                }
                else
                {
                    quantifiers.Add($"{f.Name} \\in {{{string.Join(", ", dom)}}}");
                    payloadParts.Add($"{f.Name} |-> {f.Name}");
                }
            }

            var keyExpr = keyField is not null
                ? (mdecl.Fields.Any(f => f.Name == keyField)
                    ? (DomainForField(mdecl.Fields.First(f => f.Name == keyField), verify, spec, idValues, hashValues).Count == 1
                        ? DomainForField(mdecl.Fields.First(f => f.Name == keyField), verify, spec, idValues, hashValues)[0]
                        : keyField)
                    : idValues[0])
                : "\"singleton\"";

            sb.AppendLine($"{stepName} ==");
            sb.AppendLine($"  /\\ {wi} \\notin worldFired");
            sb.AppendLine("  /\\ Cardinality(mailboxes) < MaxMailboxes");
            if (quantifiers.Count > 0)
                sb.AppendLine("  /\\ \\E " + string.Join(", ", quantifiers) + " :");
            var indent = quantifiers.Count > 0 ? "       " : "  ";
            sb.AppendLine($"{indent}/\\ worldFired' = worldFired \\cup {{{wi}}}");
            sb.AppendLine($"{indent}/\\ mailboxes' = mailboxes \\cup {{[src |-> {Quote(we.ExternalName)}, dst |-> {Quote(we.TargetActor)}, type |-> {Quote(we.MsgType)}, key |-> {keyExpr}, payload |-> [{string.Join(", ", payloadParts)}]]}}");
            sb.AppendLine($"{indent}/\\ UNCHANGED <<approvals, escalated, agentSteps, correlationCostCents, correlationTokens{FormatActorVarsSuffix(spec)}>>");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Deterministic Actor Handler Steps ---");
        foreach (var a in spec.Actors)
        {
            for (int hi = 0; hi < a.Handlers.Count; hi++)
            {
                var h = a.Handlers[hi];
                var safeMsgId = string.Concat(h.MsgType.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));
                var stepName = $"Actor_{a.Name}_H{hi}_{safeMsgId}_Step";
                nextDisjuncts.Add(stepName);

                var sourcesSet = "{" + string.Join(", ", h.AllowedSources.Select(Quote)) + "}";
                var otherActorVars = spec.Actors.Where(x => x.Name != a.Name).Select(x => $"actor_{x.Name}").ToList();
                var unchOther = otherActorVars.Count > 0 ? ", " + string.Join(", ", otherActorVars) : "";

                sb.AppendLine($"{stepName} ==");
                sb.AppendLine("  \\E msg \\in mailboxes :");
                sb.AppendLine($"    /\\ msg.dst = {Quote(a.Name)}");
                sb.AppendLine($"    /\\ msg.type = {Quote(h.MsgType)}");
                sb.AppendLine($"    /\\ msg.src \\in {sourcesSet}");
                sb.AppendLine($"    /\\ msg.key \\in Keys_{a.Name}");
                sb.AppendLine($"    /\\ LET key == msg.key");
                sb.AppendLine($"           {h.ParamName} == msg.payload");
                sb.AppendLine($"           st0 == actor_{a.Name}[key]");
                sb.AppendLine($"           mb0 == mailboxes \\ {{msg}}");
                sb.AppendLine($"           ap0 == approvals");
                sb.AppendLine($"           es0 == escalated IN");

                var stateFieldSet = a.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var localVars = new HashSet<string>(StringComparer.Ordinal) { h.ParamName };
                int counter = 0;
                var bodyTla = RenderHandlerStmts(
                    spec, verify, a, h.Body, 0,
                    "st0", "mb0", "ap0", "es0",
                    stateFieldSet, localVars, roleNames, enumValues,
                    msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent: "       ");
                sb.AppendLine(bodyTla);
                sb.AppendLine();
            }
        }

        sb.AppendLine(@"\* --- Demonic Nondeterministic Agent Abstractions ---");
        foreach (var ag in spec.Agents)
        {
            var stepName = $"Agent_{ag.Name}_Step";
            nextDisjuncts.Add(stepName);

            sb.AppendLine($"{stepName} ==");
            sb.AppendLine("  /\\ agentSteps < MaxAgentSteps");
            sb.AppendLine("  /\\ \\E msg \\in mailboxes :");
            sb.AppendLine($"       /\\ msg.dst = {Quote(ag.Name)}");
            sb.AppendLine("       /\\ agentSteps' = agentSteps + 1");
            sb.AppendLine("       /\\ correlationCostCents' = correlationCostCents + 25");
            sb.AppendLine("       /\\ correlationTokens' = correlationTokens + 1000");
            sb.AppendLine("       /\\ (\\/ (escalated' = escalated \\cup {msg.key}");
            sb.AppendLine("                /\\ mailboxes' = mailboxes \\ {msg}");
            sb.AppendLine($"                /\\ UNCHANGED <<approvals, worldFired{FormatActorVarsSuffix(spec)}>>)");

            foreach (var route in ag.Emits)
            {
                var mdecl = msgByName[route.MsgType];
                foreach (var tgt in route.Targets)
                {
                    if (tgt == "External")
                    {
                        sb.AppendLine("           \\/ (mailboxes' = mailboxes \\ {msg}");
                        sb.AppendLine($"                /\\ UNCHANGED <<approvals, escalated, worldFired{FormatActorVarsSuffix(spec)}>>)");
                        continue;
                    }

                    var tgtActor = actorByName.GetValueOrDefault(tgt);
                    var keyField = tgtActor?.KeyBy?.Name;
                    var quantifiers = new List<string>();
                    var payloadParts = new List<string>();
                    foreach (var f in mdecl.Fields)
                    {
                        var dom = DomainForField(f, verify, spec, idValues, hashValues);
                        if (f.TypeName == "Id")
                        {
                            payloadParts.Add($"{f.Name} |-> msg.key");
                        }
                        else if (dom.Count == 1)
                        {
                            payloadParts.Add($"{f.Name} |-> {dom[0]}");
                        }
                        else
                        {
                            var qv = $"v_{f.Name}";
                            quantifiers.Add($"{qv} \\in {{{string.Join(", ", dom)}}}");
                            payloadParts.Add($"{f.Name} |-> {qv}");
                        }
                    }

                    var keyExpr = keyField is not null ? "msg.key" : "\"singleton\"";
                    var newMsg = $"[src |-> {Quote(ag.Name)}, dst |-> {Quote(tgt)}, type |-> {Quote(route.MsgType)}, key |-> {keyExpr}, payload |-> [{string.Join(", ", payloadParts)}]]";
                    if (quantifiers.Count > 0)
                    {
                        sb.AppendLine($"           \\/ (\\E {string.Join(", ", quantifiers)} :");
                        sb.AppendLine($"                 /\\ mailboxes' = (mailboxes \\ {{msg}}) \\cup {{{newMsg}}}");
                        sb.AppendLine($"                 /\\ UNCHANGED <<approvals, escalated, worldFired{FormatActorVarsSuffix(spec)}>>)");
                    }
                    else
                    {
                        sb.AppendLine($"           \\/ (/\\ mailboxes' = (mailboxes \\ {{msg}}) \\cup {{{newMsg}}}");
                        sb.AppendLine($"                /\\ UNCHANGED <<approvals, escalated, worldFired{FormatActorVarsSuffix(spec)}>>)");
                    }
                }
            }
            sb.AppendLine("          )");
            sb.AppendLine();
        }

        if (msgByName.TryGetValue("ApprovalGranted", out var agMsg))
        {
            nextDisjuncts.Add("Human_Approval_Step");
            var payloadParts = new List<string>();
            foreach (var f in agMsg.Fields)
            {
                if (f.TypeName == "Id") payloadParts.Add($"{f.Name} |-> pa.key");
                else if (f.Name == "role") payloadParts.Add($"{f.Name} |-> pa.role");
                else if (f.Name == "payload_hash" || f.TypeName == "Hash") payloadParts.Add($"{f.Name} |-> pa.hash");
                else payloadParts.Add($"{f.Name} |-> \"ok\"");
            }
            sb.AppendLine(@"\* --- Human Role Approval & Timeout Steps ---");
            sb.AppendLine("Human_Approval_Step ==");
            sb.AppendLine("  \\E pa \\in approvals :");
            sb.AppendLine("    /\\ approvals' = approvals \\ {pa}");
            sb.AppendLine($"    /\\ (\\/ (/\\ mailboxes' = mailboxes \\cup {{[src |-> pa.role, dst |-> pa.actor, type |-> \"ApprovalGranted\", key |-> pa.key, payload |-> [{string.Join(", ", payloadParts)}]]}}");
            sb.AppendLine($"            /\\ UNCHANGED <<escalated, worldFired, agentSteps, correlationCostCents, correlationTokens{FormatActorVarsSuffix(spec)}>>)");
            sb.AppendLine("        \\/ (/\\ escalated' = escalated \\cup {pa.key}");
            sb.AppendLine($"            /\\ UNCHANGED <<mailboxes, worldFired, agentSteps, correlationCostCents, correlationTokens{FormatActorVarsSuffix(spec)}>>))");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Specification (Init / Next / Fairness) ---");
        sb.AppendLine("Init ==");
        sb.AppendLine("  /\\ mailboxes = {}");
        sb.AppendLine("  /\\ approvals = {}");
        sb.AppendLine("  /\\ escalated = {}");
        sb.AppendLine("  /\\ worldFired = {}");
        sb.AppendLine("  /\\ agentSteps = 0");
        sb.AppendLine("  /\\ correlationCostCents = 0");
        sb.AppendLine("  /\\ correlationTokens = 0");
        foreach (var a in spec.Actors)
            sb.AppendLine($"  /\\ actor_{a.Name} = [k \\in Keys_{a.Name} |-> InitState_{a.Name}]");
        sb.AppendLine();

        sb.AppendLine("Next ==");
        sb.AppendLine(nextDisjuncts.Count > 0 ? "  \\/ " + string.Join("\n  \\/ ", nextDisjuncts) : "  UNCHANGED vars");
        sb.AppendLine();
        sb.AppendLine("Spec == Init /\\ [][Next]_vars /\\ WF_vars(Next)");
        sb.AppendLine();

        sb.AppendLine(@"\* --- Safety Invariants & Temporal Properties ---");
        foreach (var inv in verify.Invariants)
        {
            sb.AppendLine($"Inv_{inv.Name} ==");
            if (string.Equals(inv.TargetCollection, "__global__", StringComparison.Ordinal))
            {
                var gCtx = new ExprRenderContext(roleNames, enumValues, ScaleProbabilities: false, IsGlobalInvariant: true);
                sb.AppendLine($"  {RenderExpr(inv.Predicate, gCtx)}");
            }
            else
            {
                var tgtFields = actorByName.GetValueOrDefault(inv.TargetCollection)?.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var invCtx = new ExprRenderContext(roleNames, enumValues, ScaleProbabilities: false, QuantifierVar: inv.QuantifierVar, StateFields: tgtFields);
                sb.AppendLine($"  \\A k \\in Keys_{inv.TargetCollection} :");
                sb.AppendLine($"    LET {inv.QuantifierVar} == actor_{inv.TargetCollection}[k] IN {RenderExpr(inv.Predicate, invCtx)}");
            }
            sb.AppendLine();
        }

        foreach (var tmp in verify.Temporals)
        {
            sb.AppendLine($"Prop_{tmp.Name} ==");
            if (string.Equals(tmp.TargetCollection, "__global__", StringComparison.Ordinal))
            {
                var gCtx = new ExprRenderContext(roleNames, enumValues, ScaleProbabilities: false, IsGlobalInvariant: true);
                sb.AppendLine($"  <>({RenderExpr(tmp.Predicate, gCtx)})");
            }
            else
            {
                var tgtFields = actorByName.GetValueOrDefault(tmp.TargetCollection)?.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var tmpCtx = new ExprRenderContext(roleNames, enumValues, ScaleProbabilities: false, QuantifierVar: tmp.QuantifierVar, StateFields: tgtFields);
                sb.AppendLine($"  <>(\\A k \\in Keys_{tmp.TargetCollection} :");
                sb.AppendLine($"      LET {tmp.QuantifierVar} == actor_{tmp.TargetCollection}[k] IN {RenderExpr(tmp.Predicate, tmpCtx)})");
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
        foreach (var inv in verify.Invariants)
            sb.AppendLine($"INVARIANT Inv_{inv.Name}");
        foreach (var tmp in verify.Temporals)
            sb.AppendLine($"PROPERTY Prop_{tmp.Name}");
        return sb.ToString();
    }

    private static string RenderHandlerStmts(
        OrgSpec spec,
        VerifyDecl verify,
        ActorDecl actor,
        IReadOnlyList<ActorStmt> stmts,
        int index,
        string stVar,
        string mbVar,
        string apVar,
        string esVar,
        HashSet<string> stateFields,
        HashSet<string> localVars,
        HashSet<string> roleNames,
        HashSet<string> enumValues,
        Dictionary<string, MsgDecl> msgByName,
        Dictionary<string, ActorDecl> actorByName,
        Dictionary<string, JudgeDecl> judgeByName,
        Dictionary<string, ToolDecl> toolByName,
        Dictionary<string, ExternFnDecl> externByName,
        List<string> idValues,
        List<string> hashValues,
        string unchOther,
        ref int counter,
        string indent)
    {
        var ctx = new ExprRenderContext(roleNames, enumValues, StateVar: stVar, StateFields: stateFields, KeyField: actor.KeyBy?.Name, LocalVars: localVars);

        if (index >= stmts.Count)
        {
            int toolCents = stmts.OfType<LetCallStmt>()
                .Sum(lc => (int)Math.Round((toolByName.GetValueOrDefault(lc.ToolName)?.CostUsd ?? 0.0) * 100.0));
            return $"{indent}/\\ actor_{actor.Name}' = [actor_{actor.Name} EXCEPT ![key] = {stVar}]\n"
                 + $"{indent}/\\ mailboxes' = {mbVar}\n"
                 + $"{indent}/\\ approvals' = {apVar}\n"
                 + $"{indent}/\\ escalated' = {esVar}\n"
                 + (toolCents > 0
                    ? $"{indent}/\\ correlationCostCents' = correlationCostCents + {toolCents}\n"
                      + $"{indent}/\\ UNCHANGED <<worldFired, agentSteps, correlationTokens{unchOther}>>"
                    : $"{indent}/\\ UNCHANGED <<worldFired, agentSteps, correlationCostCents, correlationTokens{unchOther}>>");
        }

        var stmt = stmts[index];
        switch (stmt)
        {
            case RequireStmt req:
            {
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}(({RenderExpr(req.Condition, ctx)}) /\\\n{rest})";
            }

            case StashUntilStmt su:
            {
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}(({RenderExpr(su.Condition, ctx)}) /\\\n{rest})";
            }

            case AssignStmt a:
            {
                if (stateFields.Contains(a.TargetField))
                {
                    var nextSt = $"st{++counter}";
                    var rhs = RenderExpr(a.Value, ctx);
                    var update = a.SetAdd
                        ? $"[{stVar} EXCEPT !.{a.TargetField} = @ \\cup {{{rhs}}}]"
                        : $"[{stVar} EXCEPT !.{a.TargetField} = {rhs}]";
                    var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, nextSt, mbVar, apVar, esVar,
                        stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                        idValues, hashValues, unchOther, ref counter, indent + "  ");
                    return $"{indent}LET {nextSt} == {update} IN\n{rest}";
                }
                else
                {
                    var nextLocals = new HashSet<string>(localVars, StringComparer.Ordinal) { a.TargetField };
                    var rhs = RenderExpr(a.Value, ctx);
                    var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                        stateFields, nextLocals, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                        idValues, hashValues, unchOther, ref counter, indent + "  ");
                    return $"{indent}LET {a.TargetField} == {rhs} IN\n{rest}";
                }
            }

            case LetJudgeStmt lj:
            {
                var nextLocals = new HashSet<string>(localVars, StringComparer.Ordinal) { lj.VarName };
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, nextLocals, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}\\E {lj.VarName} \\in Judge_{lj.JudgeName}_Cells :\n{rest}";
            }

            case LetDecideStmt ld:
            {
                var nextLocals = new HashSet<string>(localVars, StringComparer.Ordinal) { ld.VarName };
                var argsTla = string.Join(", ", ld.Args.Select(arg => RenderExpr(arg, ctx)));
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, nextLocals, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {ld.VarName} == Decision_{ld.DecisionName}({argsTla}) IN\n{rest}";
            }

            case LetExternStmt le:
            {
                var dom = DomainForReturn(le.ExternName, externByName.GetValueOrDefault(le.ExternName)?.ReturnType ?? "Str", verify, spec, idValues, hashValues);
                var nextLocals = new HashSet<string>(localVars, StringComparer.Ordinal) { le.VarName };
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, nextLocals, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}\\E {le.VarName} \\in {{{string.Join(", ", dom)}}} :\n{rest}";
            }

            case LetCallStmt lc:
            {
                if (lc.VarName is null)
                {
                    return RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                        stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                        idValues, hashValues, unchOther, ref counter, indent);
                }
                var retType = toolByName.GetValueOrDefault(lc.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)?.ReturnType ?? "Str";
                var dom = DomainForReturn(lc.OpName, retType, verify, spec, idValues, hashValues);
                var nextLocals = new HashSet<string>(localVars, StringComparer.Ordinal) { lc.VarName };
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, nextLocals, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}\\E {lc.VarName} \\in {{{string.Join(", ", dom)}}} :\n{rest}";
            }

            case AppendMemoryStmt:
            case CurateMemoryStmt:
                return RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent);

            case EmitStmt em:
            {
                var internalTargets = em.Targets.Where(t => t != "External").ToList();
                if (internalTargets.Count == 0)
                    return RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                        stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                        idValues, hashValues, unchOther, ref counter, indent);

                var mdecl = msgByName[em.MsgType];
                var payloadParts = new List<string>();
                for (int fi = 0; fi < mdecl.Fields.Count; fi++)
                {
                    var valExpr = fi < em.Args.Count ? RenderExpr(em.Args[fi], ctx) : "\"\"";
                    payloadParts.Add($"{mdecl.Fields[fi].Name} |-> {valExpr}");
                }
                var addedMsgs = new List<string>();
                foreach (var tgt in internalTargets)
                {
                    var tgtActor = actorByName.GetValueOrDefault(tgt);
                    string kExpr = "key";
                    if (tgtActor is not null)
                    {
                        if (tgtActor.KeyBy is null) kExpr = "\"singleton\"";
                        else
                        {
                            var kIdx = mdecl.Fields.ToList().FindIndex(f => f.Name == tgtActor.KeyBy.Name);
                            if (kIdx >= 0 && kIdx < em.Args.Count) kExpr = RenderExpr(em.Args[kIdx], ctx);
                        }
                    }
                    addedMsgs.Add($"[src |-> {Quote(actor.Name)}, dst |-> {Quote(tgt)}, type |-> {Quote(em.MsgType)}, key |-> {kExpr}, payload |-> [{string.Join(", ", payloadParts)}]]");
                }
                var nextMb = $"mb{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, nextMb, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == {mbVar} \\cup {{{string.Join(", ", addedMsgs)}}} IN\n{rest}";
            }

            case RequestApprovalStmt ra:
            {
                var rolesTla = RenderExpr(ra.RolesExpr, ctx);
                var hashTla = RenderExpr(ra.PayloadHashExpr, ctx);
                var nextAp = $"ap{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, nextAp, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {nextAp} == {apVar} \\cup {{[actor |-> {Quote(actor.Name)}, key |-> key, role |-> r_ap, hash |-> {hashTla}] : r_ap \\in {rolesTla}}} IN\n{rest}";
            }

            case EscalateStmt:
            {
                var nextEs = $"es{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, nextEs,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {nextEs} == {esVar} \\cup {{key}} IN\n{rest}";
            }

            case ScheduleTimerStmt st:
            {
                // Ephemeral timer: nondeterministically either queued to fire OR dropped on crash/deactivation!
                var nextMbFire = $"mb{++counter}";
                var tickMsg = $"[src |-> {Quote(OrgStepKernel.TimerSender)}, dst |-> {Quote(actor.Name)}, type |-> {Quote(OrgStepKernel.TimerMsgType(st.TimerName))}, key |-> key, payload |-> [tick |-> 1]]";
                var restFire = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, nextMbFire, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "    ");
                var restDrop = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "    ");
                return $"{indent}(\\/ (LET {nextMbFire} == {mbVar} \\cup {{{tickMsg}}} IN\n{restFire})\n{indent} \\/ ({restDrop.TrimStart()}))";
            }

            case CancelTimerStmt ctStmt:
            {
                var nextMb = $"mb{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, nextMb, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == {{m \\in {mbVar} : ~(m.dst = {Quote(actor.Name)} /\\ m.key = key /\\ m.type = {Quote(OrgStepKernel.TimerMsgType(ctStmt.TimerName))})}} IN\n{rest}";
            }

            case ScheduleReminderStmt sr:
            {
                // Durable reminder: always queued (survives crashes/deactivation)
                var nextMb = $"mb{++counter}";
                var tickMsg = $"[src |-> {Quote(OrgStepKernel.ReminderSender)}, dst |-> {Quote(actor.Name)}, type |-> {Quote(OrgStepKernel.ReminderMsgType(sr.ReminderName))}, key |-> key, payload |-> [tick |-> 1]]";
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, nextMb, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == {mbVar} \\cup {{{tickMsg}}} IN\n{rest}";
            }

            case CancelReminderStmt crStmt:
            {
                var nextMb = $"mb{++counter}";
                var rest = RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, nextMb, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}LET {nextMb} == {{m \\in {mbVar} : ~(m.dst = {Quote(actor.Name)} /\\ m.key = key /\\ m.type = {Quote(OrgStepKernel.ReminderMsgType(crStmt.ReminderName))})}} IN\n{rest}";
            }

            case IfStmt ifs:
            {
                var tail = stmts.Skip(index + 1).ToList();
                var thenCombined = ifs.ThenBranch.Concat(tail).ToList();
                var elseCombined = ifs.ElseBranch.Concat(tail).ToList();
                var condTla = RenderExpr(ifs.Condition, ctx);
                var thenTla = RenderHandlerStmts(spec, verify, actor, thenCombined, 0, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                var elseTla = RenderHandlerStmts(spec, verify, actor, elseCombined, 0, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent + "  ");
                return $"{indent}IF {condTla} THEN\n{thenTla}\n{indent}ELSE\n{elseTla}";
            }

            default:
                return RenderHandlerStmts(spec, verify, actor, stmts, index + 1, stVar, mbVar, apVar, esVar,
                    stateFields, localVars, roleNames, enumValues, msgByName, actorByName, judgeByName, toolByName, externByName,
                    idValues, hashValues, unchOther, ref counter, indent);
        }
    }

    private static string RenderDecisionRows(IReadOnlyList<DecisionRow> rows, int idx, ExprRenderContext ctx)
    {
        if (idx >= rows.Count - 1)
            return RenderExpr(rows[^1].Result, ctx);
        var cond = RenderExpr(rows[idx].Condition, ctx);
        var res = RenderExpr(rows[idx].Result, ctx);
        var rest = RenderDecisionRows(rows, idx + 1, ctx);
        return $"IF {cond} THEN {res} ELSE {rest}";
    }

    private sealed record ExprRenderContext(
        HashSet<string> RoleNames,
        HashSet<string> EnumValues,
        string? StateVar = null,
        HashSet<string>? StateFields = null,
        string? KeyField = null,
        HashSet<string>? LocalVars = null,
        bool ScaleProbabilities = false,
        string? QuantifierVar = null,
        bool IsGlobalInvariant = false);

    private static bool IsCorrelationCostIdent(Expr e)
        => e is IdentExpr id && string.Equals(id.Name, "correlation_cost", StringComparison.Ordinal);

    private static string RenderExpr(Expr e, ExprRenderContext ctx) => e switch
    {
        LiteralExpr l => RenderLiteral(l.Value, ctx.ScaleProbabilities),
        TunableExpr t => FormatScaledNumber(t.DefaultVal),
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_cost" => "correlationCostCents",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_tokens" => "correlationTokens",
        IdentExpr id => RenderIdent(id.Name, ctx),
        MemberExpr m when m.Member == "escalated" && m.Target is IdentExpr qid && qid.Name == ctx.QuantifierVar && (ctx.StateFields is null || !ctx.StateFields.Contains("escalated"))
            => "(k \\in escalated)",
        MemberExpr m => $"{RenderExpr(m.Target, ctx)}.{m.Member}",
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
            "not_empty" => $"({args[0]} # {{}})",
            "min" when args.Count == 2 => $"(IF {args[0]} <= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "max" when args.Count == 2 => $"(IF {args[0]} >= {args[1]} THEN {args[0]} ELSE {args[1]})",
            _ => $"{c.FuncName}({string.Join(", ", args)})"
        };
    }

    private static string RenderIdent(string name, ExprRenderContext ctx)
    {
        if (ctx.KeyField is not null && name == ctx.KeyField) return "key";
        if (ctx.LocalVars is not null && ctx.LocalVars.Contains(name)) return name;
        if (ctx.StateVar is not null && ctx.StateFields is not null && ctx.StateFields.Contains(name)) return $"{ctx.StateVar}.{name}";
        if (ctx.RoleNames.Contains(name) || ctx.EnumValues.Contains(name)) return Quote(name);
        return name;
    }

    private static string RenderLiteral(object? value, bool scaleProbabilities) => value switch
    {
        null => "\"\"",
        bool b => b ? "TRUE" : "FALSE",
        string s => Quote(s),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => scaleProbabilities && d >= 0.0 && d <= 1.0
            ? ((int)Math.Round(d * 100.0)).ToString(CultureInfo.InvariantCulture)
            : ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture),
        _ => Quote(value.ToString() ?? "")
    };

    private static string FormatScaledNumber(double d)
        => d >= 0.0 && d <= 1.0
            ? ((int)Math.Round(d * 100.0)).ToString(CultureInfo.InvariantCulture)
            : ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture);

    private static List<string> DomainForField(
        FieldDecl f,
        VerifyDecl verify,
        OrgSpec spec,
        List<string> idValues,
        List<string> hashValues)
    {
        if (verify.Bounds.TryGetValue(f.Name, out var exact) && exact.Count > 0)
            return exact.Select(FormatBoundValue).ToList();
        if (f.TypeName == "Id") return idValues;
        if (f.TypeName == "Hash") return hashValues;
        if (f.TypeName == "Bool") return ["TRUE", "FALSE"];
        if (f.TypeName is "Int" or "Float") return ["1"];
        var en = spec.Enums.FirstOrDefault(e => e.Name == f.TypeName);
        if (en is not null && en.Values.Count > 0)
            return en.Values.Select(Quote).ToList();
        return ["\"v\""];
    }

    private static List<string> DomainForReturn(
        string opOrFnName,
        string returnType,
        VerifyDecl verify,
        OrgSpec spec,
        List<string> idValues,
        List<string> hashValues)
    {
        if (verify.Bounds.TryGetValue(opOrFnName, out var exact) && exact.Count > 0)
            return exact.Select(FormatBoundValue).ToList();
        return DomainForField(new FieldDecl(opOrFnName, returnType), verify, spec, idValues, hashValues);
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

    private static string FormatBoundValue(object v) => v switch
    {
        bool b => b ? "TRUE" : "FALSE",
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture),
        string s => Quote(s),
        _ => Quote(v.ToString() ?? "")
    };

    private static string FormatActorVarsSuffix(OrgSpec spec)
        => spec.Actors.Count == 0 ? "" : ", " + string.Join(", ", spec.Actors.Select(a => $"actor_{a.Name}"));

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
