using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ActionMutationTests
{
    private static readonly string Examples = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..", "examples"));
    private static readonly string Desk = Path.Combine(Examples, "SimpleSupportDesk", "desk.aorg");

    [Fact]
    public void LegacyShipment_CanDuplicateAndReorderWithoutGuessingArgumentTypes()
    {
        var spec = AorgParser.ParseFile(Path.Combine(Examples, "EnterpriseOrderFlow", "order-flow.aorg"));
        var shipping = spec.Tools.Single(t => t.Name == "ShippingApi");
        var legacy = shipping with { OpDecls = [shipping.OpDecls.Single() with { Params = [] }] };
        spec = spec with { Tools = spec.Tools.Select(t => t == shipping ? legacy : t).ToArray() };
        const string call = "call ShippingApi.dispatch_shipment(ord.order_id, ord.amount)";
        var gaps = new List<MutationCoverageGap>();
        var mutants = SpecMutator.Generate(spec, new HashSet<string>
            { SpecMutator.ChangeToolArgument, SpecMutator.DuplicateToolCall, SpecMutator.ReorderActions }, gaps.Add);
        var shipment = mutants.Where(m => m.Original.Contains(call)).ToList();
        var duplicate = shipment.Single(m => m.Operator == SpecMutator.DuplicateToolCall);
        Assert.Equal($"{call}; {call}", duplicate.Mutated);
        Assert.Contains(shipment, m => m.Operator == SpecMutator.ReorderActions && m.Mutated.StartsWith($"{call}; append"));
        Assert.Contains(shipment, m => m.Operator == SpecMutator.ReorderActions && m.Mutated.StartsWith("emit ShipmentDispatched"));
        Assert.DoesNotContain(shipment, m => m.Operator == SpecMutator.ChangeToolArgument);
        var gap = Assert.Single(gaps);
        Assert.Equal(SpecMutator.ChangeToolArgument, gap.Operator);
        Assert.Equal(call, gap.Original);
        Assert.Equal(duplicate.Location, gap.Location);
        Assert.Equal("fulfillment.aorg", Path.GetFileName(gap.Location?.File));
    }

    [Fact]
    public void UnsupportedArguments_PreventScoringOnlyWhenSelected()
    {
        var spec = AorgParser.Parse("""
            org Mixed version "1"
              msg Start(id: Id)
              irreversible tool Sink {
                legacy()
                save(id: Id, members: Set<Role>) -> Str
                cost_usd: 0.40
              }
              actor A[id: Id] {
                state { saved: Bool = false }
                on m: Start from World {
                  require !saved
                  saved = true
                  call Sink.legacy(id)
                  call Sink.save(id, {})
                }
              }
              verify V {
                bounds { Id: {"K"} }
                input World: Start -> A
                invariant Cap: correlation_cost <= 1.00
              }
            """);
        var calls = MutationTester.Run(spec, new MutationOptions(
            Operators: new HashSet<string> { SpecMutator.DuplicateToolCall, SpecMutator.ReorderActions }));
        Assert.True(calls.Complete, calls.BaselineFailure);
        Assert.Equal(3, calls.TotalMutants);
        Assert.Equal(2, calls.Killed);
        Assert.Empty(calls.Unsupported);

        var mixed = MutationTester.Run(spec, new MutationOptions(
            Operators: new HashSet<string> { SpecMutator.ChangeToolArgument, SpecMutator.DuplicateToolCall }));
        Assert.True(mixed.BaselinePassed, mixed.BaselineFailure);
        Assert.Equal(3, mixed.TotalMutants);
        Assert.Equal(2, mixed.Killed);
        Assert.Contains(mixed.Unsupported, gap => gap.Original == "call Sink.legacy(id)");
        Assert.Contains(mixed.Unsupported, gap => gap.Reason.Contains("members"));
        Assert.False(mixed.Complete);
        Assert.Null(mixed.Score);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("call Journal.record(id, current)", 1)]
    public void DropAssign_OnlyRemovesStateWrites(string call, int killed)
    {
        var spec = AorgParser.Parse($$"""
            org Record
            msg Entry(id: Id, amount: Int)
            irreversible tool Journal { record(id: Id, amount: Int) -> Str }
            actor Ledger[id: Id] {
              state { total = 0 }
              on e: Entry from Client {
                require e.amount > 0 && e.amount <= 5
                let current = e.amount
                total = current
                {{call}}
              }
            }
            verify Checks {
              bounds { Id: {"A"} }
              input Client: Entry -> Ledger
              effect Journal.record from Ledger {
                invariant Exact: amount == state.total && amount > 0
              }
              for Ledger { invariant Range: total <= 5 }
            }
            """);

        var report = MutationTester.Run(spec, new MutationOptions(Operators: new HashSet<string> { SpecMutator.DropAssign }));

        Assert.True(report.Complete, report.BaselineFailure);
        Assert.Equal("total = current", Assert.Single(report.Outcomes).Mutant.Original);
        Assert.Equal(killed, report.Killed);
        Assert.Equal(100.0 * killed, report.Score);
    }

    [Fact]
    public void DeskEffectsKillTheRealOutboxMutantsThatSurviveTheStateInvariantAlone()
    {
        var desk = AorgParser.ParseFile(Desk);
        var options = new MutationOptions(Operators: new HashSet<string> { SpecMutator.ChangeToolArgument, SpecMutator.DuplicateToolCall });
        var guarded = MutationTester.Run(desk, options);
        Assert.True(guarded.Complete, guarded.BaselineFailure);
        Assert.Equal(8, guarded.TotalMutants);
        Assert.Equal(guarded.TotalMutants, guarded.Killed);
        Assert.All(guarded.Outcomes, o => Assert.StartsWith("EffectViolation", o.Detail));

        var spec = desk with { Verifications = [desk.Verifications.Single() with { Effects = null }] };
        var report = MutationTester.Run(spec, options);
        Assert.True(report.Complete, report.BaselineFailure);
        Assert.Equal(guarded.TotalMutants, report.Survived);
        var autoPay = report.Outcomes.Where(o => o.Mutant.Context.EndsWith("on DraftResolution")).ToList();
        var changed = autoPay.Single(o => o.Mutant.Mutated == "call PaymentApi.issue_refund(ticket_id, 250)");
        var duplicate = autoPay.Single(o => o.Mutant.Operator == SpecMutator.DuplicateToolCall);
        Assert.All(new[] { changed, duplicate }, outcome =>
        {
            Assert.Equal("survived", outcome.Status);
            Assert.Same(spec.Verifications, outcome.Mutant.Spec.Verifications);
            Assert.Equal("effect", outcome.Mutant.Coverage);
            Assert.Contains("outbox", outcome.Hint);
            Assert.Equal(Desk, outcome.Mutant.Location?.File);
            Assert.Equal(outcome.Mutant.Original, File.ReadLines(Desk).ElementAt(outcome.Mutant.Location!.Line - 1).Trim());
        });

        static InvokeIrreversibleToolOutbox[] Commit(OrgSpec org)
        {
            var actor = org.Actors.Single();
            var envelope = new OrgEnvelope("e", "T1", "SupportAgent", actor.Name, "DraftResolution",
                new Dictionary<string, object?> { ["ticket_id"] = "T1", ["refund_usd"] = 40, ["reply"] = "ok" });
            var turn = new OrgStepKernel(org).BeginTurn(actor, "T1", ActorInstanceState.CreateInitial(actor), envelope);
            var result = Assert.IsType<Committed>(turn.Advance());
            Assert.Equal(40, result.NewState.Fields["refund_usd"]);
            return result.Outbox.OfType<InvokeIrreversibleToolOutbox>().ToArray();
        }

        Assert.Equal(40, Assert.Single(Commit(spec)).NamedArgs["amount_usd"]);
        Assert.Equal(250, Assert.Single(Commit(changed.Mutant.Spec)).NamedArgs["amount_usd"]);
        var calls = Commit(duplicate.Mutant.Spec);
        Assert.Equal(2, calls.Length);
        Assert.NotEqual(calls[0].IdempotencyKey, calls[1].IdempotencyKey);

        var wrongState = AorgParser.Parse(File.ReadAllText(Desk).Replace("refund_usd = d.refund_usd", "refund_usd = 250"));
        Assert.Equal("HighRefundRequiresManager", OrgModelChecker.Verify(wrongState, spec.Verifications.Single()).ViolatedProperty);
    }

    private const string Dispatch = """
        org Dispatch version "1"
          msg Task(id: Id, generation: Int, digest: Hash)
          msg Done(id: Id, value: Int)
          role Owner sla 1h timeout expire
          role Reviewer sla 1h timeout expire
          task ApproveTask(id: Id) { prompt "Approve?" response { approved: Bool } authorizes when approved }
          decision Required(flag: Bool) -> Set<Role> first {
            flag => {Owner}
            else => {}
          }
          readonly tool Cache { get(id: Id) -> Int }
          irreversible tool Sink { write(n: Int, enabled: Bool) -> Str }
          actor Sender[id: Id] {
            state { seen: Int = 1 current: Str = "" signers: Set<Role> = {} }
            on m: Task from World {
              let x = call Cache.get(id)
              require m.generation == seen && x > 0
              if m.digest != current {
                assign ApproveTask(id) -> {Owner, Reviewer} on_hash m.digest
                escalate Owner reason "changed"
              } else {
                require Owner in signers
                seen = m.generation + 1
                call Sink.write(seen, true)
                emit Done(id, seen) -> Receiver
              }
            }
          }
          actor Receiver[id: Id] { on m: Done from Sender { require true } }
          actor Other[id: Id] { on m: Done from Sender { require true } }
          actor WrongSource[id: Id] { on m: Done from World { require true } }
          verify V { bounds { Id: {"K"} } invariant Valid: forall s in Sender: s.seen >= 0 }
        """;

    [Fact]
    public void GovernanceRoutingAndOrder_AreLocalTypedEdits()
    {
        var spec = AorgParser.Parse(Dispatch);
        var mutants = SpecMutator.Generate(spec);
        Assert.All(mutants, m =>
        {
            Assert.Same(spec.Verifications, m.Spec.Verifications);
            Assert.NotNull(m.Location);
        });
        string[] Changes(string op) => mutants.Where(m => m.Operator == op).Select(m => m.Mutated).ToArray();

        Assert.Equal(["require true && x > 0", "if false { … } else { … }"], Changes(SpecMutator.StaleRevision));
        Assert.Equal(["assign ApproveTask(id) -> {Reviewer} on_hash m.digest", "assign ApproveTask(id) -> {Owner} on_hash m.digest",
            "require true", "{}"], Changes(SpecMutator.DropApprovalRequirement));
        Assert.Equal(["assign ApproveTask(id) -> {Owner, Reviewer} on_hash \"__mutated__\""], Changes(SpecMutator.ChangeApprovalPayload));
        Assert.Single(Changes(SpecMutator.DropEscalate));
        Assert.Equal(["emit Done(id, seen) -> Other", "emit Done(id, seen) -> External"], Changes(SpecMutator.ChangeRecipient));
        Assert.Equal(["call Sink.write(seen, true); call Sink.write(seen, true)"], Changes(SpecMutator.DuplicateToolCall));
        Assert.Equal(["call Sink.write(1, true)", "call Sink.write(0, true)", "call Sink.write(seen, false)"],
            Changes(SpecMutator.ChangeToolArgument));
        Assert.Equal(["escalate Owner reason \"changed\"; assign ApproveTask(id) -> {Owner, Reviewer} on_hash m.digest",
            "call Sink.write(seen, true); seen = m.generation + 1", "emit Done(id, seen) -> Receiver; call Sink.write(seen, true)"],
            Changes(SpecMutator.ReorderActions));
    }

    [Fact]
    public void StaleResponsesAndMissingEscalation_AreKilledByDifferentProperties()
    {
        var spec = AorgParser.Parse("""
            org Queue version "1"
              msg Result(id: Id, generation: Int)
              role Lead sla 1h timeout expire
              actor Gate[id: Id] {
                state { expected: Int = 2 accepted: Int = 2 stale: Bool = false }
                on r: Result from World {
                  if r.generation != expected {
                    stale = true
                    escalate Lead reason "retry"
                  } else {
                    accepted = r.generation
                  }
                }
              }
              verify V {
                bounds { Id: {"K"} generation: {1, 2} }
                input World: Result -> Gate
                invariant Latest: forall g in Gate: g.accepted == g.expected
                invariant Notify: forall g in Gate: g.stale implies g.escalated
              }
            """);
        var report = MutationTester.Run(spec, new MutationOptions(
            Operators: new HashSet<string> { SpecMutator.StaleRevision, SpecMutator.DropEscalate }));
        Assert.True(report.Complete, report.BaselineFailure);
        Assert.Equal("V.Latest", report.Outcomes.Single(o => o.Mutant.Operator == SpecMutator.StaleRevision).KilledBy);
        Assert.Equal("V.Notify", report.Outcomes.Single(o => o.Mutant.Operator == SpecMutator.DropEscalate).KilledBy);
    }

    [Theory]
    [InlineData("n = 2147483647 + 1", "ContractViolation", "")]
    [InlineData("emit Tick(id) -> A emit Tick(id) -> A", "MailboxLimitExceeded", "")]
    [InlineData("n = n + 1 emit Tick(id) -> A", "StateLimitExceeded", "")]
    [InlineData("n = n + 1 emit Tick(id) -> A", "StateLimitExceeded", "domain D { actors: [A] }")]
    public void InvalidOrLimitedMutants_AreNotProtection(string body, string reason, string domain)
    {
        var spec = AorgParser.Parse($$"""
            org Limited version "1"
              msg Tick(id: Id)
              actor A[id: Id] {
                state { n: Int = 0 }
                on m: Tick from World | A { require false {{body}} }
              }
              {{domain}}
              verify V {
                bounds { Id: {"K"} max_mailboxes: 1 }
                input World: Tick -> A
                invariant Nonnegative: forall a in A: a.n >= 0
              }
            """);
        var report = MutationTester.Run(spec, new MutationOptions(
            Operators: new HashSet<string> { SpecMutator.DropRequire }, MaxStates: 20));
        Assert.True(report.BaselinePassed, report.BaselineFailure);
        var result = Assert.Single(report.Outcomes);
        Assert.Equal("inconclusive", result.Status);
        Assert.Contains(reason, result.Detail);
        Assert.Null(result.KilledBy);
        Assert.Equal(0, report.Killed);
        Assert.False(report.Complete);
        Assert.Null(report.Score);
    }

    [Fact]
    public void SummedDomainCosts_NeedAWholeSpecCounterexampleToKill()
    {
        const string source = """
            org SplitCost version "1"
              msg Start(id: Id)
              msg Next(id: Id)
              irreversible tool Service { run(id: Id) -> Str cost_usd: 0.40 }
              actor First[id: Id] {
                on m: Start from World { call Service.run(id) emit Next(id) -> Second }
              }
              actor Second[id: Id] {
                on m: Next from First { call Service.run(id) }
              }
              domain D1 { actors: [First] exports: [Next] }
              domain D2 { actors: [Second] imports: [Next] }
              verify V {
                bounds { Id: {"K"} max_world_inputs_per_key: 1 }
                input World: Start -> First
                invariant Cap: correlation_cost <= 1.00
              }
            """;
        var options = new MutationOptions(Operators: new HashSet<string> { SpecMutator.DuplicateToolCall });
        var reachable = MutationTester.Run(AorgParser.Parse(source), options);
        Assert.True(reachable.BaselinePassed, reachable.BaselineFailure);
        Assert.Equal(2, reachable.Outcomes.Count);
        Assert.All(reachable.Outcomes, o =>
        {
            Assert.Equal("V.Cap", o.KilledBy);
            Assert.Contains("SafetyInvariant", o.Detail);
        });
        Assert.Equal(100.0, reachable.Score);

        // D2 still sees the imported stimulus in isolation, but it never occurs in the whole spec.
        var isolated = MutationTester.Run(AorgParser.Parse(source.Replace("emit Next(id) -> Second", "")), options);
        Assert.True(isolated.BaselinePassed, isolated.BaselineFailure);
        Assert.Equal(2, isolated.Inconclusive);
        Assert.All(isolated.Outcomes, o =>
        {
            Assert.Null(o.KilledBy);
            Assert.Contains("summed domain bounds", o.Detail);
        });
        Assert.Null(isolated.Score);
    }

    [Fact]
    public void InvalidDecisionAndEmptySelections_AreUnscored()
    {
        var spec = AorgParser.Parse(Dispatch.Replace("first {", "unique {")
            .Replace("flag =>", "flag == true =>").Replace("else =>", "flag == false =>"));
        var invalid = MutationTester.Run(spec, new MutationOptions(
            Operators: new HashSet<string> { SpecMutator.RelationalInvert }));
        Assert.True(invalid.BaselinePassed, invalid.BaselineFailure);
        var rows = invalid.Outcomes.Where(o => o.Mutant.Context.StartsWith("decision")).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, o => Assert.Equal("inconclusive", o.Status));
        Assert.Null(invalid.Score);

        var empty = MutationTester.Run(spec, new MutationOptions(Operators: new HashSet<string> { SpecMutator.DropStashUntil }));
        Assert.True(empty.BaselinePassed);
        Assert.Empty(empty.Outcomes);
        Assert.Null(empty.Score);
    }

    [Fact]
    public async Task Cli_ExposesSourceAndCoverage_AndCannotPassAnIncompleteRun()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        string[] args = ["mutate", Desk, "--operators", "duplicate-tool-call", "--json"];
        Assert.Equal(0, await AorgCliRunner.RunAsync(args, stdout, stderr));
        using var json = JsonDocument.Parse(stdout.ToString());
        Assert.True(json.RootElement.GetProperty("complete").GetBoolean());
        Assert.All(json.RootElement.GetProperty("mutants").EnumerateArray(), mutant =>
        {
            Assert.Equal("effect", mutant.GetProperty("coverage").GetString());
            Assert.Equal(Desk, mutant.GetProperty("location").GetProperty("file").GetString());
            Assert.Equal("killed", mutant.GetProperty("status").GetString());
            Assert.Equal("SupportGuarantees.OneRefundPerTicket", mutant.GetProperty("killedBy").GetString());
        });

        stdout.GetStringBuilder().Clear();
        Assert.Equal(1, await AorgCliRunner.RunAsync([.. args, "--max-mutants", "1", "--allow-survivors"], stdout, stderr));
        using var partial = JsonDocument.Parse(stdout.ToString());
        Assert.False(partial.RootElement.GetProperty("complete").GetBoolean());
        Assert.Equal(2, partial.RootElement.GetProperty("totalMutants").GetInt32());
        Assert.Equal(JsonValueKind.Null, partial.RootElement.GetProperty("score").ValueKind);
    }
}
