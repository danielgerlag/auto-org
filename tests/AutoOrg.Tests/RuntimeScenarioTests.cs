using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public sealed class RuntimeScenarioTests
{
    [Fact]
    public async Task Maf_scenario_contract()
    {
        await using var adapter = new DotNetRuntimeTckAdapter();
        await CheckAsync(adapter);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_scenario_contract()
    {
        await using var adapter = new StdioRuntimeTckAdapter([PythonLangGraphVenvFactAttribute.PythonPath, "-m", "autoorg.tck_adapter"]);
        await CheckAsync(adapter);
    }

    private static JsonObject Bundle(string source) => JsonNode.Parse(OrgBundle.Build(AorgParser.Parse(source), source,
        new ProofAttestation("dev_bfs", true, 1, 1, [], "test")).ToManifestJson())!.AsObject();

    private static JsonObject Submit(string target, string msg, string id) => new()
    {
        ["op"] = "submit",
        ["envelope"] = new JsonObject
        {
            ["envelopeId"] = id, ["correlationId"] = "C", ["target"] = target, ["sender"] = "Client",
            ["msgType"] = msg, ["payload"] = new JsonObject { ["id"] = "K" }
        }
    };

    private static JsonArray Observations(JsonNode? step) => step!["observations"]!.AsArray();
    private static JsonNode Actor(JsonNode? step) => Assert.Single(step!["actors"]!.AsArray())!;
    private static int Count(JsonNode? step) => Actor(step)["state"]!["fields"]!["count"]!.GetValue<int>();
    private static void Order(JsonNode? step, params string[] kinds)
        => Assert.True(Observations(step).Select(o => o!["kind"]!.ToString()).SequenceEqual(kinds), Observations(step).ToJsonString());

    private static async Task CheckAsync(IRuntimeTckAdapter adapter)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            async Task<JsonArray> Run(string source, JsonArray steps, string scripts = "{}", string bindings = "")
            {
                var p = JsonNode.Parse(scripts)!.AsObject();
                p["bundle"] = Bundle(source);
                p["steps"] = steps;
                var path = Path.Combine(dir.FullName, "bindings.toml");
                File.WriteAllText(path, bindings);
                p["bindingsPath"] = path;
                var response = await adapter.InvokeAsync("run_scenario", p);
                Assert.True(response.Ok, response.Describe());
                var results = response.Result!["steps"]!.AsArray();
                Assert.Equal(steps.Count, results.Count);
                return results;
            }

            const string delivery = """
                org Orders version "1.0.0"
                msg Start(id: Id)
                msg Done(id: Id)
                irreversible tool First { save(id: Id) -> Str }
                irreversible tool Second { save(id: Id) -> Str }
                actor Desk[id: Id] {
                  state { count: Int = 0 }
                  on s: Start from Client {
                    count = count + 1
                    call Second.save(id)
                    emit Done(id) -> External
                    call First.save(id)
                  }
                }
                """;
            var results = await Run(delivery, [Submit("Desk", "Start", "a"), new JsonObject { ["op"] = "retry" },
                new JsonObject { ["op"] = "advance", ["ms"] = 1000 }, new JsonObject { ["op"] = "retry" },
                Submit("Desk", "Start", "a")], """{"tools":{"First.save":[{"failure":"temporary"},{}]}}""");
            Order(results[0], "commit", "tool", "output", "tool", "error");
            var calls = Observations(results[0]);
            Assert.Equal("Second", calls[1]!["tool"]!.ToString());
            Assert.Equal("K", calls[1]!["callerKey"]?.ToString());
            Assert.Equal("K", calls[3]!["args"]!["id"]!.ToString());
            Assert.Equal(2, Actor(results[0])["pending_batches"]![0]!["delivered_through"]!.GetValue<int>());
            Assert.Equal("First", calls[0]!["batch"]!["effects"]![2]!["tool_name"]!.ToString());
            Assert.Equal(calls[0]!["batch"]!["effects"]![2]!["idempotency_key"]!.ToString(), calls[3]!["idempotencyKey"]!.ToString());
            Assert.NotEqual(calls[1]!["idempotencyKey"]!.ToString(), calls[3]!["idempotencyKey"]!.ToString());
            Order(results[1]);
            Order(results[3], "tool");
            Assert.Equal(calls[3]!["idempotencyKey"]!.ToString(), Observations(results[3])[0]!["idempotencyKey"]!.ToString());
            Assert.Empty(Actor(results[3])["pending_batches"]!.AsArray());
            Order(results[4]);
            Assert.Equal(1, Count(results[4]));
            Assert.Contains(results[4]!["events"]!.AsArray(), e => e!["eventKind"]!.ToString() == "ACTOR_DEDUP");

            results = await Run(delivery, [Submit("Desk", "Start", "a"), Submit("Desk", "Start", "b"),
                new JsonObject { ["op"] = "resume", ["name"] = "held" },
                new JsonObject { ["op"] = "advance", ["ms"] = 1000 }, new JsonObject { ["op"] = "retry" }],
                """{"tools":{"Second.save":[{"pause":"held"},{}]}}""");
            Order(results[0], "commit", "tool");
            Order(results[1], "commit");
            Order(results[2], "output", "tool");
            Order(results[3]);
            Assert.Single(Actor(results[3])["pending_batches"]!.AsArray());
            Order(results[4], "tool", "output", "tool");
            Assert.Empty(Actor(results[4])["pending_batches"]!.AsArray());

            results = await Run(delivery, [Submit("Desk", "Start", "a"), new JsonObject { ["op"] = "advance", ["ms"] = 1000 }, new JsonObject { ["op"] = "retry" },
                new JsonObject { ["op"] = "hotSwap", ["bundle"] = Bundle(delivery.Replace("Desk", "NewDesk")) }],
                """{"tools":{"First.save":[{"failure":"unknown"},{"failure":"permanent"}]}}""");
            Assert.Equal(1, Actor(results[0])["pending_batches"]![0]!["limited_attempts"]!.GetValue<int>());
            Assert.Contains(Actor(results[2])["pending_batches"]!.AsArray(), b => b!["dead"]?.GetValue<bool>() == true);
            Order(results[3]);
            Assert.True(JsonNode.DeepEquals(Actor(results[2]), Actor(results[3])));

            var withSet = delivery.Replace("count: Int = 0", "count: Int = 0 tags: Set<Str> = {}");
            var withString = withSet.Replace("1.0.0", "1.0.1").Replace("Set<Str> = {}", "Str = \"new\"");
            results = await Run(withSet, [Submit("Desk", "Start", "pinned"),
                new JsonObject { ["op"] = "upgrade", ["policy"] = "drain_in_flight", ["bundle"] = Bundle(withString) }]);
            Order(results[1]);
            Assert.Contains(Actor(results[1])["state"]!["set_fields"]!.AsArray(), f => f!.ToString() == "tags");
            Assert.True(JsonNode.DeepEquals(Actor(results[0]), Actor(results[1])));

            var capped = delivery.Replace("msg Start", "budget Cap { max_latency_ms: 1000 on_exceeded: halt } msg Start");
            results = await Run(capped, [Submit("Desk", "Start", "a"), new JsonObject { ["op"] = "advance", ["ms"] = 1001 },
                Submit("Desk", "Start", "b")], bindings: """
                [tools.Second]
                backend = "native"
                cost_usd_per_call = 0.10
                """);
            Assert.Equal(0.10, results[0]!["budgets"]![0]!["totalUsd"]!.GetValue<double>());
            Assert.Equal(1001, results[1]!["budgets"]![0]!["elapsedMs"]!.GetValue<int>());
            Assert.True(results[2]!["budgets"]![0]!["breached"]!.GetValue<bool>());
            Assert.DoesNotContain(Observations(results[2]), o => o!["kind"]!.ToString() == "tool");

            results = await Run("""
                org Review version "1.0.0"
                msg Start(id: Id)
                judge Screen(body: Str) {
                  model: decision_tier("fast")
                  questions { risky: noul("Risky") }
                }
                extern points(amount: Int) -> Int ensures result >= 0
                actor Desk[id: Id] {
                  state { count: Int = 0 }
                  on s: Start from Client {
                    let risk = judge Screen("request")
                    let n = extern points(5)
                    count = n
                  }
                }
                """, [Submit("Desk", "Start", "a")],
                """{"judges":{"Screen":[{"result":{"risky":false},"inputTokens":4}]},"externs":{"points":[{"result":8}]}}""",
                """
                [judges.decision_tiers.fast]
                provider = "scripted"
                deployment = "local"
                """);
            Order(results[0], "judge", "extern", "commit");
            Assert.Equal(8, Count(results[0]));
            Assert.Equal(4, results[0]!["budgets"]![0]!["totalTokens"]!.GetValue<int>());

            File.WriteAllText(Path.Combine(dir.FullName, "candidate.toml"), "[tunables]\n\"Route#0\" = 0.60\n");
            results = await Run("""
                org Cycle version "1.0.0"
                msg Start(id: Id)
                msg Done(id: Id, route: Str)
                decision Route(risk: Float) -> Str first { risk >= tunable(0.80, 0.50..0.90) => "Review" else => "Auto" }
                actor Desk[id: Id] {
                  state { count: Int = 0 }
                  on s: Start from Client { count = count + 1 emit Start(id) -> Echo }
                  on s: Start from Echo { count = count + 1 emit Start(id) -> Echo }
                }
                stateless actor Echo {
                  on s: Start from Desk { emit Done(s.id, Route(0.70)) -> External emit Start(s.id) -> Desk }
                }
                """, [Submit("Desk", "Start", "a")], bindings: """
                [delivery]
                max_hops = 2
                [shadow]
                tunables_file = "candidate.toml"
                sample_rate = 1.0
                """);
            Assert.Equal(2, Count(results[0]));
            Assert.Contains(results[0]!["events"]!.AsArray(), e => e!["eventKind"]!.ToString() == "DELIVERY_MAX_HOPS_EXCEEDED");
            Assert.Contains(results[0]!["shadow"]!.AsArray(), s => s!["Diverged"]!.GetValue<bool>());
            Assert.Equal("Auto", Assert.Single(Observations(results[0]), o => o!["kind"]!.ToString() == "output")!["payload"]!["route"]!.ToString());

            const string work = """
                org Work version "1.0.0"
                msg Start(id: Id)
                msg Open(id: Id)
                msg Done(id: Id, n: Int)
                readonly tool Lookup { find(id: Id) -> Str }
                actor Desk[id: Id] {
                  state { count: Int = 0 ready: Bool = false }
                  on o: Open from Client { ready = true }
                  reentrant on s: Start from Client {
                    stash_until ready
                    let text = call Lookup.find(id)
                    count = count + 1
                    emit Done(id, count) -> External
                  }
                }
                stateless actor Echo { on s: Start from Client { emit Done(s.id, 9) -> External } }
                """;
            results = await Run(work, [Submit("Desk", "Open", "open"), Submit("Desk", "Start", "slow"),
                Submit("Desk", "Start", "fast"), new JsonObject { ["op"] = "resume", ["name"] = "lookup" },
                Submit("Echo", "Start", "echo")], """{"tools":{"Lookup.find":[{"pause":"lookup"},{}]}}""");
            Order(results[1], "tool");
            Assert.Equal(0, Count(results[1]));
            Assert.Equal(1, Count(results[2]));
            Assert.Equal(2, Count(results[3]));
            Order(results[3], "commit", "output");
            Order(results[4], "output");
            Assert.Equal(["EXTERNAL_IN", "ACTOR_TURN", "EXTERNAL_OUT"],
                results[4]!["events"]!.AsArray().Select(e => e!["eventKind"]!.ToString()));
            Assert.Equal(2, Count(results[4]));

            var failed = await Run("""
                org StatelessFailure version "1.0.0"
                msg Start(id: Id)
                irreversible tool Sink { send(id: Id) -> Str }
                stateless actor Echo { on s: Start from Client { call Sink.send(s.id) } }
                """, [Submit("Echo", "Start", "failed")], """{"tools":{"Sink.send":[{"failure":"permanent"}]}}""");
            Order(failed[0], "tool", "error");
            Assert.Contains(failed[0]!["events"]!.AsArray(), e => e!["eventKind"]!.ToString() == "ACTOR_TURN");

            var next = Bundle(work.Replace("1.0.0", "1.0.1"));
            results = await Run(work, [Submit("Desk", "Start", "a"), Submit("Desk", "Open", "b"),
                new JsonObject { ["op"] = "hotSwap", ["bundle"] = next },
                new JsonObject { ["op"] = "upgrade", ["bundle"] = Bundle(work) }]);
            Assert.Single(Actor(results[0])["state"]!["stashed_envelopes"]!.AsArray());
            Order(results[0], "commit");
            Assert.Equal(1, Count(results[1]));
            Order(results[2]);
            Assert.Equal(next["lawSha256"]!.ToString(), results[2]!["lawSha256"]!.ToString());
            Order(results[3]);
            Assert.Equal(1, Count(results[3]));

            results = await Run("""
                org Tasks version "1.0.0"
                msg Start(id: Id)
                role Lead sla 1h timeout expire
                approval Check(id: Id) { prompt "Proceed?" }
                actor Desk[id: Id] {
                  state { count: Int = 0 }
                  on s: Start from Client { assign Check(id) -> Lead on_hash id }
                  on r: Check from Lead { require r.approved count = count + 1 }
                  on timeout Check { count = count + 2 }
                }
                """, [Submit("Desk", "Start", "one"), Submit("Desk", "Start", "two")],
                """{"roles":{"Check":[{"response":{"approved":true}},{"timedOut":true}]}}""");
            Order(results[0], "commit", "role", "commit");
            Assert.Equal(1, Count(results[0]));
            Assert.Equal(3, Count(results[1]));

            results = await Run("""
                org Notes version "1.0.0"
                msg Start(id: Id)
                msg Done(id: Id)
                role Lead sla 1h timeout expire
                memory NotesStore : kv Internal
                memory Audit : log Internal
                group Authors { NotesStore: read | propose }
                group Editors { NotesStore: read | curate Audit: append }
                agent Writer {
                  model "worker" turns 5
                  memory Authors
                  receives Start
                  emits Done -> External
                  escalates Lead
                  "Take notes."
                }
                actor Editor[id: Id] {
                  memory Editors
                  state { count: Int = 0 }
                  on s: Start from Client {
                    count = count + 1
                    curate NotesStore("item")
                    append Audit("worked")
                  }
                }
                """, [Submit("Writer", "Start", "a"), new JsonObject { ["op"] = "advance", ["ms"] = 2000 },
                    new JsonObject { ["op"] = "resume", ["name"] = "modelRetry" }, Submit("Editor", "Start", "b"),
                    new JsonObject { ["op"] = "write", ["agent"] = "Writer", ["store"] = "NotesStore", ["value"] = "bad" }],
                """
                {"models":{"local":[{"failure":"temporary"},
                  {"call":{"name":"propose_memory_NotesStore","args":{"lesson":"item"}},"inputTokens":7},
                  {"call":{"name":"emit_Done_to_External","args":{"id":"K"}},"outputTokens":5},{}]}}
                """, """
                [models.tiers.worker]
                provider = "scripted"
                deployment = "local"
                """);
            Order(results[0], "model", "modelRetry");
            Assert.Equal(2000, Observations(results[0])[1]!["delayMs"]!.GetValue<int>());
            Assert.Contains(Observations(results[0])[0]!["tools"]!.AsArray(), t => t!.ToString() == "propose_memory_NotesStore");
            Order(results[2], "model", "model", "model", "output");
            Assert.Equal(12, results[2]!["budgets"]![0]!["totalTokens"]!.GetValue<int>());
            Assert.Single(results[2]!["memory"]!["NotesStore"]!["staged"]!.AsArray());
            Assert.Empty(results[3]!["memory"]!["NotesStore"]!["staged"]!.AsArray());
            Assert.Equal("worked", results[3]!["memory"]!["Audit"]!["canonical"]![0]!.ToString());
            Order(results[4], "error");

            var badSchedule = new JsonObject
            {
                ["bundle"] = Bundle(work), ["bindingsPath"] = Path.Combine(dir.FullName, "bindings.toml"),
                ["steps"] = new JsonArray(Submit("Desk", "Open", "o"), Submit("Desk", "Start", "a")),
                ["tools"] = JsonNode.Parse("""{"Lookup.find":[{"pause":"forgotten"}]}""")
            };
            var refused = await adapter.InvokeAsync("run_scenario", badSchedule.DeepClone().AsObject());
            Assert.False(refused.Ok);
            Assert.Equal("ADAPTER_ERROR", refused.ErrorCode);
            Assert.Contains("Unreleased", refused.ErrorMessage);
            foreach (var pause in new JsonNode?[] { 0, null, "", "modelRetry" })
            {
                badSchedule["tools"]!["Lookup.find"]![0]!["pause"] = pause;
                var invalidPause = await adapter.InvokeAsync("run_scenario", badSchedule.DeepClone().AsObject());
                Assert.False(invalidPause.Ok);
                Assert.Equal("ADAPTER_ERROR", invalidPause.ErrorCode);
            }
            badSchedule.Remove("tools");
            foreach (var answer in JsonNode.Parse("""[{"call":null},{"call":{"name":"f","args":null}},{"inputTokens":null}]""")!.AsArray())
            {
                badSchedule["models"] = new JsonObject { ["model"] = new JsonArray(answer!.DeepClone()) };
                var invalidAnswer = await adapter.InvokeAsync("run_scenario", badSchedule.DeepClone().AsObject());
                Assert.False(invalidAnswer.Ok);
                Assert.Equal("ADAPTER_ERROR", invalidAnswer.ErrorCode);
            }
            badSchedule.Remove("models");
            badSchedule["steps"] = JsonNode.Parse("""[{"op":"write","agent":"Worker","store":"Audit","key":42,"value":"invalid"}]""");
            var invalidKey = await adapter.InvokeAsync("run_scenario", badSchedule);
            Assert.False(invalidKey.Ok);
            Assert.Equal("ADAPTER_ERROR", invalidKey.ErrorCode);
            var malformed = Submit("Desk", "Open", "bad");
            badSchedule["steps"] = new JsonArray(malformed);
            foreach (var explicitNull in new[] { true, false })
            {
                if (explicitNull) malformed["envelope"]!["payload"] = null;
                else malformed["envelope"]!.AsObject().Remove("payload");
                var invalidPayload = await adapter.InvokeAsync("run_scenario", badSchedule.DeepClone().AsObject());
                Assert.False(invalidPayload.Ok);
                Assert.Equal("ADAPTER_ERROR", invalidPayload.ErrorCode);
            }
        }
        finally { dir.Delete(recursive: true); }
    }
}
