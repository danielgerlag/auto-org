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
        Assert.Equal("250", sent.Payload["amount"]);
        Assert.Equal(14, emit.Location?.Line); // world_emit line

        var handle = trace[1];
        Assert.Equal("PayActor", handle.Node);
        Assert.Equal("Pay", handle.Consumed?.Type);
        Assert.Equal(6, handle.Location?.Line);
        Assert.Contains(handle.Changes!, c => c is { Path: "PayActor[T1].paid", Before: "false", After: "true", Kind: "changed" });
        Assert.Contains(handle.Changes!, c => c is { Path: "PayActor[T1].amount", Before: "0", After: "250" });
        Assert.Contains(handle.Changes!, c => c.Path == "mailbox" && c.Kind == "removed");
        Assert.Equal("true", handle.State!.Actors["PayActor"]["T1"]["paid"]);

        var guard = Assert.Single(handle.Guards!);
        Assert.Equal(("require", "ev.amount <= 500", true), (guard.Kind, guard.Expression, guard.Passed));
        Assert.Equal("250", guard.Bindings["ev.amount"]);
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
        Assert.Equal("250", guard.Bindings["ev.amount"]);
        Assert.DoesNotContain(blocked.Changes!, c => c.Path.StartsWith("PayActor[", StringComparison.Ordinal));
    }

    // Captured TLC 2.18 output for GuardDemo (emitted by TlaEmitter: note the `u_approvals` field mangling).
    private const string TlcSafetyOutput = """
        TLC2 Version 2.18 of Day Month 20?? (rev: 8a2b2a2)
        Running breadth-first search Model-Checking with fp 22 and seed 4242 with 8 workers on 8 cores with 7282MB heap and 64MB offheap memory [pid: 31337] (Linux 6.8.0 amd64, Eclipse Adoptium 21.0.2 x86_64, MSBDiskFPSet, DiskStateQueue).
        Parsing file /tmp/aorg-tlc-GuardDemo/GuardDemo_V.tla
        Semantic processing of module GuardDemo_V
        Starting... (2026-12-14 10:00:00)
        Computing initial states...
        Finished computing initial states: 1 distinct state generated at 2026-12-14 10:00:00.
        Error: Invariant Inv_ManagerOver100 is violated.
        Error: The behavior up to this point is:
        State 1: <Initial predicate>
        /\ mailboxes = {}
        /\ approvals = {}
        /\ escalated = {}
        /\ worldFired = {}
        /\ agentSteps = 0
        /\ correlationCostCents = 0
        /\ correlationTokens = 0
        /\ actor_PayActor = ("T1" :> [paid |-> FALSE, amount |-> 0, u_approvals |-> {}])

        State 2: <World_1_Customer_Pay_Step line 24, col 3 to line 28, col 112 of module GuardDemo_V>
        /\ mailboxes = { [ src |-> "Customer",
            dst |-> "PayActor",
            type |-> "Pay",
            key |-> "T1",
            payload |-> [id |-> "T1", amount |-> 250] ] }
        /\ approvals = {}
        /\ escalated = {}
        /\ worldFired = {1}
        /\ agentSteps = 0
        /\ correlationCostCents = 0
        /\ correlationTokens = 0
        /\ actor_PayActor = ("T1" :> [paid |-> FALSE, amount |-> 0, u_approvals |-> {}])

        State 3: <Actor_PayActor_H0_Pay_Step line 31, col 3 to line 49, col 87 of module GuardDemo_V>
        /\ mailboxes = {}
        /\ approvals = {}
        /\ escalated = {}
        /\ worldFired = {1}
        /\ agentSteps = 0
        /\ correlationCostCents = 0
        /\ correlationTokens = 0
        /\ actor_PayActor = ("T1" :> [paid |-> TRUE, amount |-> 250, u_approvals |-> {}])

        5 states generated, 4 distinct states found, 1 states left on queue.
        The depth of the complete state graph search is 3.
        Finished in 00s at (2026-12-14 10:00:00)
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
        Assert.Equal("emit Pay(id=T1, amount=250) -> PayActor", cx.Steps[0].Action);
        Assert.Equal(14, cx.Steps[0].Location?.Line);

        var handle = cx.Steps[1];
        Assert.Equal("PayActor[T1]", handle.Principal);
        Assert.StartsWith("on Pay from Customer", handle.Action);
        Assert.Equal("PayActor", handle.Node);
        Assert.Equal(6, handle.Location?.Line);
        Assert.Contains(handle.Changes!, c => c is { Path: "PayActor[T1].paid", Before: "false", After: "true" });

        // Same `.aorg`-level state as the BFS checker reports for the same step (field names unmangled).
        var bfs = OrgModelChecker.Verify(spec, verify).CounterexampleTrace![1];
        Assert.Equal(
            bfs.State!.Actors["PayActor"]["T1"].OrderBy(kv => kv.Key),
            handle.State!.Actors["PayActor"]["T1"].OrderBy(kv => kv.Key));
        Assert.Equal("ManagerOver100", TlcTraceParser.Parse(TlcSafetyOutput)!.AorgProperty);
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
        Assert.Equal(0, cx.LoopBackToStep);
        Assert.Equal(2, cx.Steps.Count);
        Assert.Equal("{\"a\", \"b\"}", cx.InitialState!.Actors["A"]["K1"]["tags"]);
        Assert.Equal("-1", cx.InitialState.Actors["A"]["K1"]["n"]);
        Assert.Contains(cx.Steps[0].Changes!, c => c is { Path: "A[K1].n", Before: "-1", After: "3" });
        Assert.Equal("<<{k: \"K1\"}, {k: \"K2\"}>>", cx.Steps[0].State!.Globals["queue"]);
        Assert.StartsWith("cycle", cx.Steps[1].Action);
        Assert.Null(TlcTraceParser.Parse("Model checking completed. No error has been found."));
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
