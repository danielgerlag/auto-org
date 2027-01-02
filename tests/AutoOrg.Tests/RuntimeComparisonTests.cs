using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class RuntimeComparisonTests
{
    [Fact]
    public async Task Generated_advanced_scenarios_preserve_causal_order_and_evidence()
    {
        await using var runtime = new DotNetRuntimeTckAdapter();
        await CheckAdvanced(runtime);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_advanced_scenarios_preserve_causal_order_and_evidence()
    {
        await using var runtime = new StdioRuntimeTckAdapter([PythonLangGraphVenvFactAttribute.PythonPath, "-m", "autoorg.tck_adapter"]);
        await CheckAdvanced(runtime);
    }

    private static async Task CheckAdvanced(IRuntimeTckAdapter runtime)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            async Task<JsonArray> Run(int index, int seed = 42)
            {
                var sample = ComparisonCase.Generate(seed, index);
                var replay = ComparisonCase.Generate(seed, index);
                Assert.Equal(sample.Source, replay.Source);
                Assert.Equal(sample.Bindings, replay.Bindings);
                Assert.Equal(sample.Inputs.ToJsonString(), replay.Inputs.ToJsonString());
                Assert.Equal(sample.Sidecars, replay.Sidecars);
                var request = sample.Request(dir.FullName, sample.Manifest());
                var result = await runtime.InvokeAsync("run_scenario", request);
                Assert.True(result.Ok, result.Describe());
                Assert.Null(ScenarioEvidence.Compare(request, result, result, sample.Sidecars != null));
                var copy = new TckResponse(true, result.Result!.DeepClone().AsObject());
                var steps = copy.Result!["steps"]!.AsArray();
                if (index == 46)
                {
                    var missing = new TckResponse(true, result.Result.DeepClone().AsObject());
                    var settled = missing.Result!["steps"]![0]!;
                    var events = settled["events"]!.AsArray();
                    events.Remove(events.Single(e => e!["eventKind"]!.ToString() == "BUDGET_EXCEEDED"));
                    settled["escalations"]!.AsArray().Clear();
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, missing, missing));

                    missing = new TckResponse(true, result.Result.DeepClone().AsObject());
                    settled = missing.Result!["steps"]![0]!;
                    settled["observations"]!.AsArray().Clear();
                    events = settled["events"]!.AsArray();
                    foreach (var flight in events.Where(e => e!["eventKind"]!.ToString() is not ("EXTERNAL_IN" or "BUDGET_EXCEEDED")).ToList())
                        events.Remove(flight);
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, missing, missing));
                    missing = new TckResponse(true, result.Result.DeepClone().AsObject());
                    missing.Result!["steps"]![1]!["budgets"]![0]!["totalTokens"] = 100;
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, missing, missing));
                }
                if (index is 72 or 97)
                {
                    var missing = new TckResponse(true, result.Result.DeepClone().AsObject());
                    foreach (var step in missing.Result!["steps"]!.AsArray())
                    {
                        var events = step!["events"]!.AsArray();
                        step["escalations"]!.AsArray().Clear();
                        if (index == 72)
                        {
                            foreach (var flight in events.Where(e => e!["eventKind"]!.ToString() == "MAX_TURNS_ESCALATE").ToList())
                                events.Remove(flight);
                            continue;
                        }
                        var observations = step["observations"]!.AsArray();
                        foreach (var row in observations.ToList())
                            if (row!["kind"]!.ToString() == "commit") row["batch"] = null;
                            else observations.Remove(row);
                        foreach (var actor in step["actors"]!.AsArray()) actor!["pending_batches"]!.AsArray().Clear();
                        foreach (var flight in events.Where(e => e!["eventKind"]!.ToString() is not ("ACTOR_TURN" or "EXTERNAL_IN")).ToList())
                            events.Remove(flight);
                    }
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, missing, missing));
                }
                if (index is 43 or 46 or 51)
                {
                    var missing = new TckResponse(true, result.Result.DeepClone().AsObject());
                    foreach (var item in missing.Result!["steps"]!.AsArray())
                    {
                        var observations = item!["observations"]!.AsArray();
                        var events = item["events"]!.AsArray();
                        var actors = item["actors"]!.AsArray();
                        foreach (var row in observations.Where(o => index == 51 ? o!["actorName"]?.ToString() == "Desk" : o!["kind"]!.ToString() == "output").ToList())
                            observations.Remove(row);
                        foreach (var row in events.Where(e => index == 51
                            ? e!["eventKind"]!.ToString() == "ACTOR_TURN" && e["principal"]!.ToString().StartsWith("Desk[", StringComparison.Ordinal)
                            : e!["eventKind"]!.ToString() == "EXTERNAL_OUT").ToList())
                            events.Remove(row);
                        if (index == 51)
                            foreach (var row in actors.Where(a => a!["actor_name"]!.ToString() == "Desk").ToList()) actors.Remove(row);
                    }
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, missing, missing));
                }
                if (index is 45 or 49 or 53)
                {
                    var missing = new TckResponse(true, result.Result.DeepClone().AsObject());
                    var last = missing.Result!["steps"]!.AsArray().Last()!;
                    var events = last["events"]!.AsArray();
                    var observations = last["observations"]!.AsArray();
                    if (index == 53)
                    {
                        foreach (var step in missing.Result!["steps"]!.AsArray())
                            foreach (var store in step!["memory"]!.AsObject())
                            {
                                store.Value!["canonical"]!.AsArray().Clear();
                                store.Value["staged"]!.AsArray().Clear();
                            }
                    }
                    else
                    {
                        var kind = index == 45 ? "DECISION_EVAL" : "OUTBOX_IRREVERSIBLE_CALL";
                        foreach (var e in events.Where(e => e!["eventKind"]!.ToString() == kind).ToList()) events.Remove(e);
                        foreach (var o in observations.Where(o => o!["kind"]!.ToString() == "tool").ToList()) observations.Remove(o);
                    }
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, missing, missing, sample.Sidecars != null));
                }
                if (index == 45) steps[0]!["shadow"]!.AsArray().Clear();
                else if (index == 104)
                {
                    var error = steps.Single(s => Events(s).Contains("AGENT_ERROR_ESCALATE"))!;
                    var events = error["events"]!.AsArray();
                    events.Remove(events.Single(e => e!["eventKind"]!.ToString() == "AGENT_ERROR_ESCALATE"));
                    foreach (var step in steps) step!["escalations"]!.AsArray().Clear();
                }
                else if (index == 232)
                {
                    var retry = steps.Last()!;
                    Assert.Contains("AGENT_RUN", Events(retry));
                    retry["observations"]!.AsArray().Clear();
                    retry["events"]!.AsArray().Clear();
                }
                else if (index is 72 or 47)
                {
                    foreach (var step in steps) step!["escalations"]!.AsArray().Clear();
                }
                else if (index is 65 or 97)
                {
                    var batch = steps[0]!["actors"]![0]!["pending_batches"]![0]!;
                    var sent = batch["never_sent"]?.DeepClone();
                    batch["never_sent"] = !(sent?.GetValue<bool>() ?? false);
                    var dispatch = ScenarioEvidence.Compare(request, result, copy, mafVsLangGraph: true);
                    Assert.EndsWith("never_sent", Assert.IsType<ScenarioDifference>(dispatch).Field);
                    if (sent is null) batch.AsObject().Remove("never_sent");
                    else batch["never_sent"] = sent;
                    var failure = batch["first_failed_at_utc"]!.GetValue<DateTimeOffset>();
                    batch["first_failed_at_utc"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(failure.ToOffset(TimeSpan.FromHours(2))));
                    Assert.Null(ScenarioEvidence.Compare(request, result, copy));
                    batch["first_failed_at_utc"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(failure.AddSeconds(1)));
                    Assert.EndsWith("first_failed_at_utc", Assert.IsType<ScenarioDifference>(
                        ScenarioEvidence.Compare(request, result, copy)).Field);
                    batch["first_failed_at_utc"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(failure));
                    foreach (var field in new[] { "attempts", "delivered_through" })
                        if (batch[field] is { } number) batch[field] = JsonNode.Parse(number.ToJsonString() + "e0");
                    steps[0]!["elapsedMs"] = JsonNode.Parse("0.0");
                    Assert.Null(ScenarioEvidence.Compare(request, result, copy));
                    var events = steps[0]!["events"]!.AsArray();
                    events.Remove(events.Single(e => e!["eventKind"]!.ToString() is "OUTBOX_BATCH_RETRY_FAILED" or "OUTBOX_BATCH_DEAD"));
                }
                else if (index == 43)
                {
                    var swapped = steps[1]!["lawSha256"]!;
                    steps[1]!["lawSha256"] = steps[0]!["lawSha256"]!.DeepClone();
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
                    steps[1]!["lawSha256"] = swapped;
                    foreach (var step in steps)
                    {
                        var observations = step!["observations"]!.AsArray();
                        var events = step["events"]!.AsArray();
                        foreach (var commit in observations.Where(o => o!["kind"]!.ToString() == "commit").ToList())
                            observations.Remove(commit);
                        foreach (var turn in events.Where(e => e!["eventKind"]!.ToString() == "ACTOR_TURN").ToList())
                            events.Remove(turn);
                        step["actors"]!.AsArray().Clear();
                    }
                }
                else if (index == 53) steps[0]!["memory"]!.AsObject().Remove("Notes");
                else if (index == 51)
                {
                    var observations = steps[0]!["observations"]!.AsArray();
                    var role = observations.Last()!.AsObject();
                    var effect = observations[1]!["batch"]!["effects"]![0]!;
                    foreach (var args in new[] { role["contextArgs"]!, effect["context_args"]! })
                    {
                        var id = args["id"]!;
                        args.AsObject().Remove("id");
                        Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
                        args["id"] = id;
                    }
                    role.Remove("taskId");
                }
                else if (index == 41)
                {
                    var calls = steps[0]!["observations"]!.AsArray();
                    var model = calls.First(r => r!["kind"]!.ToString() == "model")!;
                    var user = model["messages"]!.AsArray().First(m => m!["role"]!.ToString() == "user")!;
                    var text = user["text"]!;
                    user["text"] = null;
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
                    user["text"] = text;
                    model["instructions"] = "Wrong directive";
                    Assert.EndsWith(".instructions", ScenarioEvidence.Compare(request, result, copy, mafVsLangGraph: true)!.Field);
                    model["answer"] = new JsonObject();
                    Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy));
                    var events = steps[0]!["events"]!.AsArray();
                    while (calls.Count > 1) calls.RemoveAt(1);
                    while (events.Count > 2) events.RemoveAt(2);
                    Assert.Equal("commit", calls[0]!["kind"]!.ToString());
                    Assert.Equal(["EXTERNAL_IN", "ACTOR_TURN"], Events(steps[0]));
                }
                else return steps;
                Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(request, copy, copy, sample.Sidecars != null));
                return result.Result!["steps"]!.AsArray();
            }
            static string[] Events(JsonNode? step) => step!["events"]!.AsArray().Select(e => e!["eventKind"]!.ToString()).ToArray();
            var hops = await Run(41);
            var overlap = await Run(48, 77001);
            var outputs = overlap[2]!["observations"]!.AsArray().Where(o => o!["kind"]!.ToString() == "output").ToList();
            Assert.Equal(2, outputs.Count);
            Assert.All(outputs, o => Assert.Equal("2", o!["payload"]!["n"]!.ToString()));
            Assert.Contains("INVARIANT_VIOLATION", overlap[3]!["observations"]!.ToJsonString());
            Assert.Contains("OUTBOX_IRREVERSIBLE_CALL", Events(overlap[4]));
            Assert.Contains("EFFECT_VIOLATION", overlap[5]!["observations"]!.ToJsonString());
            Assert.DoesNotContain("OUTBOX_IRREVERSIBLE_CALL", Events(overlap[5]));
            Assert.Equal(["AGENT_EMIT", "DELIVERY_MAX_HOPS_EXCEEDED", "AGENT_RUN"], Events(hops[0])[^3..]);
            foreach (var (index, family) in new[] { (128,"RecoveryDuplicate"), (129,"OverlapDuplicate"),
                         (130,"ApprovalDuplicate"), (131,"ReminderUpgrade") })
            {
                Assert.Equal(family, ComparisonCase.Generate(42, index).Family);
                var trace = await Run(index);
                Assert.DoesNotContain(trace[^2]!["observations"]!.AsArray(), o => o!["kind"]!.ToString() == "commit");
                if (index == 131)
                    Assert.Contains(trace[^3]!["observations"]!.AsArray(), o => o!["kind"]!.ToString() == "commit");
            }
            var capped = ComparisonCase.Generate(42, 72);
            capped.Inputs["models"]!["local"] = new JsonArray(new JsonObject { ["inputTokens"] = 250001 });
            var cappedRequest = capped.Request(dir.FullName, capped.Manifest());
            var cappedResult = await runtime.InvokeAsync("run_scenario", cappedRequest);
            Assert.True(cappedResult.Ok, cappedResult.Describe());
            var cap = cappedResult.Result!["steps"]![0]!;
            Assert.Equal(["AGENT_RUN", "MAX_TURNS_ESCALATE"], Events(cap)[^2..]);
            Assert.Equal("Lead:C:exceeded hard token budget=250000 (used=250001)", Assert.Single(cap["escalations"]!.AsArray())!.ToString());
            var noEmit = await Run(72);
            Assert.Equal(["AGENT_RUN", "MAX_TURNS_ESCALATE"], Events(noEmit[0])[^2..]);
            Assert.Equal("Lead:C:AgentDidNotEmit", Assert.Single(noEmit[0]!["escalations"]!.AsArray())!.ToString());
            var breach = await Run(47);
            Assert.Single(breach.Last()!["escalations"]!.AsArray());
            Assert.Equal(2, breach.SelectMany(Events).Count(e => e == "BUDGET_EXCEEDED"));
            var tokens = await Run(46);
            Assert.Contains("BUDGET_EXCEEDED", Events(tokens[0]));
            Assert.DoesNotContain("AGENT_RUN", Events(tokens[1]));
            var retry = await Run(65, 2);
            await Run(49);
            await Run(97);
            Assert.Contains(retry.Last()!["events"]!.AsArray(), e => e!["detail"]!.ToString().Contains("next=1970-01-01T00:00:04.001000Z"));
            var role = await Run(51);
            Assert.Contains("EXTERNAL_OUT", Events(role[2]));
            foreach (var keepPause in new[] { true, false })
            {
                var sample = ComparisonCase.Generate(42, 51);
                var failure = new ScenarioDifference(0, "state", "1", "2");
                var errors = new StringWriter();
                async Task<ScenarioDifference?> Trial(ComparisonCase candidate)
                {
                    var request = candidate.Request(dir.FullName, candidate.Manifest());
                    var response = await runtime.InvokeAsync("run_scenario", request);
                    Assert.Null(ScenarioEvidence.Compare(request, response, response));
                    return candidate.Steps.Any(s => s!["op"]!.ToString() == "resume") == keepPause ? failure : null;
                }
                var reduced = await CompareCommand.Shrink(sample, failure, Trial, Path.Combine(dir.FullName, "role"), errors, CancellationToken.None);
                Assert.Empty(errors.ToString());
                Assert.Equal(keepPause ? 3 : 1, reduced.Steps.Count);
                if (!keepPause) Assert.True(JsonNode.DeepEquals(sample.Inputs["roles"]!["Check"]![1], reduced.Inputs["roles"]!["Check"]![0]));
            }
            var memory = await Run(53);
            Assert.Single(memory[1]!["memory"]!["Notes"]!["staged"]!.AsArray());
            Assert.Empty(memory.Last()!["memory"]!["Notes"]!["staged"]!.AsArray());
            var writer = ComparisonCase.Generate(42, 53);
            writer = writer with { Source = writer.Source.Replace("turns 5", "turns 1") };
            writer.Steps.Clear();
            writer.Steps.Add(JsonNode.Parse("""{"op":"submit","envelope":{"envelopeId":"e0","correlationId":"C","sender":"Client","target":"Writer","msgType":"Start","payload":{"id":"A"}}}"""));
            writer.Inputs["models"] = JsonNode.Parse("""{"local":[{"call":{"name":"private_write_Diary","args":{"key":"last","value":"note"}}}]}""");
            var writerRequest = writer.Request(dir.FullName, writer.Manifest());
            var written = await runtime.InvokeAsync("run_scenario", writerRequest);
            Assert.True(written.Ok, written.Describe());
            var finalTurn = written.Result!["steps"]![0]!;
            Assert.Equal("Lead:C:exceeded hard max_turns=1", Assert.Single(finalTurn["escalations"]!.AsArray())!.ToString());
            Assert.Null(ScenarioEvidence.Compare(writerRequest, written, written));
            finalTurn["privateMemory"]![0]!["entries"]!.AsArray().Clear();
            Assert.Throws<InvalidDataException>(() => ScenarioEvidence.Compare(writerRequest, written, written));
            writer = writer with { Source = writer.Source.Replace("turns 1", "turns 5") };
            writer.Inputs["models"]!["local"]![0]!["inputTokens"] = 250000;
            var exactRequest = writer.Request(dir.FullName, writer.Manifest());
            var exact = await runtime.InvokeAsync("run_scenario", exactRequest);
            Assert.True(exact.Ok, exact.Describe());
            Assert.Equal("Lead:C:exceeded hard token budget=250000", Assert.Single(exact.Result!["steps"]![0]!["escalations"]!.AsArray())!.ToString());
            Assert.Null(ScenarioEvidence.Compare(exactRequest, exact, exact));
            var upgrade = await Run(43);
            Assert.NotEqual(upgrade[0]!["lawSha256"]!.ToString(), upgrade[1]!["lawSha256"]!.ToString());
            var drain = ComparisonCase.Generate(42, 43);
            var changed = drain with { Source = drain.Source.Replace("1.0.0", "2.0.0").Replace("n: Int = 0", "n: Int = 0\n extra: Int = 1") };
            drain.Steps.RemoveAt(2);
            drain.Steps[2]!["bundle"] = changed.Manifest();
            drain.Steps[2]!["policy"] = "drain_in_flight";
            var drainRequest = drain.Request(dir.FullName, drain.Manifest());
            var drained = await runtime.InvokeAsync("run_scenario", drainRequest);
            Assert.True(drained.Ok, drained.Describe());
            Assert.Null(ScenarioEvidence.Compare(drainRequest, drained, drained));
            var stored = drained.Result!["steps"]!.AsArray().Last()!["actors"]!.AsArray();
            Assert.Null(stored.Single(a => a!["key"]!.ToString() == "A")!["state"]!["fields"]!["extra"]);
            Assert.Equal(1, stored.Single(a => a!["key"]!.ToString() == "B")!["state"]!["fields"]!["extra"]!.GetValue<int>());
            var retired = ComparisonCase.Generate(42, 97);
            while (retired.Steps.Count > 1) retired.Steps.RemoveAt(1);
            var replacement = retired with { Source = retired.Source.Replace("Desk", "Replacement") };
            retired.Steps.Add(new JsonObject { ["op"] = "hotSwap", ["bundle"] = replacement.Manifest() });
            var request = retired.Request(dir.FullName, retired.Manifest());
            var response = await runtime.InvokeAsync("run_scenario", request);
            Assert.True(response.Ok, response.Describe());
            Assert.Contains("BUNDLE_HOT_SWAPPED", Events(response.Result!["steps"]!.AsArray().Last()));
            Assert.Null(ScenarioEvidence.Compare(request, response, response));
            Assert.Equal(2, (await Run(45)).Last()!["shadow"]!.AsArray().Count);
            Assert.Contains("OUTBOX_BATCH_RETRY_FAILED", (await Run(232)).SelectMany(Events));
            await Run(104, 2027);
        }
        finally { dir.Delete(true); }
    }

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
            foreach (var state in Steps(copy).SelectMany(step => step!["actors"]!.AsArray()).Select(a => a!["state"]!))
            {
                var ids = state["processed_ids"]!.AsArray();
                state["processed_ids"] = new JsonArray(ids.Reverse().Select(id => id!.DeepClone()).ToArray());
            }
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
