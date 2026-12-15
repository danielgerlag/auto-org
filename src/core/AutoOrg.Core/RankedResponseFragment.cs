namespace AutoOrg.Core;

/// <summary>Structural preconditions shared by ranked induction and assurance admission. Not a proof of decrease.</summary>
public static class RankedResponseFragment
{
    public static string? UnsupportedReason(OrgSpec spec, ResponseAssertion rule, ResponseRanking ranking)
    {
        if (spec.Actors is not [var actor] || spec.Agents.Count != 0 || spec.Roles.Count != 0 || spec.Domains.Count != 0 ||
            actor.IsReentrant || actor.IsStateless || actor.KeyBy is not { TypeName: "Id" } keyField ||
            actor.Handlers.Any(h => h.HandlerKind != "message" || h.IsReentrant) ||
            actor.Handlers.DistinctBy(h => h.MsgType).Count() != actor.Handlers.Count ||
            actor.StateFields.Any(f => f.TypeName is not ("Int" or "Bool") || f.Name == keyField.Name) ||
            actor.StateFields.DistinctBy(f => f.Name).Count() != actor.StateFields.Count)
            return "Expected one stateful Id-keyed actor with Int/Bool state, one atomic handler per message and no agents, roles or domains.";

        var progress = ranking.FairDelivery;
        if (spec.Messages.Where(m => m.Name == progress).ToList() is not [{ Fields: [var progressKey] }] || progressKey != keyField)
            return $"Progress message {progress} must carry only the actor key '{keyField.Name}: Id'.";

        var predicates = spec.Verifications.SelectMany(v => v.Invariants).Where(i => i.TargetCollection == actor.Name)
            .Select(i => i.Predicate).Append(rule.Trigger).Append(rule.Response);
        foreach (var predicate in predicates)
            if (!Supported(predicate, inTurn: false))
                return $"Unsupported ranked expression: {AorgSyntax.Print(predicate)}";

        foreach (var handler in actor.Handlers)
        {
            if (spec.Messages.Where(m => m.Name == handler.MsgType).ToList() is not [var message] ||
                message.Fields.DistinctBy(f => f.Name).Count() != message.Fields.Count ||
                !message.Fields.Contains(keyField) || message.Fields.Any(f => f != keyField && f.TypeName is not ("Int" or "Bool")) ||
                handler.ParamName == keyField.Name || actor.StateFields.Any(f => f.Name == handler.ParamName) ||
                (handler.MsgType == progress && (handler.AllowedSources is not [var sender] || sender != actor.Name)))
                return $"Expected typed keyed inputs and a key-only self-message for {progress}; check {handler.MsgType}.";

            // The ordinary encoder can prune aborted turns; ranking requires total transitions.
            foreach (var statement in StaticAnalyzer.FlattenStmts(handler.Body))
            {
                switch (statement)
                {
                    case AssignStmt { SetAdd: false } assignment when actor.StateFields.Any(f => f.Name == assignment.TargetField):
                        if (!Supported(assignment.Value, inTurn: true))
                            return $"Unsupported ranked expression: {AorgSyntax.Print(assignment.Value)}";
                        break;
                    case IfStmt branch:
                        if (!Supported(branch.Condition, inTurn: true))
                            return $"Unsupported ranked expression: {AorgSyntax.Print(branch.Condition)}";
                        break;
                    case EmitStmt { Args: [var arg], Targets: [var target] } emit
                        when emit.MsgType == progress && target == actor.Name &&
                             (arg is IdentExpr id && id.Name == keyField.Name ||
                              arg is MemberExpr { Target: IdentExpr } member && member.Member == keyField.Name):
                        break;
                    default:
                        return $"Unsupported {statement.GetType().Name}: expected state assignments, if, or a same-key {progress} self-emission.";
                }
            }
        }
        return null;
    }

    private static bool Supported(Expr expr, bool inTurn) => expr switch
    {
        LiteralExpr { Value: int or bool } or MemberExpr { Target: IdentExpr } => true,
        IdentExpr => inTurn,
        UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int } } => true,
        UnaryExpr { Op: "!" } unary => Supported(unary.Operand, inTurn),
        BinaryExpr binary when binary.Op is "&&" or "||" or "implies" or "==" or "!=" or "<" or "<=" or ">" or ">=" ||
                               inTurn && binary.Op is "+" or "-" =>
            Supported(binary.Left, inTurn) && Supported(binary.Right, inTurn),
        _ => false
    };
}
