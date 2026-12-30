using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class TlaEmissionIsolationTests
{
    [Fact]
    public void FramesFollowEachAlternativeAndReserveTheParityUpdate()
    {
        string[] variables = ["mailboxes", "pendingCount", "stepParity", "escalated"];
        var send = new TlaEmitter.ActionBranch(variables)
            .When("pendingCount < MaxMailboxes")
            .Assign("mailboxes", "next")
            .Assign("pendingCount", "pendingCount + 1");
        var stop = new TlaEmitter.ActionBranch(variables).Assign("escalated", "TRUE");

        Assert.Equal("""
            (\E next \in Choices :
              /\ pendingCount < MaxMailboxes
              /\ mailboxes' = next
              /\ pendingCount' = pendingCount + 1
              /\ stepParity' = 1 - stepParity /\ UNCHANGED <<escalated>>)
            """.ReplaceLineEndings("\n"), send.Quantified(["next \\in Choices"], "  ", "\n"));
        Assert.Equal("""
            (/\ escalated' = TRUE
              /\ stepParity' = 1 - stepParity /\ UNCHANGED <<mailboxes, pendingCount>>)
            """.ReplaceLineEndings("\n"), stop.Alternative("  "));
        Assert.Throws<TlaEmitException>(() => send.Assign("pendingCount", "0"));
        Assert.Throws<TlaEmitException>(() => stop.Assign("stepParity", "0"));
        Assert.Throws<TlaEmitException>(() => stop.Assign("undeclared", "1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorldInjectionAndDropExcludeEveryUpdatedVariableFromTheirFrames(bool typed)
    {
        var spec = AorgParser.Parse("""
            org Branches
            msg Start(id: Id)
            actor Desk[id: Id] {
              state { seen: Bool = false }
              on s: Start from Client { seen = true }
            }
            verify V {
              bounds { Id: {"A"} max_world_inputs_per_key: 1 }
              input Client: Start -> Desk
              temporal Seen: eventually forall d in Desk: d.seen
            }
            """);
        var module = TlaEmitter.EmitTlaModule(spec, spec.Verifications.Single(), snowcatTyped: typed);
        var world = module[module.IndexOf("World_0_Client_Start_Step ==", StringComparison.Ordinal)..
            module.IndexOf("Deterministic Actor Handler Steps", StringComparison.Ordinal)];
        var drop = module[module.IndexOf("Unhandled_Desk_Step ==", StringComparison.Ordinal)..
            module.IndexOf("Demonic Nondeterministic Agent Abstractions", StringComparison.Ordinal)];
        Assert.Contains("worldFired' =", world);
        Assert.Contains("mailboxes' =", world);
        Assert.Contains("mailboxes' =", drop);
        Assert.Equal(typed, world.Contains("pendingCount' = pendingCount + 1"));
        Assert.Equal(typed, drop.Contains("pendingCount' = pendingCount - 1"));
        Assert.Contains(@"stepParity' = 1 - stepParity /\ UNCHANGED <<roleTasks, escalated, agentSteps, correlationCostCents, correlationTokens, actor_Desk>>", world);
        Assert.Contains(@"stepParity' = 1 - stepParity /\ UNCHANGED <<roleTasks, escalated, worldFired, agentSteps, correlationCostCents, correlationTokens, actor_Desk>>", drop);
    }

    [Fact]
    public void TypedAndOrdinaryModulesRemainIsolatedAcrossFailuresAndParallelCalls()
    {
        var spec = AorgParser.Parse("""
            org Mixed version "1.0"
            msg Count(id: Id, value: Int)
            msg Note(id: Id, value: Str?)
            readonly tool Look { get(id: Id) -> Str }
            actor Desk[id: Id] {
              state { high: Bool = false text: Str = "é" }
              reentrant on c: Count from Client {
                call Look.get(id)
                if c.value > 0.5 { high = true }
              }
              on n: Note from Client { text = n.value }
            }
            verify V {
              input Client: Count -> Desk
              input Client: Note -> Desk
              invariant Keep: forall a in Desk: a.text != "ü"
            }
            """);
        var verify = spec.Verifications.Single();
        (string Module, string Config) Emit(bool typed) =>
            (TlaEmitter.EmitTlaModule(spec, verify, snowcatTyped: typed), TlaEmitter.EmitTlcConfig(spec, verify, typed));

        var ordinary = Emit(false);
        var typed = Emit(true);
        Assert.Contains("value__Int", ordinary.Module);
        Assert.Contains("value__Str", ordinary.Module);
        Assert.DoesNotContain("value__Int", typed.Module);
        Assert.Contains("CONSTANT AoNull", ordinary.Config);
        Assert.DoesNotContain("CONSTANT AoNull", typed.Config);

        var invalid = AorgParser.Parse("""
            org OptionalNumber
            msg Go(id: Id, n: Int?)
            actor A[id: Id] {
              state { bad: Bool = false }
              on m: Go from Ext { if m.n == 3 { bad = true } }
            }
            verify V {
              input Ext: Go -> A
              invariant Safe: forall a in A: !a.bad
            }
            """);
        var error = Assert.Throws<TlaEmitException>(() =>
            TlaEmitter.EmitTlaModule(invalid, invalid.Verifications.Single(), snowcatTyped: true));
        Assert.Contains("Go.n includes null", error.Message);
        Assert.Equal(ordinary.Module, TlaEmitter.EmitPreview(spec));
        Assert.Equal(typed, Emit(true));
        Assert.Equal(ordinary, Emit(false));

        Parallel.For(0, 16, i =>
        {
            bool useTyped = i % 2 == 0;
            Assert.Equal(useTyped ? typed : ordinary, Emit(useTyped));
        });
    }
}
