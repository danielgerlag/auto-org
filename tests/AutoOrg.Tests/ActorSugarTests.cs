using AutoOrg.Core;

namespace AutoOrg.Tests;

public sealed class ActorSugarTests
{
    private static StepOutcome Run(OrgSpec spec, string message = "Start", bool decisionsAsEffects = false)
    {
        var actor = Assert.Single(spec.Actors);
        var payload = new Dictionary<string, object?> { ["id"] = "A", ["usd"] = 7, ["approved"] = true, ["role"] = "Lead" };
        return new OrgStepKernel(spec, decisionsAsEffects: decisionsAsEffects)
            .BeginTurn(actor, "A", ActorInstanceState.CreateInitial(actor),
                new OrgEnvelope("1", "1", "Lead", actor.Name, message, payload))
            .Advance();
    }

    [Fact]
    public void RoleSetsAssignInOrdinalOrder()
    {
        var spec = AorgParser.Parse("""
            org Review version "1"
            msg Start(id: Id)
            role Legal sla 8h timeout expire
            role Audit sla 8h timeout expire
            approval Check(id: Id) { prompt "Proceed?" }
            actor Desk[id: Id] {
              on m: Start from Lead { assign Check(id) -> {Legal, Audit} on_hash id }
            }
            """);
        var done = Assert.IsType<Committed>(Run(spec));
        Assert.Equal(new[] { "Audit", "Legal" }, done.Outbox.Cast<RoleTaskOutbox>().Select(t => t.RoleName));
    }

    [Fact]
    public void PatternsAndForwardActionsLowerToHygienicByValueCode()
    {
        var spec = AorgParser.Parse("""
            org Demo
            actor Gate[id: Id] {
              memory Audit, Notes
              state { balance = 10 paid = false label = "" rate = -1.5 seen: Set<Id> = {} }
              on Start {id, usd: amount} from Lead | Admin {
                let saved = 99
                match Tier(amount) {
                  Auto => do pay(balance)
                  Review => { label = "review" }
                }
                require saved == 99
                seen += id
              }
              action pay(usd: Int) {
                balance = 0
                let saved = usd
                do finish(saved)
              }
              action finish(amount: Int) { paid = true balance = amount + 1 }
            }
            msg Start(id: Id, usd: Int)
            decision Tier(v: Int) first { v < 10 => Auto else => Review }
            """);
        var actor = Assert.Single(spec.Actors);
        var handler = Assert.Single(actor.Handlers);
        Assert.Equal(["Lead", "Admin"], handler.AllowedSources);
        Assert.Equal(["Audit", "Notes"], actor.MemoryGroups);
        Assert.Equal(["Int", "Bool", "Str", "Float", "Set<Id>"], actor.StateFields.Select(f => f.TypeName));
        Assert.All(StaticAnalyzer.FlattenStmts(handler.Body), stmt => Assert.NotNull(AorgSourceMap.Get(stmt)));
        Assert.Equal(7, AorgSourceMap.Get(Assert.IsType<LetDecideStmt>(handler.Body[1]))?.Line);
        Assert.NotEmpty(OrgBundle.ComputeIrSha256(spec));
        var turn = Assert.IsType<Committed>(Run(spec));
        Assert.Equal("Tier", Assert.Single(turn.DecisionsEvaluated).DecisionName);
        Assert.Equal(11, turn.NewState.Fields["balance"]);
        Assert.Equal(true, turn.NewState.Fields["paid"]);
        Assert.Contains("A", Assert.IsType<HashSet<string>>(turn.NewState.Fields["seen"]));
    }

    [Fact]
    public void NamedEnumMatchUsesTheAlreadyEvaluatedLocalAndPreservesWholeMessages()
    {
        var spec = AorgParser.Parse("""
            org Demo
            enum Route { Auto, Review }
            decision Tier(v: Int) -> Route first { v > 10 => Auto else => Review }
            msg Start(usd: Int)
            actor Gate {
              state { pending = 0 }
              on m: Start from Lead {
                let tier = Tier(m.usd)
                match tier { Review => pending = m.usd Auto => { pending = -1 } }
              }
            }
            """);
        Assert.Null(spec.Actors[0].KeyBy);
        Assert.Equal("tier", Assert.IsType<LetDecideStmt>(spec.Actors[0].Handlers[0].Body[0]).VarName);
        var result = Assert.IsType<Committed>(Run(spec));
        Assert.Single(result.DecisionsEvaluated);
        Assert.Equal(7, result.NewState.Fields["pending"]);
    }

    [Fact]
    public void ActionCallsKeepStateSeparateFromShadowingLocalsAndNeverCreateRoutes()
    {
        var spec = AorgParser.Parse("""
            org Demo
            decision Next(n: Int) -> Int first { else => n + 1 }
            msg Start(usd: Int)
            actor Gate {
              state { total = 1 }
              action pay(usd: Int) {
                let n = Next(usd)
                total = total + n
              }
              on m: Start from Lead {
                let total = Next(100)
                let n = 99
                do pay(m.usd)
                do pay(n)
                require n == 99 && total == 101
              }
            }
            """);
        Assert.Equal(109, Assert.IsType<Committed>(Run(spec)).NewState.Fields["total"]);
        Assert.Throws<OrgAclDeniedException>(() => Run(spec, "pay"));
    }

    [Fact]
    public void UnusedActionsCannotChangeWhetherLetWritesState()
    {
        const string source = """
            org Demo
            msg Start()
            actor Gate {
              state { paid = false }
              on Start from Lead { let paid = true require paid }
            }
            """;
        foreach (var text in new[] { source, source.Replace("on Start", "action unused() {} on Start") })
            Assert.Equal(false, Assert.IsType<Committed>(Run(AorgParser.Parse(text))).NewState.Fields["paid"]);
    }

    [Fact]
    public void InnerLetDoesNotOverwriteTheOuterLocalButAssignmentDoes()
    {
        var spec = AorgParser.Parse("""
            org Demo
            msg Start()
            actor Gate {
              state { paid = false }
              on Start from Lead {
                let allowed = false
                if true { let allowed = true require allowed }
                require !allowed
                if true { allowed = true }
                paid = allowed
              }
            }
            """);
        Assert.Equal(true, Assert.IsType<Committed>(Run(spec)).NewState.Fields["paid"]);
    }

    [Fact]
    public void InvalidRuntimeEnumCannotFallThroughMatchAndCommit()
    {
        var spec = AorgParser.Parse("""
            org Demo
            msg Start()
            enum Choice { Yes, No }
            decision Pick() -> Choice first { else => Yes }
            actor Gate {
              state { paid = false }
              on Start from Lead {
                paid = true
                match Pick() { Yes => {} No => {} }
              }
            }
            """);
        var actor = spec.Actors.Single();
        var initial = ActorInstanceState.CreateInitial(actor);
        var turn = new OrgStepKernel(spec, decisionsAsEffects: true).BeginTurn(actor, "A", initial,
            new OrgEnvelope("1", "1", "Lead", actor.Name, "Start", new Dictionary<string, object?>()));
        var decision = Assert.IsType<NeedPreCommitEffect>(turn.Advance());
        Assert.IsType<GuardBlocked>(turn.Resume(decision.ContinuationId, "Unexpected"));
        Assert.Equal(false, initial.Fields["paid"]);
    }

    [Fact]
    public void ForBindsTheSamePayloadAsAnExplicitHashAndSupportsTaskResponses()
    {
        const string source = """
            org Demo
            role Lead
            approval Check(usd: Int) { prompt "Pay?" }
            irreversible tool Bank { pay(id: Id, usd: Int) }
            msg Start(id: Id, usd: Int)
            actor Gate[id: Id] {
              state { paid = false }
              on Start {usd} from Lead { assign Check(usd) -> Lead for Bank.pay(id, usd) }
              on Check {approved, role: who} from Lead { paid = approved && who == Lead }
            }
            """;
        var spec = AorgParser.Parse(source);
        var explicitSpec = AorgParser.Parse(source.Replace("-> Lead for Bank.pay(id, usd)",
            "-> {Lead} on_hash effect_hash(\"Bank.pay\", id, usd)"));
        Assert.Equal(OrgBundle.ComputeHashes(explicitSpec), OrgBundle.ComputeHashes(spec));
        var request = Assert.IsType<RoleTaskOutbox>(Assert.Single(Assert.IsType<Committed>(Run(spec)).Outbox));
        Assert.Equal("Lead", request.RoleName);
        Assert.NotEmpty(request.BoundHash);
        Assert.Equal(true, Assert.IsType<Committed>(Run(spec, "Check")).NewState.Fields["paid"]);
    }

    [Fact]
    public void NestedCallsRespectOperandOrderAndShortCircuiting()
    {
        var spec = AorgParser.Parse("""
            org Demo
            decision Inc(x: Int) -> Int first { else => x + 1 }
            decision Pass(x: Int) -> Bool first { else => x > 1 }
            msg Start()
            actor Gate {
              state { count = 0 }
              on Start from Lead {
                require !(false && Pass(0)) && (true || Pass(0)) && (false implies Pass(0))
                let n = max(Inc(1), Inc(Inc(2)))
                if true && Pass(n) { count = Inc(n) }
              }
            }
            """);
        var result = Assert.IsType<Committed>(Run(spec));
        Assert.Equal(["Inc", "Inc", "Inc", "Pass", "Inc"], result.DecisionsEvaluated.Select(d => d.DecisionName));
        Assert.Equal(5, result.NewState.Fields["count"]);
    }

    [Fact]
    public void EarlierEvaluationFailuresPrecedeNestedDecisionEffects()
    {
        var spec = AorgParser.Parse("""
            org Demo
            msg Start()
            decision One() -> Int first { else => 1 }
            actor Gate { on Start from Lead { let n = min(2147483647 + 1, One()) } }
            """);
        Assert.Equal("EVAL_ERROR", Assert.IsType<ContractViolation>(Run(spec, decisionsAsEffects: true)).Code);
    }

    [Fact]
    public void UnusedArgumentsDoNotHoistDecisionsIntoTheTurn()
    {
        var spec = AorgParser.Parse("""
            org Demo
            msg Start()
            msg End()
            decision One() -> Int first { else => 1 }
            actor Gate { on Start from Lead { let x = One(One()) emit End(One()) -> External } }
            """);
        Assert.Single(Assert.IsType<Committed>(Run(spec)).DecisionsEvaluated);
    }

    [Fact]
    public void TimersAndRemindersKeepTheirKernelSchedulesAndRoutes()
    {
        var spec = AorgParser.Parse("""
            org Demo
            msg Start()
            reentrant actor Gate {
              on Start from Lead {
                timer tick after 5s every 1m
                reminder ping after 2h
                cancel timer tick
                cancel reminder ping
              }
              on timer tick {}
              on reminder ping {}
            }
            """);
        Assert.All(spec.Actors[0].Handlers, h => Assert.True(h.IsReentrant));
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Code is "AORG027" or "AORG028");
        Assert.Equal<OutboxEffect>(
            [new ScheduleTimerOutbox("tick", "5s", "1m"), new ScheduleReminderOutbox("ping", "2h"),
                new CancelTimerOutbox("tick"), new CancelReminderOutbox("ping")],
            Assert.IsType<Committed>(Run(spec)).Outbox);
    }

    [Theory]
    [InlineData("state { tags = {} }", "explicit type")]
    [InlineData("state { route: Route = Typo }", "Route")]
    [InlineData("on Start {bad} from Lead {}", "Unknown field")]
    [InlineData("on Start from Lead { if Alowed(true) {} }", "Alowed")]
    [InlineData("on Start from Lead { let x = Alowed(true) }", "Alowed")]
    [InlineData("on Start from Lead { require true || Alowed(true) }", "Alowed")]
    [InlineData("on Start from Lead { require size(1, 2) == 1 }", "expects 1")]
    [InlineData("on Start from Lead { let v = Tier() v = \"Wrong\" match v { Auto => {} Review => {} } }", "Route")]
    [InlineData("on Start {usd, id: usd} from Lead {}", "Duplicate")]
    [InlineData("on Start from Lead { do pay(1) }", "Unknown action")]
    [InlineData("action a() { do b() } action b() { do a() }", "Recursive")]
    [InlineData("action a() { require usd > 0 } on Start {usd} from Lead { do a() }", "Unbound")]
    [InlineData("action a(n: Int) {} on Start from Lead { do a(false) }", "expects Int")]
    [InlineData("on Start from Lead { match Tier() { Auto => {} } }", "Missing: Review")]
    [InlineData("on Start from Lead { match Tier() { Auto => {} Auto => {} } }", "Duplicate")]
    [InlineData("on Start from Lead { match Tier() { Unknown => {} } }", "Unknown")]
    [InlineData("on Start from Lead { assign Check() -> Lead for Bank.missing() }", "unique")]
    [InlineData("on Start from Lead { assign Check() -> Lead for Bank.pay() }", "expects 1")]
    [InlineData("on m: Start from Lead { assign Check() -> Lead for Bank.pay(m.id) }", "expects Int")]
    public void InvalidSugarIsRejectedBeforeExecution(string body, string diagnostic)
    {
        var error = Assert.Throws<FormatException>(() => AorgParser.Parse($$"""
            org Demo
            msg Start(id: Id, usd: Int)
            enum Route { Auto, Review }
            decision Tier() -> Route first { else => Auto }
            irreversible tool Bank { pay(usd: Int) }
            actor Gate { {{body}} }
            """));
        Assert.Contains(diagnostic, error.Message);
    }
}
