using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class TlaEmissionIsolationTests
{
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
