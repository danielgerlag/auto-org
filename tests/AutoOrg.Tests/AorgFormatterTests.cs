using AutoOrg.Cli;
using AutoOrg.Core;
using Xunit;

namespace AutoOrg.Tests;

public sealed class AorgFormatterTests
{
    [Fact]
    public void Format_ExpandsBlocksButPreservesCommentsAndLiteralSpelling()
    {
        const string source = """"
            // { do not format this }
              org   Demo version "1"
             msg Ping(id:Id,n:Int,tag:Str)
            actor A [ id :Id ] {state{n=1_000 flags:Set < Role > = {}} // }
            on Ping {tag,n:value} from Client {require value>=0 n=value}}
            role Manager sla 4 h timeout expire
            agent Worker[id]{model "a\"//b" turns 3
            """Ignore } // and {
               literal   spaces
            """}
            """";
        const string expected = """"
            // { do not format this }
            org Demo version "1"
            msg Ping(id: Id, n: Int, tag: Str)
            actor A[id: Id] {
              state {
                n = 1_000
                flags: Set<Role> = {}
              } // }
              on Ping {tag, n: value} from Client {
                require value >= 0
                n = value
              }
            }
            role Manager sla 4h timeout expire
            agent Worker[id] {
              model "a\"//b" turns 3
              """Ignore } // and {
               literal   spaces
            """
            }
            """";
        var formatted = AorgFormatter.Format(source);
        Assert.Equal(expected.ReplaceLineEndings("\n") + "\n", formatted.ReplaceLineEndings("\n"));
        Assert.Equal(formatted, AorgFormatter.Format(formatted));
        Assert.Equal(AorgParser.Parse(source).Agents.Single().Directive, AorgParser.Parse(formatted).Agents.Single().Directive);
    }

    [Fact]
    public void Format_KeepsOriginalLineEndingsInsideQuotedDirectives()
    {
        const string directive = "\"one\r\ntwo\nthree // not a comment\"";
        var source = $"org A\r\nagent B{{{directive}}}\r\nrole C";
        var formatted = AorgFormatter.Format(source);
        Assert.Contains(directive, formatted);
        Assert.EndsWith("}\r\nrole C\r\n", formatted);
        Assert.Equal(formatted, AorgFormatter.Format(formatted));
    }

    [Fact]
    public void Format_IndentsContinuedClaimsWithoutSplittingStateReferences()
    {
        const string source = """
            org Desk
            verify V {
            effect Bank.pay from Gate {
            invariant Matches:
            state.paid && amount == state.total
            }
            }
            """;
        var formatted = AorgFormatter.Format(source);
        Assert.Contains("    invariant Matches:\n      state.paid && amount == state.total", formatted.ReplaceLineEndings("\n"));
        Assert.Equal(formatted, AorgFormatter.Format(formatted));
    }

    [Fact]
    public void Format_PreservesExpressionsAndDecisionLabels()
    {
        const string source = """
            org Demo
            decision D(x:Int) first{x<0=>Negative else=>Other}
            actor A[id:Id]{state{n=-1}}
            verify V{bounds{Id:{"//", "}", "{"} n:{-1,0} max_mailboxes:3} for A{invariant Safe:n>=-1}}
            """;
        var formatted = AorgFormatter.Format(source);
        Assert.Contains("x < 0 => Negative", formatted);
        Assert.Contains("n: {-1, 0}", formatted);
        Assert.Contains("invariant Safe: n >= -1", formatted);
        Assert.Equal(formatted, AorgFormatter.Format(formatted));
        Assert.Equal("DResult", AorgParser.Parse(formatted).Decisions.Single().ReturnType);
    }

    [Fact]
    public async Task Fmt_CheckDoesNotWrite_AndFormattingIsStableForLibraries()
    {
        var path = $"fmt-{Guid.NewGuid():N}.aorg";
        const string source = "lib   Demo\r\nreadonly tool T {get(id:Id)->Str} // trailing";
        try
        {
            await File.WriteAllTextAsync(path, source);
            var errors = new StringWriter();
            Task<int> Run(params string[] args) => AorgCliRunner.RunAsync(["fmt", path, .. args], TextWriter.Null, errors);
            Assert.Equal(1, await Run("--check"));
            Assert.Equal(source, await File.ReadAllTextAsync(path));
            Assert.Equal(0, await Run());
            Assert.Equal("lib Demo\r\nreadonly tool T {\r\n  get(id: Id) -> Str\r\n} // trailing\r\n",
                await File.ReadAllTextAsync(path));
            Assert.Equal(0, await Run("--check"));
            const string incomplete = "org X\nactor A{";
            await File.WriteAllTextAsync(path, incomplete);
            Assert.NotEqual(0, await Run());
            Assert.Equal(incomplete, await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
    }
}
