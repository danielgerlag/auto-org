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
        foreach (var verify in scenario is null ? spec.Verifications : [scenario])
        {
            foreach (var emit in verify.ExternalEmits)
            {
                var site = new Site(emit, $"{verify.Name}.{emit.ExternalName}", $"verify '{verify.Name}' world_emit '{emit.ExternalName}'");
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
            foreach (var diagnostic in TemporalBindings.Validate(spec, verify))
                errors.Add(new(verify.Name, diagnostic));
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
                    fn.Params.Select(p => p.Name).Append("result")));

        return errors;
    }

    private static IEnumerable<ProofReferenceError> BindConservation(OrgSpec spec, VerifyDecl verify, ConservationDecl claim)
    {
        var site = new Site(claim, $"{verify.Name}.{claim.Name}", $"verify '{verify.Name}' conservation '{claim.Name}'");
        if (string.IsNullOrWhiteSpace(verify.Name) || verify.Name.Contains('.') ||
            string.IsNullOrWhiteSpace(claim.Name) || claim.Name.Contains('.') ||
            spec.Verifications.Count(v => v.Name == verify.Name) > 1 ||
            verify.ConservationClaims.Count(c => c.Name == claim.Name) != 1 ||
            verify.Invariants.Concat(verify.Temporals).Any(p => p.Name == claim.Name) ||
            (verify.Responses ?? []).Any(p => p.Name == claim.Name) ||
            (verify.Precedences ?? []).Any(p => p.Name == claim.Name))
            yield return site.Error("ambiguous block or property name.");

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

    private static IReadOnlyList<ProofReferenceError> Bind(OrgSpec spec, Site site, Expr predicate,
        IEnumerable<string> names, string? variable = null, IEnumerable<string>? fields = null)
    {
        var errors = new List<ProofReferenceError>();
        Visit(predicate);
        return errors;

        void Visit(Expr expr)
        {
            switch (expr)
            {
                case LiteralExpr or TunableExpr:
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
                case MemberExpr member:
                    var before = errors.Count;
                    Visit(member.Target);
                    if (errors.Count == before)
                        errors.Add(site.Error($"cannot access '.{member.Member}' on a non-record value.", member));
                    break;
                case CallExpr call:
                    int arity = call.FuncName switch
                    {
                        "is_empty" or "non_empty" or "not_empty" or "size" or "len" or "count" or "abs" => 1,
                        "min" or "max" => 2,
                        _ => 0
                    };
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
