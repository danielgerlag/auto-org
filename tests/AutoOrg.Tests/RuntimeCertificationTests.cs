using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Runs only when the Python LangGraph venv is provisioned (Windows or Unix layout).</summary>
public sealed class PythonLangGraphVenvFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Interpreter = new(ResolveVenvPython);

    public PythonLangGraphVenvFactAttribute()
    {
        if (Interpreter.Value is null)
            Skip = "Python LangGraph venv not provisioned (expected src/langgraph/.venv/Scripts/python.exe on Windows or src/langgraph/.venv/bin/python on Unix).";
    }

    internal static string PythonPath => Interpreter.Value
        ?? throw new InvalidOperationException("Python LangGraph venv interpreter was not resolved.");

    internal static string? ResolveVenvPython()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var venvDir = Path.Combine(repoRoot, "src", "langgraph", ".venv");
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(venvDir, "Scripts", "python.exe"), Path.Combine(venvDir, "bin", "python")]
            : [Path.Combine(venvDir, "bin", "python"), Path.Combine(venvDir, "Scripts", "python.exe")];
        return candidates.FirstOrDefault(File.Exists);
    }
}

[Collection(nameof(SerialTimingCollection))]
public sealed class RuntimeCertificationTests
{
    [Fact]
    public async Task Cancellation_Completes_Before_Clock_Resumes_Even_After_Long_Delay()
    {
        const string source = """
            org CancellationTest version "1.0.0"
              msg Open(id: Id)
              msg Close(id: Id)
              actor Watch[id: Id] {
                state { timer_hits: Int = 0 reminder_hits: Int = 0 }
                on o: Open from Client {
                  timer tick after 80ms
                  reminder reminder after 120ms
                }
                on c: Close from Client {
                  cancel timer tick
                  cancel reminder reminder
                }
                on timer tick { timer_hits = timer_hits + 1 }
                on reminder reminder { reminder_hits = reminder_hits + 1 }
              }
              verify V {
                bounds { Id: {"A"} max_mailboxes: 4 max_agent_steps: 0 }
                input Client: Open -> Watch
                invariant NonNeg: forall w in Watch: w.timer_hits >= 0 && w.reminder_hits >= 0
              }
            """;
        var spec = AorgParser.Parse(source);
        var report = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(report.Passed);
        var bundle = OrgBundle.Build(spec, source, new ProofAttestation("dev_bfs", true, report.ExploredStates, report.TransitionsExplored, ["NonNeg"], "test"));
        var clock = new DotNetRuntimeTckAdapter.PausableTimeProvider();
        var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler(), timeProvider: clock);

        await engine.SubmitExternalAsync("A", "Client", "Watch", "Open", new Dictionary<string, object?> { ["id"] = "A" }, "open-a");
        await Task.Delay(350);
        Assert.Equal(0, Convert.ToInt32(engine.GetActorState("Watch", "A")!["timer_hits"]));
        Assert.Equal(0, Convert.ToInt32(engine.GetActorState("Watch", "A")!["reminder_hits"]));
        await engine.SubmitExternalAsync("A", "Client", "Watch", "Close", new Dictionary<string, object?> { ["id"] = "A" }, "close-a");
        Assert.Equal(0, engine.Timers.ActiveCount);
        Assert.Null(await engine.Reminders.PeekNextDueAsync());

        await engine.SubmitExternalAsync("B", "Client", "Watch", "Open", new Dictionary<string, object?> { ["id"] = "B" }, "open-b");
        clock.Resume();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var state = engine.GetActorState("Watch", "B")!;
            if (Convert.ToInt32(state["timer_hits"]) == 1 && Convert.ToInt32(state["reminder_hits"]) == 1) break;
            await Task.Delay(25);
        }
        Assert.Equal(1, Convert.ToInt32(engine.GetActorState("Watch", "B")!["timer_hits"]));
        Assert.Equal(1, Convert.ToInt32(engine.GetActorState("Watch", "B")!["reminder_hits"]));
        Assert.Equal(0, Convert.ToInt32(engine.GetActorState("Watch", "A")!["timer_hits"]));
        Assert.Equal(0, Convert.ToInt32(engine.GetActorState("Watch", "A")!["reminder_hits"]));
    }

    [Theory]
    [InlineData(@"\\server\shared tools\aorg-server.exe")]
    [InlineData("tools with \"quotes\"/aorg-server")]
    public void Orleans_command_preserves_the_sibling_executable_path(string executable)
        => Assert.Equal([executable, "certify-orleans"], AorgCliRunner.OrleansCommand(executable));

    [Fact]
    [Trait("Category", "OrleansCertification")]
    public async Task Orleans_profile_distinguishes_exclusions_and_never_claims_portable_certification()
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        int code = await AorgCliRunner.RunAsync(["certify", "--builtin", "orleans", "--json"], output, errors);
        Assert.True(code == 0, $"{errors}{output}");
        using var doc = JsonDocument.Parse(output.ToString());
        var report = doc.RootElement;
        Assert.Equal("orleans", report.GetProperty("profile").GetString());
        Assert.True(report.GetProperty("passed").GetBoolean());
        Assert.False(report.GetProperty("partial").GetBoolean());
        Assert.False(report.GetProperty("certified").GetBoolean());
        Assert.Equal(25, report.GetProperty("passedChecks").GetInt32());
        Assert.Equal(25, report.GetProperty("totalChecks").GetInt32());
        var exclusions = report.GetProperty("notApplicable").EnumerateArray().ToArray();
        Assert.Equal(3, exclusions.Length);
        Assert.All(exclusions, e => Assert.Contains("doesn't apply", e.GetString()));

        output.GetStringBuilder().Clear();
        Assert.Equal(0, await AorgCliRunner.RunAsync(["certify", "--builtin", "orleans", "--suite", "recovery"], output, errors));
        Assert.Contains("PARTIAL PASS (5/5", output.ToString());
        Assert.Contains("[N/A]", output.ToString());
        Assert.DoesNotContain("CERTIFIED", output.ToString());
    }

    [Fact]
    public async Task AorgCertify_Certifies_Builtin_DotNet_Runtime()
    {
        var outBuf = new StringWriter();
        var errBuf = new StringWriter();
        int rc = await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet"], outBuf, errBuf);
        Assert.Equal(0, rc);
        Assert.Contains("CERTIFIED (118/118 checks passed", outBuf.ToString());
        Assert.Contains("Checks: 118 passed, 0 failed, 0 not run, 0 unsupported", outBuf.ToString());

        // Also verify --json machine-readable certification report
        var jsonOut = new StringWriter();
        int jrc = await AorgCliRunner.RunAsync(["certify", "--builtin", "dotnet", "--json"], jsonOut, new StringWriter());
        Assert.Equal(0, jrc);
        using var doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(118, doc.RootElement.GetProperty("passedChecks").GetInt32());
        Assert.Equal(118, doc.RootElement.GetProperty("totalChecks").GetInt32());
        var passedIds = doc.RootElement.GetProperty("suites").EnumerateArray()
            .SelectMany(s => s.GetProperty("checks").EnumerateArray())
            .Where(c => c.GetProperty("passed").GetBoolean())
            .Select(c => c.GetProperty("id").GetString()).ToHashSet();
        Assert.Subset(passedIds, new HashSet<string?> { "11.10", "11.11", "11.12", "11.13", "11.14", "11.15", "13.15", "13.16" });
    }

    [PythonLangGraphVenvFact]
    public async Task AorgCertify_Certifies_Python_LangGraph_Runtime_Over_Stdio_Protocol()
    {
        var venvPy = PythonLangGraphVenvFactAttribute.PythonPath;

        var outBuf = new StringWriter();
        var errBuf = new StringWriter();
        int rc = await AorgCliRunner.RunAsync(
            ["certify", "--adapter", $"\"{venvPy}\" -m autoorg.tck_adapter"],
            outBuf, errBuf);
        Assert.Equal(0, rc);
        Assert.Contains("autoorg-langgraph/python", outBuf.ToString());
        Assert.Contains("CERTIFIED (118/118 checks passed", outBuf.ToString());
        Assert.Contains("Checks: 118 passed, 0 failed, 0 not run, 0 unsupported", outBuf.ToString());
    }

    [PythonLangGraphVenvFact]
    public async Task StdioRuntimeTckAdapter_Drains_Heavy_Stderr_Handles_SingleQuotes_And_Validates_ResponseId()
    {
        var venvPy = PythonLangGraphVenvFactAttribute.PythonPath;

        // 1. Single-quoted argument containing spaces + >100 KiB stderr write must NOT deadlock
        await using (var noisy = new StdioRuntimeTckAdapter(
            $"'{venvPy}' -c 'import json, sys; sys.stderr.write(\"x\" * 120000); sys.stderr.flush(); req = json.loads(sys.stdin.readline()); print(json.dumps({{\"id\": req[\"id\"], \"ok\": True, \"result\": {{\"runtime\": \"noisy\"}}}}), flush=True)'"))
        {
            var resp = await noisy.InvokeAsync("hello", new JsonObject());
            Assert.True(resp.Ok);
            Assert.Equal("noisy", resp.Result?["runtime"]?.GetValue<string>());
        }

        // 2. Mismatched response id must raise protocol error
        await using (var badId = new StdioRuntimeTckAdapter(
            $"'{venvPy}' -c 'import json, sys; sys.stdin.readline(); print(json.dumps({{\"id\": 999, \"ok\": True, \"result\": {{}}}}), flush=True)'"))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => badId.InvokeAsync("hello", new JsonObject()));
            Assert.Contains("response id mismatch", ex.Message);
        }
    }
}
