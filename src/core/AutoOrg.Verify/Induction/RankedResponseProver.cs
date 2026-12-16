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
        if (RankedResponseFragment.UnsupportedReason(spec, rule, ranking) is { } unsupported)
            return (InductionStatus.Unsupported, unsupported);
        var actor = spec.Actors.Single();
        var keyField = actor.KeyBy!;
        var progress = ranking.FairDelivery;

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

        Refute(Smt.Or(Smt.Not(Inv(initial)), Pending(initial)), "initial state must satisfy all local invariants and have no pending response");
        var pending = Pending(pre);
        var reachable = Smt.And(Inv(pre), Smt.Implies(pending, Natural(pre)));

        foreach (var handler in actor.Handlers)
        {
            bool consumes = handler.MsgType == progress;
            var message = spec.Messages.Single(m => m.Name == handler.MsgType);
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
}
