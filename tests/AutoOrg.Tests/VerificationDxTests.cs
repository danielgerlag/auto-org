using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Tier-4 verification DX: structured counterexamples, TLC trace mapping, and spec mutation testing.</summary>
public sealed class VerificationDxTests
{
    // Line numbers matter: the handler is on line 6, its `require` on line 7, the invariant on line 15.
    private const string GuardDemo = """
        org GuardDemo version "1.0" {
          msg Pay(id: Id, amount: Int)
          role Manager { sla: 1h on_timeout -> default_reject }
          actor PayActor keyed_by(id: Id) {
            state { paid: Bool = false  amount: Int = 0  approvals: Set<Str> = {} }
            on ev: Pay from Customer {
              require ev.amount <= 500
              amount = ev.amount
              paid = true
            }
          }
          verify V {
            bounds { Id: {"T1"} amount: {50, 250} MaxMailboxes: {3} MaxAgentSteps: {1} }
            world_emit Customer : Pay -> PayActor
            invariant ManagerOver100: always forall p in PayActor: (p.paid && p.amount > 100) implies (Manager in p.approvals)
          }
        }
        """;

    [Fact]
    public void BfsCounterexample_CarriesStateDiffGuardsAndSourceLocations()
    {
        var spec = AorgParser.Parse(GuardDemo);
        var verify = spec.Verifications[0];
        var rep = OrgModelChecker.Verify(spec, verify);

        Assert.False(rep.Passed);
        var trace = rep.CounterexampleTrace!;
        Assert.Equal(2, trace.Count);

        var emit = trace[0];
        Assert.Equal("Customer", emit.Node);
        var sent = Assert.Single(emit.Sent!);
        Assert.Equal(("Customer", "PayActor", "Pay"), (sent.Sender, sent.Target, sent.Type));
        Assert.Equal("101", sent.Payload["amount"]); // smallest auto-derived value past the invariant's `amount > 100` boundary
        Assert.Equal(14, emit.Location?.Line); // world_emit line

        var handle = trace[1];
        Assert.Equal("PayActor", handle.Node);
        Assert.Equal("Pay", handle.Consumed?.Type);
        Assert.Equal(6, handle.Location?.Line);
        Assert.Contains(handle.Changes!, c => c is { Path: "PayActor[T1].paid", Before: "false", After: "true", Kind: "changed" });
        Assert.Contains(handle.Changes!, c => c is { Path: "PayActor[T1].amount", Before: "0", After: "101" });
        Assert.Contains(handle.Changes!, c => c.Path == "mailbox" && c.Kind == "removed");
        Assert.Equal("true", handle.State!.Actors["PayActor"]["T1"]["paid"]);

        var guard = Assert.Single(handle.Guards!);
        Assert.Equal(("require", "ev.amount <= 500", true), (guard.Kind, guard.Expression, guard.Passed));
        Assert.Equal("101", guard.Bindings["ev.amount"]);
        Assert.Equal((7, 7), (guard.Location!.Line, guard.Location.Column));

        var why = OrgModelChecker.ExplainViolation(spec, verify, rep)!;
        Assert.Equal("PayActor[T1]", why.Instance);
        Assert.Equal(15, why.Location?.Line);
        Assert.Equal("true", why.Bindings["p.paid"]);
        Assert.Equal("{}", why.Bindings["p.approvals"]);
        Assert.Equal("0", OrgModelChecker.InitialTraceState(spec, verify).Actors["PayActor"]["T1"]["amount"]);
    }

    [Fact]
    public void BlockedGuard_IsReportedAsTheReasonForANoOpStep()
    {
        var src = GuardDemo
            .Replace("require ev.amount <= 500", "require ev.amount <= 100")
            .Replace("amount: {50, 250}", "amount: {250}")
            .Replace("invariant ManagerOver100: always forall p in PayActor: (p.paid && p.amount > 100) implies (Manager in p.approvals)",
                     "temporal EventuallyPaid: eventually forall p in PayActor: p.paid");
        var spec = AorgParser.Parse(src);
        var rep = OrgModelChecker.Verify(spec, spec.Verifications[0]);

        Assert.False(rep.Passed);
        Assert.Equal("TemporalLiveness", rep.FailureKind);
        var blocked = rep.CounterexampleTrace!.Last(s => s.Node == "PayActor");
        var guard = Assert.Single(blocked.Guards!);
        Assert.False(guard.Passed);
        Assert.Equal("101", guard.Bindings["ev.amount"]); // The first blocked value can now be sent twice.
        Assert.DoesNotContain(blocked.Changes!, c => c.Path.StartsWith("PayActor[", StringComparison.Ordinal));
    }

    // Captured TLC 2.19 output for GuardDemo, emitted by TlaEmitter (`aorg verify --emit-tla`, then TLC with -workers 1):
    // the bag mailbox, auto-derived payload domains (amount 101) and `u_approvals` field mangling.
    private const string TlcSafetyOutput = """
        TLC2 Version 2.19 of 08 August 2024 (rev: 5a47802)
        Error: Invariant Inv_ManagerOver100 is violated.
        Error: The behavior up to this point is:
        State 1: <Initial predicate>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ actor_PayActor = [T1 |-> [paid |-> FALSE, amount |-> 0, u_approvals |-> {}]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {}
        /\ mailboxes = << >>

        State 2: <World_3_Customer_Pay_Step line 50, col 3 to line 55, col 108 of module GuardDemo_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ actor_PayActor = [T1 |-> [paid |-> FALSE, amount |-> 0, u_approvals |-> {}]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {3}
        /\ mailboxes = ( [ payload |-> [amount |-> 101, id |-> "T1"],
            src |-> "Customer",
            dst |-> "PayActor",
            key |-> "T1",
            type |-> "Pay" ] :>
              1 )

        State 3: <Actor_PayActor_H0_Pay_Step line 83, col 3 to line 104, col 130 of module GuardDemo_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ actor_PayActor = [T1 |-> [paid |-> TRUE, amount |-> 101, u_approvals |-> {}]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {3}
        /\ mailboxes = << >>

        36 states generated, 30 distinct states found, 24 states left on queue.
        The depth of the complete state graph search is 3.
        The average outdegree of the complete state graph is 6 (minimum is 5, the maximum 7 and the 95th percentile is 7).
        Finished in 01s at (2026-12-14 15:29:52)
        """;

    [Fact]
    public void TlcErrorTrace_IsMappedBackToAorgStepsMatchingBfs()
    {
        var spec = AorgParser.Parse(GuardDemo);
        var verify = spec.Verifications[0];
        var cx = TlcTraceParser.Parse(TlcSafetyOutput, spec, verify)!;

        Assert.Equal("Inv_ManagerOver100", cx.ViolatedProperty);
        Assert.Equal("ManagerOver100", cx.AorgProperty);
        Assert.Equal("SafetyInvariant", cx.FailureKind);
        Assert.Equal(2, cx.Steps.Count);

        Assert.Equal("World:Customer", cx.Steps[0].Principal);
        Assert.Equal("emit Pay(amount=101, id=T1) -> PayActor", cx.Steps[0].Action);
        Assert.Equal(14, cx.Steps[0].Location?.Line);

        var handle = cx.Steps[1];
        Assert.Equal("PayActor[T1]", handle.Principal);
        Assert.StartsWith("on Pay from Customer", handle.Action);
        Assert.Equal("PayActor", handle.Node);
        Assert.Equal(6, handle.Location?.Line);
        Assert.Contains(handle.Changes!, c => c is { Path: "PayActor[T1].paid", Before: "false", After: "true" });

        Assert.Empty(handle.State!.Mailbox);
        Assert.Equal("{}", handle.State.Globals["timers"]);

        // Same `.aorg`-level state as the BFS checker reports for the same step (field names unmangled).
        var bfs = OrgModelChecker.Verify(spec, verify).CounterexampleTrace![1];
        Assert.Equal(
            bfs.State!.Actors["PayActor"]["T1"].OrderBy(kv => kv.Key),
            handle.State.Actors["PayActor"]["T1"].OrderBy(kv => kv.Key));
        Assert.Equal("ManagerOver100", TlcTraceParser.Parse(TlcSafetyOutput)!.AorgProperty);
    }

    [Fact]
    public void TlcViolations_MapToTheExactProperty_BeforeSuffixMatches()
    {
        // `Over100` is declared first and is a `_`-suffix of `Manager_Over100`.
        var spec = AorgParser.Parse(GuardDemo.Replace(
            "invariant ManagerOver100:",
            "invariant Over100: always forall p in PayActor: p.amount >= 0\n    invariant Manager_Over100:"));
        var verify = spec.Verifications[0];
        var output = TlcSafetyOutput.Replace("Inv_ManagerOver100", "Inv_Manager_Over100");
        Assert.Equal("Manager_Over100", TlcTraceParser.Parse(output, spec, verify)!.AorgProperty);
        var swapped = TlcSafetyOutput.Replace("Inv_ManagerOver100", "Inv_Over100");
        Assert.Equal("Over100", TlcTraceParser.Parse(swapped, spec, verify)!.AorgProperty);

        var mailbox = TlcTraceParser.Parse(TlcSafetyOutput.Replace("Inv_ManagerOver100", "Inv_MailboxLimitExceeded"), spec, verify)!;
        Assert.Equal("MailboxLimitExceeded", mailbox.FailureKind);
        Assert.Null(mailbox.AorgProperty);
    }

    [Fact]
    public void TlcLivenessLasso_AndNestedValues_AreParsed()
    {
        const string output = """
            Error: Temporal properties were violated.

            Error: The following behavior constitutes a counter-example:

            State 1: <Initial predicate>
            /\ queue = <<>>
            /\ actor_A = ("K1" :> [n |-> -1, tags |-> {"b", "a"}] @@ "K2" :> [n |-> 0, tags |-> {}])

            State 2: <Next line 10, col 1 to line 12, col 30 of module M>
            /\ queue = <<[k |-> "K1"], [k |-> "K2"]>>
            /\ actor_A = ("K1" :> [n |-> 3, tags |-> {"a", "b"}] @@ "K2" :> [n |-> 0, tags |-> {}])

            State 3: Back to state 1: <Next line 10, col 1 to line 12, col 30 of module M>
            """;
        var cx = TlcTraceParser.Parse(output)!;

        Assert.Equal("TemporalLiveness", cx.FailureKind);
        Assert.Equal(0, cx.LoopStartIndex);
        Assert.Equal(2, cx.Steps.Count);
        Assert.Equal("{\"a\", \"b\"}", cx.InitialState!.Actors["A"]["K1"]["tags"]);
        Assert.Equal("-1", cx.InitialState.Actors["A"]["K1"]["n"]);
        Assert.Contains(cx.Steps[0].Changes!, c => c is { Path: "A[K1].n", Before: "-1", After: "3" });
        Assert.Equal("<<{k: \"K1\"}, {k: \"K2\"}>>", cx.Steps[0].State!.Globals["queue"]);
        Assert.Equal(cx.InitialState.Actors["A"]["K1"]["n"], cx.Steps[1].State!.Actors["A"]["K1"]["n"]);
        Assert.Null(TlcTraceParser.Parse("Model checking completed. No error has been found."));

        // TLC releases since 2026.12 name the violated property; it is still a liveness lasso.
        var named = TlcTraceParser.Parse(output.Replace("Temporal properties were violated", "Temporal property Prop_Live was violated"))!;
        Assert.Equal("TemporalLiveness", named.FailureKind);
        Assert.Equal(0, named.LoopStartIndex);
    }

    private const string PingPong = """
        org PingPong version "1.0" {
          msg Ping(id: Id)
          msg Pong(id: Id)
          msg Stray(id: Id)
          actor A keyed_by(id: Id) {
            state { done: Bool = false  n: Int = 0 }
            on p: Ping from Starter {
              n = 1
              emit Pong(p.id) -> B
            }
            on p: Ping from B {
              emit Pong(p.id) -> B
            }
          }
          actor B {
            state { seen: Int = 0 }
            on q: Pong from A {
              emit Ping(q.id) -> A
            }
          }
          verify V {
            bounds { Id: {"T1"} MaxMailboxes: {3} }
            world_emit Starter : Ping -> A
            world_emit Starter : Stray -> B
            temporal EventuallyDone: eventually forall a in A: a.done
          }
        }
        """;

    // Captured TLC 2.19 liveness counterexample for PingPong: a lasso closed by "Back to state 5: <action>",
    // a singleton actor (`__singleton__` key), a dropped unhandled message, and multi-line bag mailboxes.
    private const string TlcLassoOutput = """
        Error: Temporal properties were violated.

        Error: The following behavior constitutes a counter-example:

        State 1: <Initial predicate>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ stepParity = 0
        /\ actor_A = [T1 |-> [done |-> FALSE, n |-> 0]]
        /\ actor_B = [__singleton__ |-> [seen |-> 0]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {}
        /\ mailboxes = << >>

        State 2: <World_1_Starter_Stray_Step line 35, col 3 to line 39, col 142 of module PingPong_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ stepParity = 1
        /\ actor_A = [T1 |-> [done |-> FALSE, n |-> 0]]
        /\ actor_B = [__singleton__ |-> [seen |-> 0]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {1}
        /\ mailboxes = ( [ payload |-> [id |-> "T1"],
            src |-> "Starter",
            dst |-> "B",
            key |-> "__singleton__",
            type |-> "Stray" ] :>
              1 )

        State 3: <Actor_B_Drop_Step line 110, col 3 to line 115, col 156 of module PingPong_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ stepParity = 0
        /\ actor_A = [T1 |-> [done |-> FALSE, n |-> 0]]
        /\ actor_B = [__singleton__ |-> [seen |-> 0]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {1}
        /\ mailboxes = << >>

        State 4: <World_0_Starter_Ping_Step line 28, col 3 to line 32, col 142 of module PingPong_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ stepParity = 1
        /\ actor_A = [T1 |-> [done |-> FALSE, n |-> 0]]
        /\ actor_B = [__singleton__ |-> [seen |-> 0]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {0, 1}
        /\ mailboxes = ( [ payload |-> [id |-> "T1"],
            src |-> "Starter",
            dst |-> "A",
            key |-> "T1",
            type |-> "Ping" ] :>
              1 )

        State 5: <Actor_A_H0_Ping_Step line 43, col 3 to line 60, col 132 of module PingPong_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ stepParity = 0
        /\ actor_A = [T1 |-> [done |-> FALSE, n |-> 1]]
        /\ actor_B = [__singleton__ |-> [seen |-> 0]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {0, 1}
        /\ mailboxes = ( [ payload |-> [id |-> "T1"],
            src |-> "A",
            dst |-> "B",
            key |-> "__singleton__",
            type |-> "Pong" ] :>
              1 )

        State 6: <Actor_B_H0_Pong_Step line 82, col 3 to line 98, col 130 of module PingPong_V>
        /\ approvals = {}
        /\ agentSteps = 0
        /\ stepParity = 1
        /\ actor_A = [T1 |-> [done |-> FALSE, n |-> 1]]
        /\ actor_B = [__singleton__ |-> [seen |-> 0]]
        /\ correlationTokens = 0
        /\ escalated = {}
        /\ correlationCostCents = 0
        /\ worldFired = {0, 1}
        /\ mailboxes = ( [ payload |-> [id |-> "T1"],
            src |-> "B",
            dst |-> "A",
            key |-> "T1",
            type |-> "Ping" ] :>
              1 )

        Back to state 5: <Actor_A_H1_Ping_Step line 63, col 3 to line 79, col 130 of module PingPong_V>

        Finished checking temporal properties in 00s at 2026-12-14 15:30:36
        21 states generated, 12 distinct states found, 0 states left on queue.
        Finished in 01s at (2026-12-14 15:30:36)
        """;

    [Fact]
    public void TlcLasso_OnBagMailboxes_MapsToAorgStepsLikeBfs()
    {
        var spec = AorgParser.Parse(PingPong);
        var verify = spec.Verifications[0];
        var cx = TlcTraceParser.Parse(TlcLassoOutput, spec, verify)!;

        Assert.Equal("TemporalLiveness", cx.FailureKind);
        Assert.Equal("EventuallyDone", cx.AorgProperty);
        Assert.Equal(6, cx.Steps.Count);
        Assert.Equal(4, cx.LoopStartIndex);

        Assert.Equal(("World:Starter", "emit Stray(id=T1) -> B"), (cx.Steps[0].Principal, cx.Steps[0].Action));
        Assert.Equal(("B", "drop unhandled Stray"), (cx.Steps[1].Principal, cx.Steps[1].Action));
        Assert.Equal("Stray", cx.Steps[1].Consumed?.Type);
        Assert.Equal("B[__singleton__]", cx.Steps[4].Principal);
        Assert.StartsWith("on Pong from A", cx.Steps[4].Action);
        Assert.Equal("0", cx.Steps[4].State!.Actors["B"]["__singleton__"]["seen"]);

        // The closing step is the real transition TLC printed after "Back to state 5": it returns to state 5.
        var closing = cx.Steps[^1];
        Assert.Equal("A[T1]", closing.Principal);
        Assert.StartsWith("on Ping from B", closing.Action);
        Assert.Equal(cx.Steps[3].State!.Mailbox.Single().ToString(), closing.State!.Mailbox.Single().ToString());
        Assert.Equal(11, closing.Location?.Line);

        var bfs = OrgModelChecker.Verify(spec, verify);
        Assert.Equal("TemporalLiveness", bfs.FailureKind);
        Assert.NotNull(bfs.LoopStartIndex);
        var trace = bfs.CounterexampleTrace!;
        // The historical TLC trace has one ping stream; both fresh starts must now fire before a fair loop.
        Assert.Equal(2, trace.Count(s => s.Event is WorldInputEvent { Message.MsgType: "Ping" }));
        Assert.Equal(2, trace[^1].State!.Mailbox.Count);
        Assert.Equal(trace[bfs.LoopStartIndex.Value].PreviousState!.Mailbox.Select(m => m.ToString()).Order(),
            trace[^1].State!.Mailbox.Select(m => m.ToString()).Order());
    }

    private const string MutationDemo = """
        org MutationDemo version "1.0" {
          msg Pay(id: Id, amount: Int)
          actor Ledger keyed_by(id: Id) {
            state { amount: Int = 0 }
            on ev: Pay from Customer {
              require ev.amount <= 100
              require ev.amount >= 0
              amount = ev.amount
            }
          }
          verify V {
            bounds { Id: {"T1"} amount: {50, 250} MaxMailboxes: {3} MaxAgentSteps: {1} }
            world_emit Customer : Pay -> Ledger
            invariant Capped: always forall l in Ledger: l.amount <= 100
          }
        }
        """;

    [Fact]
    public void MutationOperators_MutateOnlyImplementation()
    {
        var spec = AorgParser.Parse(MutationDemo);
        var mutants = SpecMutator.Generate(spec);

        var byOp = mutants.GroupBy(m => m.Operator).ToDictionary(g => g.Key, g => g.Select(m => m.Mutated).ToList());
        Assert.Equal(2, byOp[SpecMutator.DropRequire].Count);
        Assert.Equal(["ev.amount < 100", "ev.amount > 0"], byOp[SpecMutator.RelationalBoundary]);
        Assert.Equal(["ev.amount >= 100", "ev.amount <= 0"], byOp[SpecMutator.RelationalInvert]);
        Assert.Equal(["101", "99", "1", "-1"], byOp[SpecMutator.OffByOne]);
        Assert.Single(byOp[SpecMutator.DropAssign]);
        Assert.All(mutants, m => Assert.Same(spec.Verifications, m.Spec.Verifications));
        Assert.All(mutants, m => Assert.NotNull(m.Location));

        var only = SpecMutator.Generate(spec, new HashSet<string> { SpecMutator.DropRequire });
        Assert.All(only, m => Assert.Equal(SpecMutator.DropRequire, m.Operator));
    }

    [Fact]
    public void MutationTesting_KillsMutantsTheInvariantGuards_AndFlagsSurvivors()
    {
        var spec = AorgParser.Parse(MutationDemo);
        var report = MutationTester.Run(spec, new MutationOptions(Operators: new HashSet<string> { SpecMutator.DropRequire }));

        Assert.True(report.BaselinePassed);
        var dropCap = report.Outcomes.Single(o => o.Mutant.Original == "require ev.amount <= 100");
        Assert.Equal("killed", dropCap.Status);
        Assert.Equal("V.Capped", dropCap.KilledBy);
        Assert.Equal(6, dropCap.Mutant.Location?.Line);

        // `require ev.amount >= 0` has no teeth: bounds never send a negative amount and no property needs it.
        var dropNonNeg = report.Outcomes.Single(o => o.Mutant.Original == "require ev.amount >= 0");
        Assert.Equal("survived", dropNonNeg.Status);
        Assert.NotNull(dropNonNeg.Hint);
        Assert.Equal(50.0, report.Score);

        var broken = AorgParser.Parse(MutationDemo.Replace("require ev.amount <= 100", "require ev.amount <= 1000"));
        var noBaseline = MutationTester.Run(broken);
        Assert.False(noBaseline.BaselinePassed);
        Assert.Empty(noBaseline.Outcomes);
    }
}
