using System.Text.Json;
using AutoOrg.Cli;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ReportCommandTests
{
    private const string PassingSpec = """
        org GoodCounter version "1.0.0"
          msg Inc(id: Id)
          actor Counter[id: Id] {
            state { count: Int = 0 }
            on m: Inc from Client {
              require count < 2
              count = count + 1
            }
          }
          verify Safety {
            bounds { Id: {"C1"} }
            input Client: Inc -> Counter
            invariant Bounded: forall c in Counter: c.count <= 2
          }
        """;

    private const string FailingSpec = """
        org BrokenCounter version "1.0.0"
          msg Inc(id: Id)
          actor Counter[id: Id] {
            state { count: Int = 0 }
            on m: Inc from Client {
              count = count + 1
            }
          }
          verify Safety {
            bounds { Id: {"C1"} }
            input Client: Inc -> Counter
            invariant ZeroOnly: forall c in Counter: c.count == 0
          }
        """;

    private const string LibSpec = """
        lib SharedTypes
          msg Ping(id: Id)
        """;

    [Fact]
    public async Task Report_RecordsDuplicateActorWithoutSkippingOtherSpecs()
    {
        var dir = Directory.CreateTempSubdirectory("aorg-report-duplicate-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "a-duplicate.aorg"), PassingSpec + "\nactor Counter {}");
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "b-good.aorg"), PassingSpec);
            var report = Path.Combine(dir.FullName, "report.json");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["report", dir.FullName, "--json", report], stdout, stderr));

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(report));
            Assert.Collection(document.RootElement.GetProperty("specs").EnumerateArray(), duplicate =>
            {
                Assert.Equal("failed", duplicate.GetProperty("status").GetString());
                var diagnostic = duplicate.GetProperty("diagnostics")[0];
                Assert.Equal("AORG_PARSE", diagnostic.GetProperty("code").GetString());
                Assert.Contains("Duplicate actor declaration 'Counter'", diagnostic.GetProperty("message").GetString());
                Assert.Equal(PassingSpec.Split('\n').Length + 1, diagnostic.GetProperty("line").GetInt32());
            }, good => Assert.Equal("strict_formal", good.GetProperty("status").GetString()));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Report_GeneratesDashboardSarifSummaryAndHistory_WithExpectedFail()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-report-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var specsDir = Path.Combine(tempDir, "specs");
            Directory.CreateDirectory(specsDir);
            await File.WriteAllTextAsync(Path.Combine(specsDir, "good.aorg"), PassingSpec);
            await File.WriteAllTextAsync(Path.Combine(specsDir, "bad-fail.aorg"), FailingSpec);
            await File.WriteAllTextAsync(Path.Combine(specsDir, "shared.aorg"), LibSpec);
            await File.WriteAllTextAsync(Path.Combine(specsDir, "ignored.aorg"), FailingSpec);

            var outDir = Path.Combine(tempDir, "dash");
            var sarifPath = Path.Combine(tempDir, "results.sarif");
            var mdPath = Path.Combine(tempDir, "summary.md");
            var historyPath = Path.Combine(tempDir, "history.json");

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(
                [
                    "report", specsDir,
                    "--root", tempDir,
                    "--exclude", "**/ignored.aorg",
                    "--expected-fail", "**/*-fail.aorg",
                    "--out", outDir,
                    "--sarif", sarifPath,
                    "--markdown", mdPath,
                    "--history", historyPath,
                    "--repo", "acme/demo",
                    "--commit", "1111111111111111111111111111111111111111",
                    "--branch", "main"
                ],
                stdout, stderr);

            Assert.Equal(0, rc);
            Assert.True(File.Exists(Path.Combine(outDir, "index.html")));
            Assert.True(File.Exists(Path.Combine(outDir, "report.json")));
            Assert.True(File.Exists(Path.Combine(outDir, "history.json")));
            Assert.True(File.Exists(sarifPath));
            Assert.True(File.Exists(mdPath));

            // No UTF-8 BOM on generated files
            var reportBytes = await File.ReadAllBytesAsync(Path.Combine(outDir, "report.json"));
            Assert.False(reportBytes.Length >= 3 && reportBytes[0] == 0xEF && reportBytes[1] == 0xBB && reportBytes[2] == 0xBF);

            using var reportDoc = JsonDocument.Parse(reportBytes);
            var root = reportDoc.RootElement;
            Assert.Equal(ReportCommand.ReportSchema, root.GetProperty("schema").GetString());
            Assert.Equal("acme/demo", root.GetProperty("repository").GetProperty("name").GetString());

            var summary = root.GetProperty("summary");
            Assert.Equal(3, summary.GetProperty("totalSpecs").GetInt32());
            Assert.Equal(1, summary.GetProperty("strictFormal").GetInt32());
            Assert.Equal(1, summary.GetProperty("expectedFail").GetInt32());
            Assert.Equal(1, summary.GetProperty("libraries").GetInt32());
            Assert.Equal(0, summary.GetProperty("failed").GetInt32());

            // Expected-fail spec retains its interactive counterexample trace
            var badEntry = root.GetProperty("specs").EnumerateArray()
                .Single(e => e.GetProperty("path").GetString()!.EndsWith("bad-fail.aorg"));
            Assert.Equal("expected_fail", badEntry.GetProperty("status").GetString());
            Assert.Equal("ZeroOnly", badEntry.GetProperty("counterexample").GetProperty("violatedProperty").GetString());
            Assert.True(badEntry.GetProperty("counterexample").GetProperty("steps").GetArrayLength() > 0);

            // SARIF is valid 2.1.0 and omits expected_fail findings
            using var sarifDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath));
            Assert.Equal("2.1.0", sarifDoc.RootElement.GetProperty("version").GetString());
            Assert.Empty(sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray());

            // HTML embeds report JSON and replaces template placeholder
            var html = await File.ReadAllTextAsync(Path.Combine(outDir, "index.html"));
            Assert.DoesNotContain("/*__AORG_REPORT_JSON__*/", html);
            Assert.Contains("GoodCounter", html);

            // Second run with a new commit appends to history.json
            using var stdout2 = new StringWriter();
            using var stderr2 = new StringWriter();
            var rc2 = await AorgCliRunner.RunAsync(
                [
                    "report", specsDir,
                    "--root", tempDir,
                    "--exclude", "**/ignored.aorg",
                    "--expected-fail", "**/*-fail.aorg",
                    "--history", historyPath,
                    "--commit", "2222222222222222222222222222222222222222"
                ],
                stdout2, stderr2);
            Assert.Equal(0, rc2);
            using var histDoc = JsonDocument.Parse(await File.ReadAllTextAsync(historyPath));
            Assert.Equal(2, histDoc.RootElement.GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Report_FailsWhenSpecViolatesInvariant_AndEmitsSarifResult()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-report-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var badPath = Path.Combine(tempDir, "broken.aorg");
            var sarifPath = Path.Combine(tempDir, "results.sarif");
            await File.WriteAllTextAsync(badPath, FailingSpec);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(
                ["report", badPath, "--root", tempDir, "--sarif", sarifPath],
                stdout, stderr);

            Assert.Equal(1, rc);
            using var sarifDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath));
            var results = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToList();
            Assert.Single(results);
            Assert.Equal("error", results[0].GetProperty("level").GetString());
            Assert.Contains("ZeroOnly", results[0].GetProperty("message").GetProperty("text").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Report_FailsWhenExpectedFailSpecUnexpectedlyPasses()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-report-unexp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var goodPath = Path.Combine(tempDir, "good.aorg");
            await File.WriteAllTextAsync(goodPath, PassingSpec);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(
                ["report", goodPath, "--root", tempDir, "--expected-fail", "**/good.aorg", "--json"],
                stdout, stderr);

            Assert.Equal(1, rc);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("unexpected_pass", doc.RootElement.GetProperty("specs")[0].GetProperty("status").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Report_JsonFlagBeforePath_DoesNotSwallowPositionalDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-report-jsonpos-{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempDir, "specs");
        Directory.CreateDirectory(subDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(subDir, "good.aorg"), PassingSpec);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(["report", "--json", subDir, "--root", tempDir], stdout, stderr);

            Assert.Equal(0, rc);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(1, doc.RootElement.GetProperty("summary").GetProperty("strictFormal").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Report_DetectsLibraryWithLeadingImport_AndPreservesPartialEvidenceOnModelFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aorg-report-review-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var baseLib = Path.Combine(tempDir, "base.aorg");
            var childLib = Path.Combine(tempDir, "child.aorg");
            var failingPath = Path.Combine(tempDir, "broken.aorg");
            var vacuousPath = Path.Combine(tempDir, "vacuous.aorg");

            await File.WriteAllTextAsync(baseLib, LibSpec);
            await File.WriteAllTextAsync(childLib, "import \"./base.aorg\"\nlib\tDerivedTypes {\n  msg Pong(id: Id)\n}\n");
            await File.WriteAllTextAsync(failingPath, FailingSpec);
            await File.WriteAllTextAsync(vacuousPath, """
                org VacuousOrg version "1.0.0"
                  msg Ping(id: Id)
                  actor Worker[id: Id] {
                    state { done: Bool = true }
                    on m: Ping from Client { done = true }
                  }
                  verify Vac {
                    bounds { Id: {"W1"} }
                    input Client: Ping -> Worker
                    temporal AlreadyDone: eventually forall w in Worker: w.done
                  }
                """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = await AorgCliRunner.RunAsync(
                ["report", tempDir, "--root", tempDir, "--fail-on-vacuity", "--allow-failures", "--json"],
                stdout, stderr);

            Assert.Equal(0, rc);
            using var doc = JsonDocument.Parse(stdout.ToString());
            var specs = doc.RootElement.GetProperty("specs").EnumerateArray().ToList();

            var childEntry = specs.Single(s => s.GetProperty("path").GetString() == "child.aorg");
            Assert.Equal("library", childEntry.GetProperty("status").GetString());

            // Model failure preserves partial coverage, properties, bounds, and step.node
            var failEntry = specs.Single(s => s.GetProperty("path").GetString() == "broken.aorg");
            Assert.Equal("failed", failEntry.GetProperty("status").GetString());
            Assert.True(failEntry.GetProperty("coverage").GetProperty("exploredStates").GetInt32() > 0);
            Assert.True(failEntry.GetProperty("properties").GetArrayLength() > 0);
            Assert.True(failEntry.GetProperty("bounds").GetArrayLength() > 0);
            var firstStep = failEntry.GetProperty("counterexample").GetProperty("steps")[0];
            Assert.False(string.IsNullOrWhiteSpace(firstStep.GetProperty("node").GetString()));

            // Vacuity failure has no trace, so counterexample must be omitted rather than an empty trace
            var vacEntry = specs.Single(s => s.GetProperty("path").GetString() == "vacuous.aorg");
            Assert.Equal("failed", vacEntry.GetProperty("status").GetString());
            Assert.False(vacEntry.TryGetProperty("counterexample", out _));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
