namespace AutoOrg.Core;

public sealed record ProofReferenceError(string Subject, StaticDiagnostic Diagnostic)
{
    public override string ToString() => $"{Diagnostic.Code}: {Diagnostic.Message}";
}

/// <summary>Resolves proof references against declarations, independently of which states are reachable.</summary>
public static class ProofReferenceBinder
{
    private sealed record Site(object Declaration, string Subject, string Description)
    {
        public ProofReferenceError Error(string detail, Expr? expr = null, string code = "AORG030")
        {
            var span = expr is null && Declaration is NamedAssertion assertion
                ? AorgSourceMap.GetTarget(assertion)
                : AorgSourceMap.Get(expr);
            span ??= AorgSourceMap.Get(Declaration);
            var message = $"{Description}: {detail}";
            return new(Subject, new StaticDiagnostic("ERROR", code, span is null ? message : $"{span}: {message}") { Location = span });
        }
    }

    /// <summary>Check the supplied scenario (which can be detached from the spec), or all scenarios, plus contracts.</summary>
    public static IReadOnlyList<ProofReferenceError> Analyze(OrgSpec spec, VerifyDecl? scenario = null)
    {
        var errors = new List<ProofReferenceError>();
        foreach (var duplicate in spec.Messages.GroupBy(m => m.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add(new Site(duplicate.First(), duplicate.Key, $"message '{duplicate.Key}'").Error("duplicate message declaration."));
        var msgNamesSet = spec.Messages.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var duplicate in spec.RoleTaskDecls.GroupBy(rt => rt.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add(new Site(duplicate.First(), duplicate.Key, $"task '{duplicate.Key}'").Error("duplicate task declaration."));
        foreach (var rt in spec.RoleTaskDecls)
        {
            var site = new Site(rt, rt.Name, $"task '{rt.Name}'");
            if (msgNamesSet.Contains(rt.Name))
                errors.Add(site.Error("conflicts with a declared msg of the same name."));
            if (rt.ResponseFields.Count == 0)
                errors.Add(site.Error("response block must declare at least one field."));
            var seenFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rf in rt.ResponseFields)
            {
                if (!seenFields.Add(rf.Name))
                    errors.Add(site.Error($"duplicate response field '{rf.Name}'."));
                if (RoleTaskCodec.ReservedResponseFieldNames.Contains(rf.Name))
                    errors.Add(site.Error($"response field '{rf.Name}' is reserved for system metadata (role, principal, hash)."));
                if (!RoleTaskCodec.IsSupportedResponseType(spec, rf.TypeName))
                    errors.Add(site.Error($"unsupported response field type '{rf.TypeName}' on '{rf.Name}' (expected Bool, Int, Float, Str, or a declared enum)."));
                if (rf.IsOptional && rf.DefaultValue is null)
                    errors.Add(site.Error($"optional response field '{rf.Name}' must specify a default value (e.g. `optional {rf.Name}: {rf.TypeName} = ...`)."));
                if (rf.DefaultValue is not null && RoleTaskCodec.IsSupportedResponseType(spec, rf.TypeName))
                {
                    try
                    {
                        var val = ExprEvaluator.Evaluate(rf.DefaultValue, new Dictionary<string, object?>(StringComparer.Ordinal));
                        var singleTask = rt with { ResponseFields = [rf] };
                        if (!RoleTaskCodec.TryValidateResponse(spec, singleTask, new Dictionary<string, object?>(StringComparer.Ordinal) { [rf.Name] = val }, out _, out var verr))
                            errors.Add(site.Error($"invalid default for '{rf.Name}': {verr}"));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
                    {
                        errors.Add(site.Error($"cannot evaluate default value for '{rf.Name}': {ex.Message}"));
                    }
                }
            }
            if (rt.AuthorizesWhen is { } authExpr)
                errors.AddRange(Bind(spec, site, authExpr, rt.ResponseFields.Select(f => f.Name)));
        }
        var roleTasksByName = spec.RoleTaskDecls.ToLookup(rt => rt.Name, StringComparer.Ordinal);
        foreach (var actor in spec.Actors)
        {
            var checkedResponseKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in actor.Handlers)
            {
                if (h.HandlerKind == "role_task_timeout")
                {
                    var taskName = h.MsgType.StartsWith(OrgStepKernel.RoleTaskTimeoutSender + ":", StringComparison.Ordinal)
                        ? h.MsgType[(OrgStepKernel.RoleTaskTimeoutSender.Length + 1)..]
                        : h.MsgType;
                    if (!roleTasksByName.Contains(taskName))
                        errors.Add(new Site(h, $"{actor.Name}.timeout.{taskName}", $"actor '{actor.Name}' on timeout '{taskName}'")
                            .Error($"undeclared task '{taskName}'."));
                    if (actor.KeyBy is { Name: "role" or "task" or "hash" } timeoutKey)
                        errors.Add(new Site(h, $"{actor.Name}.timeout.{taskName}", $"actor '{actor.Name}' on timeout '{taskName}'")
                            .Error($"actor key '{timeoutKey.Name}' conflicts with timeout metadata."));
                }
                else if (roleTasksByName[h.MsgType].FirstOrDefault() is { } responseTask)
                    CheckResponseKey(responseTask, new Site(h, $"{actor.Name}.{h.MsgType}", $"actor '{actor.Name}' on '{h.MsgType}'"));

                foreach (var stmt in StaticAnalyzer.FlattenStmts(h.Body).OfType<AssignRoleTaskStmt>())
                {
                    var site = new Site(stmt, $"{actor.Name}.{stmt.TaskName}", $"actor '{actor.Name}' assign '{stmt.TaskName}'");
                    if (roleTasksByName[stmt.TaskName].FirstOrDefault() is not { } taskDecl)
                        errors.Add(site.Error($"undeclared task '{stmt.TaskName}'."));
                    else
                    {
                        if (stmt.Args.Count != taskDecl.Params.Count)
                            errors.Add(site.Error($"expected {taskDecl.Params.Count} context argument(s), got {stmt.Args.Count}."));
                        CheckResponseKey(taskDecl, site);
                    }
                }
            }

            void CheckResponseKey(RoleTaskDecl task, Site site)
            {
                if (actor.KeyBy is { } key && checkedResponseKeys.Add(task.Name)
                    && (RoleTaskCodec.ReservedResponseFieldNames.Contains(key.Name) || task.ResponseFields.Any(f => f.Name == key.Name)))
                    errors.Add(site.Error($"actor key '{key.Name}' conflicts with a task response field or response metadata."));
            }
        }
        var verifyNameCounts = spec.Verifications.ToLookup(v => v.Name, StringComparer.Ordinal);
        var seenVerifyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var verify in scenario is null ? spec.Verifications : [scenario])
        {
            // Standalone legacy BFS scenarios report by position; certificates and named monitors/effects need unique names.
            if (scenario is null || verify.HasMonitors || verify.EffectList.Count > 0 || verify.ConservationClaims.Count > 0)
            {
                var verifySite = new Site(verify, verify.Name, $"verify '{verify.Name}'");
                var nameCode = verify.HasMonitors || !verifyNameCounts[verify.Name].Append(verify)
                    .Any(v => v.EffectList.Count > 0 || v.ConservationClaims.Count > 0) ? "AORG031" : "AORG030";
                if (string.IsNullOrWhiteSpace(verify.Name) || verify.Name.Contains('.'))
                    errors.Add(verifySite.Error("expected a nonempty, unqualified verify block name.", code: nameCode));
                else if (scenario is null ? !seenVerifyNames.Add(verify.Name) : verifyNameCounts[verify.Name].Count() > 1)
                    errors.Add(verifySite.Error("duplicate verify block name.", code: nameCode));

                var claims = verify.Invariants.Concat(verify.Temporals).Select(p => (p.Name, Declaration: (object)p))
                    .Concat(verify.EffectList.Select(p => (p.Name, (object)p)))
                    .Concat((verify.Responses ?? []).Select(p => (p.Name, (object)p)))
                    .Concat((verify.Precedences ?? []).Select(p => (p.Name, (object)p)))
                    .Concat(verify.ConservationClaims.Select(p => (p.Name, (object)p)))
                    .Concat(verify.KeyRelationClaims.Select(p => (p.Name, (object)p)));
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, declaration) in claims)
                    if (string.IsNullOrWhiteSpace(name) || name.Contains('.') || !names.Add(name))
                        errors.Add((verifySite with { Declaration = declaration, Subject = $"{verify.Name}.{name}" }).Error(
                            $"empty, qualified or duplicate property name '{name}'.",
                            code: declaration is EffectAssertion or ConservationDecl ? "AORG030" : "AORG031"));
            }
            if (verify.Bounds.TryGetValue(VerifyDecl.FairDeliveryPerKeyBound, out var delivery) && delivery is not [bool])
                errors.Add(new Site(verify, verify.Name, $"verify '{verify.Name}'")
                    .Error($"'{VerifyDecl.FairDeliveryPerKeyBound}' requires exactly one Boolean (true or false)."));
            var inputs = verify.InputRoutes(spec).ToLookup(e => e.MsgType, e => e.Target, StringComparer.Ordinal);
            foreach (var message in spec.Messages.Where(m => inputs.Contains(m.Name)))
            foreach (var field in message.Fields.Where(f => f.TypeName is "Int" or "Int64" or "Float" or "Double" or "Decimal"))
            {
                var names = inputs[message.Name].SelectMany(target =>
                    verify.ExplicitKeyBound(spec, field, target) is { } keys ? new[] { keys } : new[] { field.Name, field.TypeName, $"{message.Name}.{field.Name}" });
                foreach (var name in names.Distinct(StringComparer.Ordinal))
                {
                    if (!verify.Bounds.TryGetValue(name, out var values)) continue;
                    if (values.Any(value => !ExprEvaluator.IsNumeric(value) ||
                        field.TypeName is "Int" or "Int64" && !double.IsInteger(ExprEvaluator.ToDouble(value))))
                        errors.Add(new Site(verify, verify.Name, $"verify '{verify.Name}'")
                            .Error($"bound '{name}' for {message.Name}.{field.Name} requires {field.TypeName} values."));
                }
            }
            foreach (var name in verify.Bounds.Keys.Where(k => k.Contains('.')))
            {
                // Field names have no dots; message names can (library aliases such as `lib.Order`).
                int dot = name.LastIndexOf('.');
                var (owner, field) = (name[..dot], name[(dot + 1)..]);
                bool known = spec.Messages.Any(m => m.Name == owner && m.Fields.Any(f => f.Name == field))
                    || spec.RoleTaskDecls.Any(rt => rt.Name == owner && rt.ResponseFields.Any(f => f.Name == field));
                if (!known)
                    errors.Add(new Site(verify, verify.Name, $"verify '{verify.Name}'")
                        .Error($"bound '{name}' names no declared message or task response field."));
            }
            foreach (var emit in verify.ExternalEmits)
            {
                var site = new Site(emit, $"{verify.Name}.{emit.ExternalName}", $"verify '{verify.Name}' input '{emit.ExternalName}'");
                if (!spec.Messages.Any(m => m.Name == emit.MsgType))
                    errors.Add(site.Error($"undeclared message '{emit.MsgType}'."));
                if (!spec.Actors.Any(a => a.Name == emit.TargetActor) && !spec.Agents.Any(a => a.Name == emit.TargetActor))
                    errors.Add(site.Error($"expected a declared actor or agent, got '{emit.TargetActor}'."));
            }

            foreach (var inv in verify.Invariants)
                errors.AddRange(AnalyzeAssertion(spec, inv, $"verify '{verify.Name}' invariant"));
            foreach (var temporal in verify.Temporals)
                errors.AddRange(AnalyzeAssertion(spec, temporal, $"verify '{verify.Name}' temporal"));
            foreach (var claim in verify.ConservationClaims)
                errors.AddRange(BindConservation(spec, verify, claim));
            foreach (var relation in verify.KeyRelationClaims)
                errors.AddRange(BindKeyRelation(spec, verify, relation));
            foreach (var effect in verify.EffectList)
                errors.AddRange(AnalyzeEffect(spec, verify, effect));
            foreach (var diagnostic in TemporalBindings.Validate(spec, verify))
                errors.Add(new(verify.Name, diagnostic));
        }

        static IEnumerable<ProofReferenceError> AnalyzeEffect(OrgSpec spec, VerifyDecl verify, EffectAssertion effect)
        {
            var site = new Site(effect, $"{verify.Name}.{effect.Name}", $"verify '{verify.Name}' effect '{effect.Name}'");
            var tool = spec.Tools.FirstOrDefault(t => t.Name == effect.ToolName);
            var operation = $"{effect.ToolName}.{effect.OpName}";
            if (tool?.Effect != EffectKind.ExternalIrreversible || tool.OpDecls.Count(o => o.Name == effect.OpName) != 1)
            {
                yield return site.Error($"'{operation}' must name a unique external_irreversible operation.");
                yield break;
            }
            var op = tool.OpDecls.Single(o => o.Name == effect.OpName);
            if (!effect.Arguments.SequenceEqual(op.Params.Select(p => p.Name)) ||
                effect.Arguments.Distinct().Count() != effect.Arguments.Count || effect.Arguments.Contains("state"))
                yield return site.Error($"'{operation}' requires unique parameter names in declaration order ({string.Join(", ", op.Params.Select(p => p.Name))}); 'state' is reserved.");
            if (op.Params.Any(p => p.TypeName is not ("Id" or "Str" or "Hash" or "Int" or "Bool")))
                yield return site.Error($"'{operation}' supports only Id, Str, Hash, Int and Bool arguments.");
            var actor = spec.Actors.FirstOrDefault(a => a.Name == effect.ActorName);
            if (actor is not { IsStateless: false, KeyBy.TypeName: "Id" or "Str" })
            {
                yield return site.Error($"'{effect.ActorName}' must be a declared stateful actor keyed by Id or Str.");
                yield break;
            }
            foreach (var other in spec.Actors.Where(a => a != actor))
                if (other.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<LetCallStmt>()
                    .Any(c => c.ToolName == effect.ToolName && c.OpName == effect.OpName))
                    yield return site.Error($"'{operation}' has another writer '{other.Name}'; '{actor.Name}' must be the sole writer.");
            if (spec.Agents.SelectMany(a => a.Tools).Any(t => t.ToolName == effect.ToolName &&
                (t.AllowedOps is not { Count: > 0 } || t.AllowedOps.Contains(effect.OpName))))
                yield return site.Error($"'{operation}' cannot be granted to agents.");

            if ((effect.Predicate is null) == (effect.KeyArgument is null))
                yield return site.Error("expected exactly one of an invariant predicate or an at_most_once key.");
            if (effect.KeyArgument is { } key && !op.Params.Any(p => p.Name == key && p.TypeName is "Id" or "Str"))
                yield return site.Error($"at_most_once key '{key}' must name an Id or Str argument.");
            if (effect.Predicate is not { } predicate) yield break;
            foreach (var error in Bind(spec, site, predicate, effect.Arguments, "state", actor.StateFields.Select(f => f.Name), effect))
                yield return error;
            if (!AorgSyntax.ContainsApproval(predicate)) yield break;
            if (!op.Params.Any(p => p.Name == actor.KeyBy.Name && p.TypeName is "Id" or "Str"))
                yield return site.Error($"approved_by requires the instance key argument '{actor.KeyBy.Name}' (Id or Str).");
            var roleTaskNames = spec.RoleTaskDecls.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            if (verify.ExternalEmits.Concat(spec.Verifications.SelectMany(v => v.ExternalEmits))
                    .Any(e => roleTaskNames.Contains(e.MsgType)) ||
                spec.Worlds.SelectMany(w => w.Profiles).Any(e => roleTaskNames.Contains(e.MsgType)) ||
                spec.Agents.SelectMany(a => a.Emits).Any(e => roleTaskNames.Contains(e.MsgType)) ||
                spec.Actors.SelectMany(a => a.Handlers).SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body))
                    .OfType<EmitStmt>().Any(e => roleTaskNames.Contains(e.MsgType)))
                yield return site.Error("Declared task responses are reserved for the role-task broker, not world, agent or actor emits.");
            if (!spec.RoleTaskDecls.Any(rt => rt.AuthorizesWhen is not null))
                yield return site.Error("approved_by requires an `approval` or a `task` with an `authorizes when <expr>` clause.");
        }

        foreach (var domain in spec.Domains)
        {
            var boundary = new Site(domain, domain.Name, $"Domain '{domain.Name}'");
            foreach (var name in domain.ExportsMsgs.Concat(domain.ImportsMsgs))
                if (!spec.Messages.Any(m => m.Name == name))
                    errors.Add(boundary.Error($"undeclared message '{name}' in its interface.", code: "AORG023"));

            foreach (var contract in domain.ContractList)
            {
                var site = new Site(contract, $"{domain.Name}.{contract.Name}", $"Domain '{domain.Name}' {contract.Kind} '{contract.Name}'");
                var message = spec.Messages.FirstOrDefault(m => m.Name == contract.MsgType);
                if (message is null)
                {
                    errors.Add(site.Error($"quantifies over undeclared message '{contract.MsgType}'.", code: "AORG023"));
                    continue;
                }
                errors.AddRange(Bind(spec, site, contract.Predicate, [], contract.QuantifierVar, message.Fields.Select(f => f.Name)));
            }
        }

        foreach (var fn in spec.ExternFunctions)
            if (fn.Ensures is { } ensures)
                errors.AddRange(Bind(spec, new(fn, fn.Name, $"extern fn '{fn.Name}' ensures"), ensures,
                    fn.Params.Select(p => p.Name).Append("result"), allowEffectHash: true));

        return errors;
    }

    private static IEnumerable<ProofReferenceError> BindConservation(OrgSpec spec, VerifyDecl verify, ConservationDecl claim)
    {
        var site = new Site(claim, $"{verify.Name}.{claim.Name}", $"verify '{verify.Name}' conservation '{claim.Name}'");
        var terms = claim.Left.Concat(claim.Right);
        if (claim.Left.Count == 0 || claim.Right.Count == 0 || !terms.Any(t => !t.InTransit))
            yield return site.Error("expected two nonempty sums and at least one actor field.");
        foreach (var t in terms)
        {
            bool bound = t.InTransit
                ? spec.Messages.Where(m => m.Name == t.Owner).ToArray() is [var msg] &&
                    msg.Fields.Where(f => f.Name == t.Field).ToArray() is [{ TypeName: "Int" }]
                : spec.Actors.Where(a => a.Name == t.Owner).ToArray() is [var actor] &&
                    actor.StateFields.Where(f => f.Name == t.Field).ToArray() is [{ TypeName: "Int" }];
            if (!bound)
                yield return (site with { Declaration = t }).Error(
                    $"{t} must reference a unique declared Int {(t.InTransit ? "message" : "state")} field.");
        }
    }

    /// <summary>Resolve a standalone assertion, including a candidate not yet part of a verify block.</summary>
    public static IReadOnlyList<ProofReferenceError> AnalyzeAssertion(OrgSpec spec, NamedAssertion assertion, string context)
    {
        var site = new Site(assertion, $"{assertion.TargetCollection}.{assertion.Name}", $"{context} '{assertion.Name}'");
        if (assertion is { TargetCollection: "__global__", QuantifierVar: "__global__" })
            return Bind(spec, site, assertion.Predicate, ["correlation_cost", "correlation_tokens", "agent_steps"]);

        var actor = spec.Actors.FirstOrDefault(a => a.Name == assertion.TargetCollection);
        if (actor is null || assertion.TargetCollection == "__global__")
            return [site.Error($"'forall' requires a declared actor, got '{assertion.TargetCollection}'.")];

        return Bind(spec, site, assertion.Predicate, [], assertion.QuantifierVar,
            actor.StateFields.Select(f => f.Name).Append("escalated"));
    }

    private static IReadOnlyList<ProofReferenceError> BindKeyRelation(OrgSpec spec, VerifyDecl verify, KeyRelationDecl relation)
    {
        var site = new Site(relation, $"{verify.Name}.{relation.Name}", $"verify '{verify.Name}' invariant '{relation.Name}'");
        var errors = new List<ProofReferenceError>();
        var records = new Dictionary<string, IEnumerable<string>>(StringComparer.Ordinal);
        foreach (var binder in relation.Binders)
        {
            var actor = spec.Actors.FirstOrDefault(a => a.Name == binder.Actor);
            if (actor is null)
                errors.Add(site.Error($"'forall' requires a declared actor, got '{binder.Actor}'."));
            if (!records.TryAdd(binder.Variable, actor?.StateFields.Select(f => f.Name) ?? []))
                errors.Add(site.Error($"duplicate 'forall' variable '{binder.Variable}'."));
        }
        return errors.Count > 0 ? errors : Bind(spec, site, relation.Predicate, records.Keys, keyRelationRecords: records);
    }

    private static IReadOnlyList<ProofReferenceError> Bind(OrgSpec spec, Site site, Expr predicate,
        IEnumerable<string> names, string? variable = null, IEnumerable<string>? fields = null, EffectAssertion? effect = null,
        IReadOnlyDictionary<string, IEnumerable<string>>? keyRelationRecords = null, bool allowEffectHash = false)
    {
        var errors = new List<ProofReferenceError>();
        Visit(predicate);
        return errors;

        void Visit(Expr expr)
        {
            switch (expr)
            {
                case TunableExpr when effect is not null:
                    errors.Add(site.Error("tunable values are not supported in effect contracts.", expr));
                    break;
                case LiteralExpr or TunableExpr:
                    break;
                case IdentExpr id when effect is not null && id.Name == variable:
                    errors.Add(site.Error("use state.<field> to reference a committed field.", id));
                    break;
                case IdentExpr id:
                    if (id.Name != variable && !names.Contains(id.Name) && !spec.Roles.Any(r => r.Name == id.Name)
                        && !spec.Enums.Any(e => e.Values.Contains(id.Name)))
                        errors.Add(site.Error($"unbound identifier '{id.Name}'. Use a bound name, declared role or enum value, or quote a string literal.", id));
                    break;
                case MemberExpr { Target: IdentExpr target } member when target.Name == variable && fields is not null:
                    if (!fields.Contains(member.Member))
                        errors.Add(site.Error($"unknown field '{variable}.{member.Member}'. Available fields: {string.Join(", ", fields)}.", member));
                    break;
                case MemberExpr { Target: IdentExpr target } member when keyRelationRecords is not null &&
                    keyRelationRecords.TryGetValue(target.Name, out var actorFields):
                    if (!actorFields.Contains(member.Member))
                        errors.Add(site.Error($"unknown field '{target.Name}.{member.Member}'. Available fields: {string.Join(", ", actorFields)}.", member));
                    break;
                case MemberExpr member:
                    var before = errors.Count;
                    Visit(member.Target);
                    if (errors.Count == before)
                        errors.Add(site.Error($"cannot access '.{member.Member}' on a non-record value.", member));
                    break;
                case CallExpr { FuncName: "approved_by" } call when effect is not null:
                    if (call.Args.FirstOrDefault() is not IdentExpr role || role.Name == "state" || !spec.Roles.Any(r => r.Name == role.Name)
                        || effect.Arguments.Contains(role.Name))
                        errors.Add(site.Error("approved_by requires an unshadowed declared role as its first argument.", call));
                    if (!call.Args.Skip(1).Select(a => (a as IdentExpr)?.Name).SequenceEqual(effect.Arguments))
                        errors.Add(site.Error("approved_by must bind every operation argument in declaration order.", call));
                    break;
                case CallExpr { FuncName: KeyRelationDecl.InFlight } call when keyRelationRecords is not null:
                    var (messageName, fieldName) = call.Args switch
                    {
                        [IdentExpr id] => (id.Name, (string?)null),
                        [MemberExpr { Target: IdentExpr id, Member: var field }] => (id.Name, field),
                        _ => (null, null)
                    };
                    if (messageName is null)
                        errors.Add(site.Error("in_flight takes a message type `M` or an Int field `M.f`.", call));
                    else if (spec.Messages.FirstOrDefault(m => m.Name == messageName) is not { } msg)
                        errors.Add(site.Error($"in_flight({messageName}): unknown message type.", call));
                    else if (fieldName is not null && !msg.Fields.Any(f => f.Name == fieldName && f.TypeName == "Int"))
                        errors.Add(site.Error($"in_flight({messageName}.{fieldName}): expected an Int field of {messageName}.", call));
                    break;
                case CallExpr { FuncName: "effect_hash" } call when allowEffectHash:
                    if (call.Args.Count == 0)
                        errors.Add(site.Error("'effect_hash' expects at least 1 argument (operation name).", call));
                    foreach (var arg in call.Args) Visit(arg);
                    break;
                case CallExpr call:
                    int arity = AorgSyntax.ScalarBuiltinArity(call.FuncName);
                    if (arity == 0)
                        errors.Add(site.Error($"unknown proof function '{call.FuncName}'. Use a built-in function.", call));
                    else if (call.Args.Count != arity)
                        errors.Add(site.Error($"'{call.FuncName}' expects {arity} argument(s), got {call.Args.Count}.", call));
                    foreach (var arg in call.Args) Visit(arg);
                    break;
                case UnaryExpr unary:
                    Visit(unary.Operand);
                    break;
                case BinaryExpr binary:
                    Visit(binary.Left);
                    Visit(binary.Right);
                    break;
                case SetLiteralExpr set:
                    foreach (var element in set.Elements) Visit(element);
                    break;
                default:
                    errors.Add(site.Error($"unsupported proof expression '{expr.GetType().Name}'.", expr));
                    break;
            }
        }
    }
}
