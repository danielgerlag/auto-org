using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>
/// A pending key satisfies P and !Q, has a natural rank, and owns at least one fresh,
/// deliverable self-message. Only the progress handler can consume that message.
/// Every such consumption discharges Q or strictly decreases and restores the queue
/// invariant. Per-key weak fairness then rules out an infinite pending suffix.
/// </summary>
internal static class RankedResponseProver
{
    public static (InductionStatus, string) Check(OrgSpec spec, VerifyDecl verify, ResponseAssertion rule,
        ResponseRanking ranking, SmtSession solver, SmtProofArtifacts? artifacts)
    {
        if (spec.Actors is not [var actor] || spec.Agents.Count != 0 || spec.Roles.Count != 0 || spec.Domains.Count != 0 ||
            actor.IsReentrant || actor.IsStateless || actor.KeyBy is not { TypeName: "Id" } keyField ||
            actor.Handlers.Any(h => h.HandlerKind != "message" || h.IsReentrant) ||
            actor.Handlers.DistinctBy(h => h.MsgType).Count() != actor.Handlers.Count ||
            actor.StateFields.Any(f => f.TypeName is not ("Int" or "Bool") || f.Name == keyField.Name) ||
            actor.StateFields.DistinctBy(f => f.Name).Count() != actor.StateFields.Count)
            return (InductionStatus.Unsupported, "Expected one stateful Id-keyed actor with Int/Bool state, one atomic handler per message and no agents, roles or domains.");

        var progress = ranking.FairDelivery;
        if (spec.Messages.Single(m => m.Name == progress).Fields is not [var progressKey] || progressKey != keyField)
            return (InductionStatus.Unsupported, $"Progress message {progress} must carry only the actor key '{keyField.Name}: Id'.");

        var invariants = spec.Verifications.SelectMany(v => v.Invariants).Where(i => i.TargetCollection == actor.Name).ToList();
        var script = new SmtScript();
        var enc = new SymbolicEncoder(spec, script);
        var initial = enc.InitialState(actor);
        var pre = enc.FreshState(actor, "pre");
        var key = enc.Fresh(SSort.Str, "key");
        var checks = new List<(string Goal, string Reason)>();

        string Inv(IReadOnlyDictionary<string, SVal> state) =>
            Smt.And(invariants.Select(i => enc.EncodeStatePredicate(i.Predicate, i.QuantifierVar, state)).ToArray());
        string Pending(IReadOnlyDictionary<string, SVal> state) =>
            Smt.And(enc.EncodeStatePredicate(rule.Trigger, rule.QuantifierVar, state),
                Smt.Not(enc.EncodeStatePredicate(rule.Response, rule.QuantifierVar, state)));
        string Natural(IReadOnlyDictionary<string, SVal> state) => $"(bvsge {state[ranking.Field].Term} {Smt.Zero})";

        void Refute(string bad, string reason)
        {
            var goal = script.Fresh("bad", "Bool");
            script.Assert(Smt.Implies(goal, bad));
            checks.Add((goal, reason));
        }

        foreach (var predicate in invariants.Select(i => i.Predicate).Append(rule.Trigger).Append(rule.Response))
            CheckExpression(predicate, inTurn: false);
        Refute(Smt.Or(Smt.Not(Inv(initial)), Pending(initial)), "initial state must satisfy all local invariants and have no pending response");
        var pending = Pending(pre);
        var reachable = Smt.And(Inv(pre), Smt.Implies(pending, Natural(pre)));

        foreach (var handler in actor.Handlers)
        {
            bool consumes = handler.MsgType == progress;
            if (spec.Messages.Where(m => m.Name == handler.MsgType).ToList() is not [var message] ||
                message.Fields.DistinctBy(f => f.Name).Count() != message.Fields.Count ||
                !message.Fields.Contains(keyField) || message.Fields.Any(f => f != keyField && f.TypeName is not ("Int" or "Bool")) ||
                handler.ParamName == keyField.Name || actor.StateFields.Any(f => f.Name == handler.ParamName) ||
                (consumes && (handler.AllowedSources is not [var sender] || sender != actor.Name)))
                return (InductionStatus.Unsupported, $"Expected typed keyed inputs and a key-only self-message for {progress}; check {handler.MsgType}.");

            CheckBody(handler.Body, actor, progress);
            var payload = enc.FreshPayload(message, handler.MsgType);
            script.Assert($"(= {key.Term} {payload.Fields![keyField.Name].Term})");
            var run = enc.RunHandler(actor, handler, pre, key, payload, "true", handler.MsgType, null, pruneAborts: false);
            var post = run.Final.Fields;
            var after = Pending(post);
            var done = enc.EncodeStatePredicate(rule.Response, rule.QuantifierVar, post);
            var order = consumes ? "bvslt" : "bvsle";
            var decreases = $"({order} {post[ranking.Field].Term} {pre[ranking.Field].Term})";
            var sends = Smt.Or(run.Emits.Select(e => Smt.And(e.PathCondition, $"(= {key.Term} {e.Payload[keyField.Name].Term})")));

            void Require(string condition, string reason) =>
                Refute(Smt.And(reachable, Smt.Not(condition)), $"{handler.MsgType}: {reason}");

            Require(Smt.Not(Smt.Or(run.Aborts, run.Untrusted)), "turn may abort or have unmodelled effects");
            Require(Inv(post), "local invariants might not be preserved");
            Require(Smt.Implies(after, Natural(post)), "pending rank might be negative");
            Require(Smt.Implies(pending, Smt.Or(done, Smt.And(after, decreases))),
                consumes ? "must discharge or strictly decrease while keeping the trigger" : "may lose the trigger or increase the pending rank");
            // Interference cannot consume the outstanding envelope. A newly opened
            // obligation, or one whose envelope was consumed, needs a fresh one.
            Require(Smt.Implies(after, consumes ? sends : Smt.Or(pending, sends)), $"missing same-key {progress} emission");
        }

        artifacts?.Add("ranked_response", [$"{verify.Name}.{rule.Name}"], actor.Name, script, [],
            Smt.Or(checks.Select(check => check.Goal)));
        solver.Reset();
        solver.Send(script.Flush());
        if (solver.CheckSat() != SmtSat.Sat)
            return (InductionStatus.Unknown, "Could not establish consistency of the ranked encoding.");
        foreach (var (goal, reason) in checks)
        {
            var result = solver.CheckSat([goal]);
            if (result != SmtSat.Unsat)
                return (result == SmtSat.Sat ? InductionStatus.NotInductive : InductionStatus.Unknown, reason);
        }
        if (!OrgModelChecker.WitnessRankedStart(spec, verify, actor, rule, progress))
            return (InductionStatus.Unknown, $"No one-input witness of a pending response with queued {progress} in the declared world.");
        return (InductionStatus.Proved, $"Rank {rule.QuantifierVar}.{ranking.Field} is nonnegative while pending; " +
            $"under reliable per-key fair_delivery {progress}, each enabled self-delivery strictly decreases it or discharges the response.");
    }

    // RunHandler normally assumes a successful require/stash and prunes failed turns.
    // Admit only total-definition encodings here, with overflow exposed as an obligation.
    private static void CheckBody(IReadOnlyList<ActorStmt> body, ActorDecl actor, string progress)
    {
        foreach (var statement in body)
        {
            switch (statement)
            {
                case AssignStmt { SetAdd: false } assignment when actor.StateFields.Any(f => f.Name == assignment.TargetField):
                    CheckExpression(assignment.Value, inTurn: true);
                    break;
                case IfStmt branch:
                    CheckExpression(branch.Condition, inTurn: true);
                    CheckBody(branch.ThenBranch, actor, progress);
                    CheckBody(branch.ElseBranch, actor, progress);
                    break;
                case EmitStmt { Args: [var arg], Targets: [var target] } emit
                    when emit.MsgType == progress && target == actor.Name &&
                         (arg is IdentExpr id && id.Name == actor.KeyBy!.Name ||
                          arg is MemberExpr { Target: IdentExpr } member && member.Member == actor.KeyBy!.Name):
                    break;
                default:
                    throw new EncodingUnsupportedException($"Unsupported {statement.GetType().Name}: expected state assignments, if, or a same-key {progress} self-emission.");
            }
        }
    }

    private static void CheckExpression(Expr expr, bool inTurn)
    {
        switch (expr)
        {
            case LiteralExpr { Value: int or bool } or MemberExpr { Target: IdentExpr }:
            case IdentExpr when inTurn:
            case UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int } }:
                return;
            case UnaryExpr { Op: "!" } unary:
                CheckExpression(unary.Operand, inTurn);
                return;
            case BinaryExpr binary when binary.Op is "&&" or "||" or "implies" or "==" or "!=" or "<" or "<=" or ">" or ">=" ||
                                        inTurn && binary.Op is "+" or "-":
                CheckExpression(binary.Left, inTurn);
                CheckExpression(binary.Right, inTurn);
                return;
            default:
                throw new EncodingUnsupportedException($"Unsupported ranked expression: {AorgExprPrinter.Print(expr)}");
        }
    }
}
