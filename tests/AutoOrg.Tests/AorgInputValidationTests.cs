using System.Text;
using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using Xunit;

namespace AutoOrg.Tests;

public sealed class AorgInputValidationTests
{
    internal static string NestedProgram(int branches, int parentheses)
        => "org Demo msg Ping(id: Id) actor A[id: Id] { state { v = 0 } on p: Ping from External { "
            + string.Concat(Enumerable.Repeat("if true { ", branches))
            + "v = " + new string('(', parentheses) + "1" + new string(')', parentheses)
            + new string('}', branches + 2);

    internal static string ExpandedProgram(int outerDepth, string value = "1")
    {
        static string Wrap(int count, string statement) =>
            string.Concat(Enumerable.Repeat("if true { ", count)) + statement + new string('}', count);

        return "org Demo msg Ping(id: Id) actor A[id: Id] { state { v = 0 } "
            + "action outer() { " + Wrap(outerDepth, "do inner()") + " } "
            + "action inner() { " + Wrap(12, "v = " + value) + " } "
            + "on p: Ping from External { do outer() } }";
    }

    [Fact]
    public void LoweringChecksCombinedActionBranchesAndExpressions()
    {
        OrgBundle.ComputeHashes(AorgParser.ParseSelfContained(ExpandedProgram(12)));
        Assert.Throws<AorgNestingException>(() => AorgParser.ParseSelfContained(ExpandedProgram(13)));
        var error = Assert.Throws<AorgNestingException>(() =>
            AorgParser.ParseSelfContained(ExpandedProgram(12, "1 + 2 + 3 + 4 + 5")));
        Assert.Contains("Expression nesting", error.Message);
    }

    [Fact]
    public void ActionExpansionHasAnIndependentRecursionLimit()
    {
        var actions = string.Concat(Enumerable.Range(1, 64).Select(i => $"action step{i}() {{ do step{i + 1}() }} "));
        var program = "org Demo msg Ping(id: Id) actor A[id: Id] { state { v = 0 } "
            + actions + "action step65() { v = 1 } on p: Ping from External { do step1() } }";
        var error = Assert.Throws<AorgNestingException>(() => AorgParser.ParseSelfContained(program));
        Assert.Contains("expansion nesting", error.Message);
    }

    [Fact]
    public void NestingLimitIgnoresCommentsAndStringsAndAllowsBoundary()
    {
        var source = NestedProgram(24, 200) + " // " + new string('(', 300);
        var spec = AorgParser.ParseSelfContained(source);
        OrgBundle.ComputeHashes(spec);
        Assert.IsType<LiteralExpr>(AorgParser.ParseExpression("\"" + new string('(', 300) + "\""));
    }

    [Fact]
    public void NestingChecksCoverRecursiveSyntaxAndIterativeExpressionChains()
    {
        foreach (var source in new[]
        {
            new string('!', 201) + "true",
            string.Concat(Enumerable.Repeat("true implies ", 201)) + "true",
            string.Concat(Enumerable.Repeat("f(", 201)) + "1" + new string(')', 201),
            string.Join(" + ", Enumerable.Repeat("1", 60))
        })
            Assert.Throws<AorgNestingException>(() => AorgParser.ParseExpression(source));
    }

    [Theory]
    [InlineData(25, 0)]
    [InlineData(0, 201)]
    public async Task VerifyRejectsExcessiveNestingWithLineNumber(int branches, int parentheses)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, NestedProgram(branches, parentheses));
            var stderr = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", path], TextWriter.Null, stderr));
            Assert.Contains("Line 1", stderr.ToString());
            Assert.Contains("nesting", stderr.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task VerifyJsonReturnsParseDiagnosticsOnStdout()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "org Test msg Ping() msg Ping()");
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", path, "--json"], stdout, stderr));
            using var result = JsonDocument.Parse(stdout.ToString());
            Assert.False(result.RootElement.GetProperty("Passed").GetBoolean());
            Assert.Contains("Duplicate msg", result.RootElement.GetProperty("Error").GetString());
            Assert.Empty(stderr.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task VerifyBundleIdentifiesMissingManifestContent()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            var stderr = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify-bundle", path], TextWriter.Null, stderr));
            Assert.Contains("Invalid OrgBundle manifest", stderr.ToString());
            Assert.Contains("rawSource", stderr.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FormatRejectsInvalidTextAndBinaryWithoutRewriting()
    {
        var path = Path.GetTempFileName();
        try
        {
            foreach (var bytes in new byte[][]
            {
                [.. "org   Demo // "u8, 0xff],
                "org   Demo // \0"u8.ToArray(),
                "org   Demo @ unexpected"u8.ToArray(),
                "lib   Demo msg Foo(id:)"u8.ToArray()
            })
            {
                await File.WriteAllBytesAsync(path, bytes);
                var stderr = new StringWriter();
                Assert.Equal(1, await AorgCliRunner.RunAsync(["fmt", path], TextWriter.Null, stderr));
                Assert.NotEmpty(stderr.ToString());
                Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FormatPreservesBomAndDoesNotResolveImports()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "import \"missing.aorg\"\norg   Demo", Encoding.UTF8);
            Assert.Equal(0, await AorgCliRunner.RunAsync(["fmt", path], TextWriter.Null, TextWriter.Null));
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            Assert.Contains("org Demo", await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
    }
}
