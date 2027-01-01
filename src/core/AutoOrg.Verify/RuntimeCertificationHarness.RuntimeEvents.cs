using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class RuntimeCertificationHarness
{
    private const string TckRuntimeEventsSpec = """
        org TckEventsOrg version "1.0.0"
        msg Open(id: Id)
        msg Ask(id: Id, body: Str, score: Int)
        msg Question(id: Id, body: Str)
        msg Answer(id: Id, text: Str)
        msg Ping(id: Id)
        msg Pong(id: Id)
        msg Pass(id: Id)

        readonly tool LookupApi { find(id: Id) -> Str cost_usd: 0.5 }
        irreversible tool AuditApi { note(id: Id) -> Str cost_usd: 0.25 }
        extern clamp_bonus(amount: Int) -> Int ensures result >= 0

        judge Screen(body: Str) {
          model: decision_tier("screen")
          questions { risky: noul("Risky") }
        }

        decision Tier(score: Int) -> Str first {
          score > 5 => "High"
          else      => "Low"
        }

        role Lead sla 1h timeout expire

        actor Desk[id: Id] {
          state { ready: Bool = false asked: Int = 0 }
          on o: Open from Client { ready = true }
          on a: Ask from Client {
            stash_until ready
            let screen = judge Screen(a.body)
            let bonus = extern clamp_bonus(a.score)
            let tier = Tier(bonus)
            let found = call LookupApi.find(id)
            asked = asked + 1
            call AuditApi.note(id)
            emit Question(id, tier) -> Helper
          }
        }

        agent Helper {
          model "worker" turns 4
          decisions Tier
          receives Question
          emits Answer -> External
          escalates Lead
          "Answer the question."
        }

        actor Loop[id: Id] {
          state { turns: Int = 0 }
          on o: Open from Client { turns = turns + 1 emit Ping(id) -> Echo }
          on p: Pong from Echo { turns = turns + 1 emit Ping(id) -> Echo }
        }

        agent Echo {
          model "worker" turns 2
          receives Ping
          emits Pong -> Loop
          escalates Lead
          "Answer the ping."
        }

        agent Relay {
          model "worker" turns 3
          receives Pass
          emits Pass -> Mirror
          emits Answer -> External
          escalates Lead
          "Pass it on."
        }

        agent Mirror {
          model "worker" turns 3
          receives Pass
          emits Pass -> Relay
          emits Answer -> External
          escalates Lead
          "Pass it back."
        }
        """;

    // -------------------------------------------------------------------------
    // Suite 15: Model failures (record, retry or escalate) and the flight events every host reads
    // -------------------------------------------------------------------------
    private static async Task RunSuite15RuntimeEventsAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        var spec = AorgParser.Parse(TckRuntimeEventsSpec);
        var bundle = ParseBundleObj(OrgBundle.Build(spec, TckRuntimeEventsSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));
        await using var model = new TckModelServer();

        async Task<EventsRun> RunAsync(string behavior, string[] messages, int? maxAttempts = null, bool hotSwap = false, string target = "Desk", int maxHops = 0,
            string extraBindings = "", JsonObject? swapTo = null, string[]? afterSwap = null)
        {
            var bindings = Path.Combine(tmpDir, $"events-{behavior}-{maxAttempts}.toml");
            File.WriteAllText(bindings, $"""
                [delivery]
                max_hops = {maxHops}

                [openrouter]
                api_key = "tck"
                base_url = "{model.BaseUrl}"

                [models.tiers.worker]
                provider = "openrouter"
                deployment = "{behavior}"
                input_usd_per_1m = 10.0
                output_usd_per_1m = 20.0

                [judges.decision_tiers.screen]
                provider = "openrouter"
                deployment = "{TckModelServer.Judge}"
                input_usd_per_1m = 100.0
                output_usd_per_1m = 200.0

                {extraBindings}
                """);
            // A message is named by its type, or by its type and an envelope suffix, as in "Question:2".
            JsonArray Envelopes(string[] names) => new(names.Select(name => (JsonNode)new JsonObject
            {
                ["envelopeId"] = $"ev-{name}",
                ["correlationId"] = "EV",
                ["sender"] = name.StartsWith("Question", StringComparison.Ordinal) ? "Desk" : "Client",
                ["target"] = target,
                ["msgType"] = name.Split(':')[0],
                ["payload"] = name.Split(':')[0] switch
                {
                    "Ask" => new JsonObject { ["id"] = "A", ["body"] = "help", ["score"] = 9 },
                    "Question" => new JsonObject { ["id"] = "A", ["body"] = "help" },
                    _ => new JsonObject { ["id"] = "A" }
                }
            }).ToArray());
            var parameters = new JsonObject
            {
                ["bundle"] = bundle.DeepClone(),
                ["bindingsPath"] = bindings,
                ["envelopes"] = Envelopes(messages),
                ["hotSwap"] = hotSwap || swapTo is not null
            };
            if (swapTo is not null) parameters["hotSwapBundle"] = swapTo.DeepClone();
            if (afterSwap is not null) parameters["envelopesAfterHotSwap"] = Envelopes(afterSwap);
            if (maxAttempts is { } limit) parameters["outboxMaxAttempts"] = limit;
            return new EventsRun(await adapter.InvokeAsync("runtime_events_test", parameters, ct).ConfigureAwait(false));
        }

        var rejected = await RunAsync(TckModelServer.Reject, ["Open", "Ask"]).ConfigureAwait(false);
        checks.Add(new("15.1", "A model failure that cannot be retried is recorded and escalated, and the batch is acknowledged",
            rejected.Acknowledged && rejected.Outputs.Count == 0 && model.CallsTo(TckModelServer.Reject) == 1 && rejected.Count("AGENT_ERROR") == 1
            && rejected.Count("AGENT_RUN") == 0 && rejected.EscalatedOnce("AGENT_ERROR_ESCALATE"), rejected.Summary));

        var dropped = await RunAsync(TckModelServer.Drop, ["Open", "Ask"]).ConfigureAwait(false);
        checks.Add(new("15.2", "A transient model failure without side effects fails the outbox batch for a retry and does not escalate",
            dropped.FailedBatch("ev-Ask", "EV", dead: false, delivered: 1) && dropped.Outputs.Count == 0 && dropped.Escalations.Count == 0 && dropped.Count("AGENT_ERROR") == 1
            && dropped.Count("OUTBOX_BATCH_RETRY_FAILED") == 1 && dropped.Count("AGENT_ERROR_ESCALATE") == 0, dropped.Summary));

        var dead = await RunAsync(TckModelServer.Drop, ["Open", "Ask"], maxAttempts: 1).ConfigureAwait(false);
        checks.Add(new("15.3", "A batch dead-lettered on an agent emit escalates to the agent's role",
            dead.FailedBatch("ev-Ask", "EV", dead: true, delivered: 1) && dead.Outputs.Count == 0 && dead.Count("OUTBOX_BATCH_DEAD") == 1
            && dead.EscalatedOnce("AGENT_ERROR_ESCALATE"), dead.Summary));

        var usedTool = await RunAsync(TckModelServer.ToolThenDrop, ["Open", "Ask"]).ConfigureAwait(false);
        checks.Add(new("15.4", "A transient model failure after a tool call escalates instead of running the turn again",
            usedTool.Acknowledged && usedTool.Outputs.Count == 0 && usedTool.Count("AGENT_DECIDE_SIM") == 1 && usedTool.Count("AGENT_ERROR") == 1
            && usedTool.EscalatedOnce("AGENT_ERROR_ESCALATE"), usedTool.Summary));

        // Ask is stashed until Open arrives, and the second Open is a duplicate.
        var answered = await RunAsync(TckModelServer.Answer, ["Ask", "Open", "Open"], hotSwap: true).ConfigureAwait(false);
        string[] names =
        [
            "EXTERNAL_IN", "ACTOR_STASHED", "ACTOR_DEDUP", "JUDGE_EVAL", "EXTERN_FN_CALL", "ACTOR_TOOL_CALL", "DECISION_EVAL", "ACTOR_TURN",
            "OUTBOX_IRREVERSIBLE_CALL", "AGENT_EMIT", "AGENT_RUN", "EXTERNAL_OUT", "BUNDLE_HOT_SWAPPED"
        ];
        var missing = names.Where(n => answered.Count(n) == 0).ToList();
        bool recorded = answered.Acknowledged && missing.Count == 0 && answered.Answers("EV", 1, "Helper")
            && answered.ToolCalls.Count == 2 && answered.ToolCalls.Any(c => c["op"]?.ToString() == "find")
            && answered.ToolCalls.Any(c => c["op"]?.ToString() == "note" && !string.IsNullOrWhiteSpace(c["idempotencyKey"]?.GetValue<string>()));
        checks.Add(new("15.5", "Flight events use the canonical names and match the tool calls and output", recorded,
            recorded ? $"{names.Length} names seen" : $"missing: {string.Join(", ", missing)}; {answered.Summary}"));

        var runs = new[] { rejected, dropped, dead, usedTool, answered };
        var malformed = runs.SelectMany(r => r.Events).Where(e => !HasFlightFields(e)).Take(3).Select(e => e.ToJsonString()).ToList();
        checks.Add(new("15.6", "Every flight event carries the canonical fields with their types",
            malformed.Count == 0 && runs.All(r => r.Valid && r.Events.Count > 0),
            malformed.Count == 0 ? $"{runs.Sum(r => r.Events.Count)} events checked" : string.Join(" ", malformed)));

        var usage = new (string Kind, int Input, int Output, double? Cost)[]
        {
            ("AGENT_RUN", 200, 20, 0.0024), ("JUDGE_EVAL", 40, 2, 0.0044), ("ACTOR_TOOL_CALL", 0, 0, 0.5),
            ("OUTBOX_IRREVERSIBLE_CALL", 0, 0, 0.25), ("ACTOR_TURN", 0, 0, null)
        };
        var wrong = usage.Where(u => !answered.Reports(u.Kind, u.Input, u.Output, u.Cost)).Select(u => u.Kind).ToList();
        if (!usedTool.Reports("AGENT_ERROR", 100, 10, 0.0012)) wrong.Add("AGENT_ERROR");
        checks.Add(new("15.7", "Model, judge and tool events report the tokens and cost that were used, including before a failure", wrong.Count == 0,
            wrong.Count == 0 ? "tokens and costs match" : $"wrong usage: {string.Join(", ", wrong)}; {answered.Usage} {usedTool.Usage}"));

        var cycle = await RunAsync(TckModelServer.Echo, ["Open"], target: "Loop", maxHops: 2).ConfigureAwait(false);
        checks.Add(new("15.8", "[delivery].max_hops counts an actor's emits, not an agent's messages to an actor, and stops an actor-agent cycle",
            cycle.Acknowledged && cycle.Escalations.Count == 0 && cycle.Count("ACTOR_TURN") == 3 && cycle.Count("AGENT_RUN") == 2
            && model.CallsTo(TckModelServer.Echo) == 4 && cycle.Dropped(1, "Loop[A]", "Ping -> Echo"), cycle.Summary));

        var limited = await RunAsync(TckModelServer.RateLimit, ["Open", "Ask"]).ConfigureAwait(false);
        int calls = model.CallsTo(TckModelServer.RateLimit);
        checks.Add(new("15.9", "A rate limit is retried 3 times in the turn, by one layer only, and then left to the outbox batch",
            limited.FailedBatch("ev-Ask", "EV", dead: false, delivered: 1) && limited.Outputs.Count == 0 && limited.Escalations.Count == 0
            && limited.Count("MODEL_RATE_LIMIT_RETRY") == 3 && calls == 4,
            $"calls={calls} {limited.Summary}"));

        var usedSandbox = await RunAsync(TckModelServer.SandboxThenDrop, ["Open", "Ask"], extraBindings: $"""
            [sandboxes]
            backend = "local_dir"
            root_dir = '{Path.Combine(tmpDir, "events-sandboxes")}'

            [sandboxes.profiles.desk]
            egress = "deny_all"

            [agents.Helper]
            sandbox_profile = "desk"
            """).ConfigureAwait(false);
        checks.Add(new("15.10", "A transient model failure after a sandbox tool call escalates instead of running the turn again",
            usedSandbox.Acknowledged && usedSandbox.Outputs.Count == 0 && usedSandbox.Count("AGENT_ERROR") == 1
            && usedSandbox.EscalatedOnce("AGENT_ERROR_ESCALATE"), usedSandbox.Summary));

        var redelivered = await RunAsync(TckModelServer.AnswerThenDrop, ["Question", "Question"], target: "Helper").ConfigureAwait(false);
        checks.Add(new("15.11", "After a model failure, a redelivered message sends what the agent already emitted instead of running the turn again",
            redelivered.Acknowledged && redelivered.Escalations.Count == 0 && redelivered.ReplayedAnswers("Helper")
            && redelivered.Count("AGENT_ERROR") == 1 && redelivered.Count("AGENT_EMIT") == 1
            && redelivered.Count("AGENT_DUPLICATE_IGNORED") == 1 && redelivered.Count("EXTERNAL_OUT") == 2, redelivered.Summary));

        var unboundSource = TckRuntimeEventsSpec.Replace("model \"worker\"", "model \"unbound\"", StringComparison.Ordinal);
        var unbound = ParseBundleObj(OrgBundle.Build(AorgParser.Parse(unboundSource), unboundSource, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));
        var swapped = await RunAsync(TckModelServer.Answer, ["Question"], target: "Helper", swapTo: unbound, afterSwap: ["Question", "Question:2"]).ConfigureAwait(false);
        checks.Add(new("15.12", "A message the agent already handled is a duplicate even when a hot swap left the agent unable to run",
            swapped.Valid && swapped.Errors is [var error] && error["envelopeId"]?.ToString() == "ev-Question:2"
            && swapped.ReplayedAnswers("Helper") && swapped.Count("AGENT_RUN") == 1 && swapped.Count("BUNDLE_HOT_SWAPPED") == 1
            && swapped.Count("AGENT_DUPLICATE_IGNORED") == 1, swapped.Summary));

        // Each turn passes the message on and also answers outside. The redelivery replays all three turns.
        var relayed = await RunAsync(TckModelServer.Pass, ["Pass", "Pass"], target: "Relay", maxHops: 2).ConfigureAwait(false);
        checks.Add(new("15.13", "[delivery].max_hops stops agents that only message each other, at the same message again after a redelivery",
            relayed.Acknowledged && relayed.Escalations.Count == 0 && relayed.Count("AGENT_RUN") == 3 && relayed.Count("AGENT_DUPLICATE_IGNORED") == 3
            && model.CallsTo(TckModelServer.Pass) == 9 && relayed.Dropped(2, "Agent:Relay", "Pass -> Mirror")
            && relayed.ReplayedAnswers("Relay", "Mirror", "Relay") && relayed.Count("EXTERNAL_OUT") == 6, relayed.Summary));
    }

    private static bool HasFlightFields(JsonObject e)
    {
        static bool Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out _);
        static bool Whole(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var i) && i >= 0;
        return Text(e["timestamp"]) && DateTimeOffset.TryParse(e["timestamp"]!.GetValue<string>(), out _)
            && Text(e["correlationId"]) && Text(e["principal"]) && Text(e["eventKind"]) && Text(e["detail"])
            && Whole(e["latencyMs"]) && Whole(e["inputTokens"]) && Whole(e["outputTokens"])
            && e.ContainsKey("costUsd") && (e["costUsd"] is null || e["costUsd"] is JsonValue c && c.TryGetValue<double>(out var usd) && usd >= 0);
    }

    private sealed class EventsRun(TckResponse response)
    {
        private static List<JsonObject> Rows(TckResponse response, string name)
            => response.Result?[name]?.AsArray().Select(e => e!.AsObject()).ToList() ?? [];

        public List<JsonObject> Events { get; } = Rows(response, "events");
        public List<string> Escalations { get; } = response.Result?["escalations"]?.AsArray().Select(e => e!.GetValue<string>()).ToList() ?? [];
        public List<JsonObject> Errors { get; } = Rows(response, "errors");
        public List<JsonObject> Outputs { get; } = Rows(response, "outputs");
        public List<JsonObject> ToolCalls { get; } = Rows(response, "toolCalls");
        private List<JsonObject> Batches { get; } = Rows(response, "batches");
        public bool Valid => response.Ok && response.Result is { } result && result["events"] is JsonArray
            && result["escalations"] is JsonArray && result["batches"] is JsonArray && result["errors"] is JsonArray
            && result["outputs"] is JsonArray && result["toolCalls"] is JsonArray && Errors.All(e => !string.IsNullOrEmpty(e["type"]?.ToString()));
        public bool Acknowledged => Valid && Batches.Count == 0 && Errors.Count == 0;

        public bool FailedBatch(string envelope, string correlation, bool dead, int delivered)
            => Valid && Errors is [var error] && error["envelopeId"]?.ToString() == envelope
                && Batches is [var batch] && !string.IsNullOrEmpty(batch["batchId"]?.ToString())
                && batch["inputEnvelopeId"]?.ToString() == envelope && batch["correlationId"]?.ToString() == correlation
                && batch["dead"]?.GetValue<bool>() == dead && batch["attempts"]?.GetValue<int>() == 1
                && batch["deliveredThrough"]?.GetValue<int>() == delivered;

        public bool Answers(string correlation, int count, params string[] senders) => Outputs.Count == count && Outputs.All(o =>
            o["correlationId"]?.ToString() == correlation && o["msgType"]?.ToString() == "Answer"
            && !string.IsNullOrEmpty(o["envelopeId"]?.ToString()) && senders.Contains(o["sender"]?.ToString())
            && o["payload"]?["id"]?.ToString() == "A" && o["payload"]?["text"]?.ToString() == "ok");

        public bool ReplayedAnswers(params string[] senders)
        {
            var first = Outputs.Take(senders.Length).ToList();
            return Answers("EV", 2 * senders.Length, senders) && first.Select(o => o["sender"]?.ToString()).SequenceEqual(senders)
                && first.Select(o => o["envelopeId"]?.ToString()).Distinct().Count() == senders.Length
                && first.Zip(Outputs.Skip(senders.Length), JsonNode.DeepEquals).All(same => same);
        }

        public bool Dropped(int count, string principal, string emit) => Count("DELIVERY_MAX_HOPS_EXCEEDED") == count
            && Events.Count(e => e["eventKind"]?.ToString() == "DELIVERY_MAX_HOPS_EXCEEDED" && e["principal"]?.ToString() == principal
                && e["correlationId"]?.ToString() == "EV" && e["detail"]?.ToString() == $"dropped emit {emit} at hop 3 (max_hops=2)") == count;

        public string Summary => response.Ok
            ? $"batches={response.Result?["batches"]?.ToJsonString()} errors={response.Result?["errors"]?.ToJsonString()} outputs={response.Result?["outputs"]?.ToJsonString()} escalations=[{string.Join(", ", Escalations)}] events=[{string.Join(", ", Events.Select(e => e["eventKind"]))}]"
            : $"{response.ErrorCode}: {response.ErrorMessage}";

        public string Usage => string.Join(" ", Events.Where(e => e["costUsd"] is not null)
            .Select(e => $"{e["eventKind"]}={e["inputTokens"]}/{e["outputTokens"]}/{e["costUsd"]}"));

        public int Count(string kind) => Events.Count(e => e["eventKind"]?.ToString() == kind);

        public bool EscalatedOnce(string kind) => Count(kind) == 1
            && Escalations is [var only] && only.StartsWith("Lead:EV:ModelError:", StringComparison.Ordinal);

        public bool Reports(string kind, int input, int output, double? cost)
        {
            var found = Events.Where(e => e["eventKind"]?.ToString() == kind).ToList();
            return Valid && found.Count > 0 && found.All(e => HasFlightFields(e)
                && e["inputTokens"]!.GetValue<int>() == input && e["outputTokens"]!.GetValue<int>() == output
                && (cost is null ? e["costUsd"] is null : e["costUsd"] is not null && Math.Abs(e["costUsd"]!.GetValue<double>() - cost.Value) < 1e-9));
        }
    }

    /// <summary>
    /// A loopback OpenAI-compatible chat endpoint whose behavior is chosen by the requested model name, so a runtime
    /// under test fails through its own model client.
    /// </summary>
    private sealed class TckModelServer : IAsyncDisposable
    {
        public const string Answer = "tck-answer", Reject = "tck-reject", Drop = "tck-drop", ToolThenDrop = "tck-tool-then-drop", Judge = "tck-judge", Echo = "tck-echo",
            RateLimit = "tck-rate-limit", SandboxThenDrop = "tck-sandbox-then-drop", AnswerThenDrop = "tck-answer-then-drop", Pass = "tck-pass";

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly Task _accept;

        public TckModelServer()
        {
            _listener.Start();
            _accept = AcceptAsync();
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";

        public int CallsTo(string behavior) => _calls.GetValueOrDefault(behavior);

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
                _ = ServeAsync(client);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var request = await ReadBodyAsync(stream, _stop.Token).ConfigureAwait(false);
                    var call = request?["model"]?.ToString() is { } behavior ? _calls.AddOrUpdate(behavior, 1, (_, count) => count + 1) : 0;
                    if (request is null || Respond(request, call) is not { } response) return;
                    // Keeps the retries short. A runtime waits at least half a second whatever the header says.
                    var retryAfter = response.Status.StartsWith("429", StringComparison.Ordinal) ? "retry-after-ms: 1\r\n" : "";
                    var body = Encoding.UTF8.GetBytes(response.Body.ToJsonString());
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {response.Status}\r\nContent-Type: application/json\r\n{retryAfter}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, _stop.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body, _stop.Token).ConfigureAwait(false);
                    // Closing with unread request bytes would reset the connection and could lose the reply.
                    client.Client.Shutdown(SocketShutdown.Send);
                    await stream.CopyToAsync(Stream.Null, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or System.Text.Json.JsonException) { }
            }
        }

        /// <summary>The reply, or null to close the connection without one.</summary>
        private static (string Status, JsonObject Body)? Respond(JsonObject request, int call)
        {
            bool afterTool = request["messages"]?.AsArray().LastOrDefault()?["role"]?.ToString() == "tool";
            return request["model"]?.ToString() switch
            {
                AnswerThenDrop when afterTool => null,
                Answer or AnswerThenDrop => ("200 OK", afterTool ? Completion("done", 100, 10)
                    : Completion("", 100, 10, "emit_Answer_to_External", new JsonObject { ["id"] = "A", ["text"] = "ok" })),
                Echo when call > 20 => ("400 Bad Request", Error("tck: the cycle was not stopped")),
                Echo => ("200 OK", afterTool ? Completion("done", 100, 10)
                    : Completion("", 100, 10, "emit_Pong_to_Loop", new JsonObject { ["id"] = "A" })),
                // A runtime that never stops the agents must fail the check, not hang it.
                Pass when call > 50 => ("400 Bad Request", Error("tck: the agents were not stopped")),
                Pass => ("200 OK", PassOn(request)),
                ToolThenDrop when !afterTool => ("200 OK", Completion("", 100, 10, "decide_Tier", new JsonObject { ["score"] = 1 })),
                SandboxThenDrop when !afterTool => ("200 OK", Completion("", 100, 10, "sandbox_list_files", [])),
                RateLimit => ("429 Too Many Requests", Error("tck rate limit")),
                Judge => ("200 OK", Completion("0", 40, 2)),
                Reject => ("400 Bad Request", Error("tck rejection")),
                null => ("411 Length Required", Error("The TCK model endpoint needs a JSON body with a Content-Length header.")),
                _ => null
            };
        }

        /// <summary>Passes the message to the other agent, answers outside, and then ends the turn.</summary>
        private static JsonObject PassOn(JsonObject request)
        {
            var next = request["tools"]!.AsArray().Select(t => t!["function"]!["name"]!.ToString())
                .Single(name => name.StartsWith("emit_Pass_to_", StringComparison.Ordinal));
            return request["messages"]!.AsArray().Count(m => m?["role"]?.ToString() == "tool") switch
            {
                0 => Completion("", 100, 10, next, new JsonObject { ["id"] = "A" }),
                1 => Completion("", 100, 10, "emit_Answer_to_External", new JsonObject { ["id"] = "A", ["text"] = "ok" }),
                _ => Completion("done", 100, 10)
            };
        }

        private static JsonObject Error(string message)
            => new() { ["error"] = new JsonObject { ["message"] = message, ["type"] = "invalid_request_error" } };

        private static JsonObject Completion(string text, int input, int output, string? tool = null, JsonObject? arguments = null)
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = text };
            if (tool is not null)
                message["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call-1",
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments!.ToJsonString() }
                });
            return new JsonObject
            {
                ["id"] = "tck",
                ["object"] = "chat.completion",
                ["created"] = 0,
                ["model"] = "tck",
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0, ["message"] = message, ["finish_reason"] = tool is null ? "stop" : "tool_calls"
                }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output }
            };
        }

        /// <summary>The JSON body, empty when no Content-Length was sent, or null when the client disconnected.</summary>
        private static async Task<JsonObject?> ReadBodyAsync(NetworkStream stream, CancellationToken ct)
        {
            var received = new MemoryStream();
            var buffer = new byte[8192];
            int bodyStart = -1, length = 0;
            while (bodyStart < 0 || received.Length < bodyStart + length)
            {
                int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) return null;
                received.Write(buffer, 0, read);
                if (bodyStart >= 0) continue;
                var text = Encoding.Latin1.GetString(received.GetBuffer(), 0, (int)received.Length);
                int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0) continue;
                bodyStart = end + 4;
                foreach (var line in text[..end].Split("\r\n"))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
            return length == 0 ? [] : JsonNode.Parse(received.GetBuffer().AsSpan(bodyStart, length))?.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            // The loop ends first: accepting on a stopped listener is an error.
            _stop.Cancel();
            await _accept.ConfigureAwait(false);
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
