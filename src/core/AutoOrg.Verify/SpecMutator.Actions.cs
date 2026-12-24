using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class SpecMutator
{
    private static IEnumerable<SetLiteralExpr> RemoveRole(SetLiteralExpr roles)
    {
        for (int i = 0; i < roles.Elements.Count; i++)
            yield return new SetLiteralExpr(roles.Elements.Where((_, j) => j != i).ToArray());
    }

    private sealed class HandlerScope(OrgSpec spec, ActorDecl actor, ActorHandler handler, Action<MutationCoverageGap>? onUnsupported)
    {
        public string Context { get; } = $"{actor.Name}.on {DisplayMsgType(handler)}";

        public bool WritesState(AssignStmt assignment) => actor.StateFields.Any(f => f.Name == assignment.TargetField);

        private ToolOpDecl? IrreversibleOp(LetCallStmt call)
        {
            if (call.VarName is not null) return null;
            var tool = spec.Tools.FirstOrDefault(t => t.Name == call.ToolName && t.Effect == EffectKind.ExternalIrreversible);
            return tool?.OpDecls.FirstOrDefault(o => o.Name == call.OpName);
        }

        public bool IsIrreversible(ActorStmt stmt) => stmt is LetCallStmt call && IrreversibleOp(call) is not null;

        public IEnumerable<(string Operator, ActorStmt Replacement)> MutateAction(ActorStmt stmt, Func<string, bool> on)
        {
            switch (stmt)
            {
                case LetCallStmt call when on(ChangeToolArgument) && IrreversibleOp(call) is { } op:
                    void Unsupported(string reason) => onUnsupported?.Invoke(new MutationCoverageGap(
                        ChangeToolArgument, Context, AorgSyntax.Print(call), AorgSourceMap.Get(call) ?? AorgSourceMap.Get(handler), reason));

                    if (op.Params.Count != call.Args.Count)
                    {
                        Unsupported($"No matching parameter types for {call.Args.Count} arguments. Declare a typed `op` signature.");
                        break;
                    }
                    for (int i = 0; i < call.Args.Count; i++)
                    {
                        bool generated = false;
                        foreach (var value in Alternatives(call.Args[i], op.Params[i]))
                        {
                            generated = true;
                            var args = call.Args.ToArray();
                            args[i] = value;
                            yield return (ChangeToolArgument, call with { Args = args });
                        }
                        if (!generated)
                            Unsupported($"No alternate value for parameter '{op.Params[i].Name}' of type '{op.Params[i].TypeName}'.");
                    }
                    break;
                case AssignRoleTaskStmt assignTask:
                    if (on(DropApprovalRequirement) && assignTask.RolesExpr is SetLiteralExpr { Elements.Count: > 1 } roles)
                        foreach (var reduced in RemoveRole(roles))
                            yield return (DropApprovalRequirement, assignTask with { RolesExpr = reduced });
                    if (on(ChangeApprovalPayload) && assignTask.PayloadHashExpr is { } hash)
                    {
                        var type = DeclaredType(hash) ?? (hash is LiteralExpr { Value: int } ? "Int" : "Hash");
                        foreach (var value in Alternatives(hash, new FieldDecl("hash", type)))
                            yield return (ChangeApprovalPayload, assignTask with { PayloadHashExpr = value });
                    }
                    break;
                case EmitStmt emit when on(ChangeRecipient):
                    foreach (var target in Recipients(emit).Except(emit.Targets))
                    {
                        for (int i = 0; i < emit.Targets.Count; i++)
                        {
                            var targets = emit.Targets.ToArray();
                            targets[i] = target;
                            yield return (ChangeRecipient, emit with { Targets = targets });
                        }
                    }
                    break;
                case RequireStmt guard:
                    foreach (var (op, condition) in MutateGuard(guard.Condition, on))
                        yield return (op, guard with { Condition = condition });
                    break;
                case StashUntilStmt stash:
                    foreach (var (op, condition) in MutateGuard(stash.Condition, on))
                        yield return (op, stash with { Condition = condition });
                    break;
                case IfStmt branch:
                    foreach (var (op, condition) in MutateGuard(branch.Condition, on))
                        yield return (op, branch with { Condition = condition });
                    break;
            }
        }

        private IEnumerable<string> Recipients(EmitStmt emit)
        {
            var message = spec.Messages.FirstOrDefault(m => m.Name == emit.MsgType);
            if (message is null || message.Fields.Count != emit.Args.Count) yield break;
            foreach (var receiver in spec.Actors)
            {
                if (receiver.KeyBy is { } key && !message.Fields.Contains(key)) continue;
                if (receiver.Handlers.Any(h => h.HandlerKind == "message" && h.MsgType == emit.MsgType &&
                    (h.AllowedSources.Contains(actor.Name) || h.AllowedSources.Contains("*"))))
                    yield return receiver.Name;
            }
            foreach (var agent in spec.Agents.Where(a => a.Receives.Contains(emit.MsgType)))
                yield return agent.Name;
            yield return "External";
        }

        private string? DeclaredType(Expr expr) => expr switch
        {
            IdentExpr id when actor.KeyBy?.Name == id.Name => actor.KeyBy.TypeName,
            IdentExpr id => actor.StateFields.FirstOrDefault(f => f.Name == id.Name)?.TypeName,
            MemberExpr { Target: IdentExpr param } member when param.Name == handler.ParamName =>
                spec.Messages.FirstOrDefault(m => m.Name == handler.MsgType)?.Fields.FirstOrDefault(f => f.Name == member.Member)?.TypeName,
            _ => null
        };

        // Use the value's source field as well as the destination parameter: their names need not match.
        private IEnumerable<Expr> Alternatives(Expr original, FieldDecl parameter)
        {
            var source = original switch { MemberExpr m => m.Member, IdentExpr i => i.Name, _ => parameter.Name };
            var type = parameter.TypeName.TrimEnd('?');
            var names = new[] { source, parameter.Name, type }.Distinct();
            var bounds = spec.Verifications.SelectMany(v => names.SelectMany(n => v.Bounds.GetValueOrDefault(n) ?? []));
            IEnumerable<object> candidates = type switch
            {
                "Int" => [bounds.OfType<int>().DefaultIfEmpty(1).Max(), 0, 1],
                "Float" => [bounds.Where(x => x is int or double).Select(Convert.ToDouble).Where(double.IsFinite)
                    .DefaultIfEmpty(1d).Max(), 0d, 1d],
                "Bool" => [false, true],
                "Str" or "Hash" or "Id" => bounds.OfType<string>().Distinct().Skip(1).Concat(["__mutated__", "__other__"]),
                "Role" => spec.Roles.Select(r => r.Name),
                _ => spec.Enums.FirstOrDefault(e => e.Name == type)?.Values ?? []
            };
            var printed = AorgSyntax.Print(original);
            var limit = original is LiteralExpr || type is "Str" or "Hash" or "Id" ? 1 : 2;
            return candidates.Distinct().Where(c => original is not IdentExpr id || !id.Name.Equals(c))
                .Select(c => new LiteralExpr(c)).Where(e => AorgSyntax.Print(e) != printed).Take(limit);
        }

        private IEnumerable<(string Operator, Expr Replacement)> MutateGuard(Expr condition, Func<string, bool> on)
        {
            if (condition is UnaryExpr { Op: "!" } not)
            {
                foreach (var (op, operand) in MutateGuard(not.Operand, on))
                    yield return (op, not with { Operand = operand });
            }
            if (condition is not BinaryExpr b) yield break;
            if (b.Op is "&&" or "||" or "implies")
            {
                foreach (var (op, left) in MutateGuard(b.Left, on))
                    yield return (op, b with { Left = left });
                foreach (var (op, right) in MutateGuard(b.Right, on))
                    yield return (op, b with { Right = right });
            }
            if (on(DropApprovalRequirement) && b.Op is "in" or "subset_of" && DeclaredType(b.Right) == "Set<Role>")
                yield return (DropApprovalRequirement, new LiteralExpr(true));
            if (on(StaleRevision) && b.Op is "==" or "!=" &&
                (RevisionPair(b.Left, b.Right) || RevisionPair(b.Right, b.Left)))
                yield return (StaleRevision, new LiteralExpr(b.Op == "=="));
        }

        private bool RevisionPair(Expr incoming, Expr stored) =>
            incoming is MemberExpr && stored is IdentExpr id && actor.StateFields.Any(f => f.Name == id.Name) &&
            (DeclaredType(incoming), DeclaredType(stored)) is ("Int", "Int") or ("Hash", "Hash" or "Str") or ("Str", "Hash");

        private bool Outbox(ActorStmt stmt) => stmt is EmitStmt or AssignRoleTaskStmt or EscalateStmt
            or AppendMemoryStmt or CurateMemoryStmt || IsIrreversible(stmt);

        public bool Dependent(ActorStmt first, ActorStmt second)
        {
            if (Outbox(first) && Outbox(second))
                return AorgSyntax.Print(first) != AorgSyntax.Print(second);
            if (first is not AssignStmt write || !actor.StateFields.Any(f => f.Name == write.TargetField)) return false;
            IReadOnlyList<Expr> inputs = second switch
            {
                LetCallStmt call when IsIrreversible(call) => call.Args,
                EmitStmt emit => emit.Args,
                AssignRoleTaskStmt rt => rt.Args.Append(rt.RolesExpr).Concat(rt.PayloadHashExpr is null ? [] : [rt.PayloadHashExpr]).ToList(),
                AppendMemoryStmt append => [append.EntryExpr],
                CurateMemoryStmt curate => [curate.EntryExpr],
                _ => []
            };
            return inputs.SelectMany(AorgSyntax.ReferencedPaths).Contains(new IdentExpr(write.TargetField));
        }
    }
}
