using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class RuntimeComparisonTests
{
    [Fact]
    public void Case_is_random_access_and_has_no_wall_clock_or_platform_newlines()
    {
        var sample = ComparisonCase.Generate(42, 19);
        var other = ComparisonCase.Generate(42, 18);
        var replay = ComparisonCase.Generate(42, 19);
        Assert.NotEqual(sample.Source, other.Source);
        Assert.NotEqual(sample.Inputs.ToJsonString(), other.Inputs.ToJsonString());
        Assert.DoesNotContain('\r', sample.Source);
        Assert.Equal(sample.Source, replay.Source);
        Assert.Equal(sample.Bindings, replay.Bindings);
        Assert.Equal(sample.Inputs.ToJsonString(), replay.Inputs.ToJsonString());
        Assert.Equal(sample.Manifest().ToJsonString(), replay.Manifest().ToJsonString());
    }

    [Fact]
    public async Task Real_evidence_preserves_order_links_lists_large_numbers_and_nested_user_fields()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var sample = ComparisonCase.Generate(42, 0);
            var request = sample.Request(dir.FullName, sample.Manifest());
            await using var runtime = new DotNetRuntimeTckAdapter();
            var response = await runtime.InvokeAsync("run_scenario", request);
            Assert.True(response.Ok, response.Describe());
            TckResponse Copy() => new(true, response.Result!.DeepClone().AsObject());
            JsonArray Steps(TckResponse r) => r.Result!["steps"]!.AsArray();
            IEnumerable<JsonNode> Trace(TckResponse r) => Steps(r).SelectMany(s => s!["observations"]!.AsArray()).OfType<JsonNode>();
            JsonNode Write(TckResponse r) => Trace(r).First(o => o["kind"]!.ToString() == "tool" && o["idempotencyKey"] != null);
            ScenarioDifference Diff(TckResponse r) => Assert.IsType<ScenarioDifference>(ScenarioEvidence.Compare(request, response, r));
            var copy = Copy();
            Steps(copy)[0]!["events"]![0]!["latencyMs"] = 123;
            var actors = Steps(copy).Last()!["actors"]!.AsArray();
            var first = actors[0];
            actors.RemoveAt(0);
            actors.Add(first);
            actors[0]!["schema_version"] = JsonNode.Parse("1.0");
            Trace(copy).First(o => o["kind"]!.ToString() == "tool")["index"] = JsonNode.Parse("0e0");
            Steps(copy)[0]!["actors"]![0]!["state"]!["fields"]!["c"] = JsonNode.Parse("0.0");
            Assert.Null(ScenarioEvidence.Compare(request, response, copy));
            actors[0]!["schema_version"] = JsonNode.Parse("1.00000000000000000000000000000001");
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
            foreach (var field in new[] { "callerKey", "idempotencyKey" })
            {
                copy = Copy();
                Write(copy)[field] = "changed";
                Assert.EndsWith(field, Diff(copy).Field);
            }
            copy = Copy();
            var rows = Write(copy).Parent!.AsArray();
            var output = rows.Last();
            rows.RemoveAt(rows.Count - 1);
            rows.Insert(0, output);
            Assert.EndsWith(".kind", Diff(copy).Field);

            copy = Copy();
            Trace(copy).First(r => r["kind"]!.ToString() == "output")["rootEnvelopeId"] = "changed";
            Assert.EndsWith(".rootEnvelopeId", Diff(copy).Field);
            var other = Copy();
            copy = Copy();
            Steps(other)[0]!["actors"]![0]!["state"]!["stashed_envelopes"]![0]!.AsObject().Remove("root_envelope_id");
            Steps(copy)[0]!["actors"]![0]!["state"]!["stashed_envelopes"]![0]!["root_envelope_id"] = null;
            Assert.Null(ScenarioEvidence.Compare(request, other, copy));
            Assert.Contains("root_envelope_id", Diff(copy).Field);
            copy = Copy();
            var payload = Steps(copy)[0]!["actors"]![0]!["state"]!["stashed_envelopes"]![0]!["payload"]!;
            payload["items"] = new JsonArray("z", "z", "a");
            Assert.Contains("items", Diff(copy).Field);
            payload["timestamp"] = "user data";
            payload["items"] = Steps(response)[0]!["actors"]![0]!["state"]!["stashed_envelopes"]![0]!["payload"]!["items"]!.DeepClone();
            Assert.EndsWith(".timestamp", Diff(copy).Field);
            Write(response)["args"]!["n"] = JsonNode.Parse("9007199254740992");
            copy = Copy();
            Write(copy)["args"]!["n"] = JsonNode.Parse("9007199254740993");
            Assert.EndsWith("args.n", Diff(copy).Field);

            foreach (var field in new[] { "events", "actors", "observations", "budgets" })
            {
                copy = Copy();
                Steps(copy)[0]![field]!.AsArray().Clear();
                Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
            }
            copy = Copy();
            Write(copy).AsObject().Remove("callerKey");
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
            copy = Copy();
            var calls = Write(copy).Parent!.AsArray();
            foreach (var tool in calls.Where(o => o!["kind"]!.ToString() == "tool").ToArray()) calls.Remove(tool);
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
            copy = Copy();
            var turn = Steps(copy).SelectMany(s => s!["events"]!.AsArray())
                .First(e => e!["principal"]!.ToString().EndsWith("[stateless]") && e["eventKind"]!.ToString() == "ACTOR_TURN")!;
            turn.Parent!.AsArray().Remove(turn);
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
            copy = Copy();
            Steps(copy).RemoveAt(0);
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, response, new(false)));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("tool arguments")]
    [InlineData("effect arguments")]
    [InlineData("extern arguments")]
    [InlineData("contract flight")]
    [InlineData("decision flight")]
    [InlineData("missing set")]
    [InlineData("unknown set")]
    [InlineData("stash")]
    [InlineData("processed IDs")]
    [InlineData("tool answer")]
    [InlineData("extern answer")]
    [InlineData("extern and flight")]
    [InlineData("rejected extern and flight")]
    [InlineData("read and flight")]
    [InlineData("tool index")]
    [InlineData("terminal outcome")]
    public async Task Matching_omissions_cannot_pass(string omission)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var sample = ComparisonCase.Generate(42, 0);
            sample.Inputs["externs"]!["bounded"]![0]!["result"] = omission is "contract flight" or "rejected extern and flight" ? -1 : 1;
            var request = sample.Request(dir.FullName, sample.Manifest());
            await using var runtime = new DotNetRuntimeTckAdapter();
            var response = await runtime.InvokeAsync("run_scenario", request);
            Assert.True(response.Ok, response.Describe());
            Assert.Null(ScenarioEvidence.Compare(request, response, response));
            var steps = response.Result!["steps"]!.AsArray();
            var trace = steps.SelectMany(s => s!["observations"]!.AsArray()).OfType<JsonNode>().ToList();
            var commit = trace.First(o => o["kind"]!.ToString() == "commit" && o["msgType"]!.ToString() == "Probe");
            var check = steps.Single(s => s!["observations"]!.AsArray().Any(o => o!["kind"]!.ToString() == "extern"))!;
            var events = check["events"]!.AsArray();
            switch (omission)
            {
                case "batch": commit["batch"] = null; break;
                case "tool arguments": trace.First(o => o["kind"]!.ToString() == "tool")["args"]!.AsObject().Clear(); break;
                case "effect arguments": commit["batch"]!["effects"]![0]!["args"]!.AsObject().Remove("n"); break;
                case "extern arguments": trace.First(o => o["kind"]!.ToString() == "extern")["args"]!.AsObject().Clear(); break;
                case "contract flight": events.Remove(events.Single(e => e!["eventKind"]!.ToString() == "CONTRACT_VIOLATION")); break;
                case "decision flight":
                    var decision = steps.SelectMany(s => s!["events"]!.AsArray()).First(e => e!["eventKind"]!.ToString() == "DECISION_EVAL")!;
                    decision.Parent!.AsArray().Remove(decision);
                    break;
                case "missing set": steps[0]!["actors"]![0]!["state"]!["set_fields"]!.AsArray().Clear(); break;
                case "unknown set": steps[0]!["actors"]![0]!["state"]!["set_fields"] = new JsonArray("missing"); break;
                case "stash": steps[0]!["actors"]![0]!["state"]!["stashed_envelopes"]!.AsArray().Clear(); break;
                case "processed IDs": steps.Last()!["actors"]![0]!["state"]!["processed_ids"]!.AsArray().Clear(); break;
                case "tool answer": trace.First(o => o["kind"]!.ToString() == "tool")["answer"] = new JsonObject(); break;
                case "extern answer": trace.First(o => o["kind"]!.ToString() == "extern")["answer"] = new JsonObject(); break;
                case "extern and flight":
                case "rejected extern and flight":
                    var externs = check["observations"]!.AsArray();
                    externs.Remove(externs.Single(o => o!["kind"]!.ToString() == "extern"));
                    events.Remove(events.Single(e => e!["eventKind"]!.ToString() == "EXTERN_FN_CALL"));
                    break;
                case "read and flight":
                    var read = trace.Single(o => o["kind"]!.ToString() == "tool" && o["idempotencyKey"] == null && o["index"]!.GetValue<int>() == 1);
                    var flights = read.Parent!.Parent!["events"]!.AsArray();
                    read.Parent.AsArray().Remove(read);
                    flights.Remove(flights.Single(e => e!["eventKind"]!.ToString() == "ACTOR_TOOL_CALL"));
                    break;
                case "tool index": trace.Last(o => o["kind"]!.ToString() == "tool")["index"] = 0; break;
                case "terminal outcome":
                    var rows = check["observations"]!.AsArray();
                    rows.Remove(rows.Single(o => o!["kind"]!.ToString() == "commit"));
                    events.Remove(events.Single(e => e!["eventKind"]!.ToString() == "ACTOR_TURN"));
                    break;
            }
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, response, response));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_reduction_saves_the_last_validated_candidate(bool cancel)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var sample = ComparisonCase.Generate(42, 0);
            var failure = new ScenarioDifference(0, "state", "1", "2");
            var errors = new StringWriter();
            int calls = 0;
            Task<ScenarioDifference?> Trial(ComparisonCase candidate)
            {
                if (++calls == 1) return Task.FromResult<ScenarioDifference?>(failure);
                if (cancel) throw new OperationCanceledException();
                throw new InvalidDataException("malformed evidence");
            }
            var task = CompareCommand.Shrink(sample, failure, Trial, dir.FullName, errors, CancellationToken.None);
            if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => task);
            else
            {
                await task;
                Assert.Contains("Reduction stopped", errors.ToString());
            }
            var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "inputs.json")))!;
            Assert.Equal(sample.Steps.Count - 1, saved["steps"]!.AsArray().Count);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("--builtin dotnet")]
    [InlineData("--builtin dotnet --builtin orleans")]
    [InlineData("--builtin dotnet --builtin dotnet --count 0")]
    [InlineData("--builtin dotnet --builtin dotnet --count 1 --seconds 1")]
    [InlineData("--builtin dotnet --builtin dotnet --case 1")]
    public async Task Rejects_invalid_comparison_arguments(string arguments)
    {
        var error = new StringWriter();
        Assert.Equal(2, await AorgCliRunner.RunAsync(["certify", "--compare", .. arguments.Split(' ')], TextWriter.Null, error));
        Assert.NotEmpty(error.ToString());
    }
}
