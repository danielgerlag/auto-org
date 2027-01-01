using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal sealed record ScenarioDifference(int Step, string Field, string Left, string Right);

internal static class ScenarioEvidence
{
    internal static ScenarioDifference? Compare(JsonObject request, TckResponse left, TckResponse right)
    {
        JsonArray Read(TckResponse response, string side)
        {
            if (!response.Ok || response.Result?["steps"] is not JsonArray steps || steps.Count != request["steps"]!.AsArray().Count)
                throw new InvalidDataException($"{side}: " + (response.Ok ? "missing or wrong step count" : response.Describe()));
            var copy = steps.DeepClone().AsArray();
            var correlations = new HashSet<string>();
            var actors = new HashSet<(string, string)>();
            var positions = new Dictionary<(string, string), int>();
            var history = new Dictionary<(string, string), ActorHistory>();
            int paused = 0;
            for (int i = 0; i < copy.Count; i++)
            {
                try
                {
                    var input = request["steps"]![i]!;
                    if (input["envelope"] is { } env) correlations.Add(env["correlationId"]!.ToString());
                    if (copy[i] is not JsonObject step) throw new InvalidDataException("Missing step object");
                    Normalize(step, request["bundle"]!["ir"]!, input, correlations, actors, paused);
                    CheckHistory(request, step, positions, history);
                    paused = step["paused"]!.AsArray().Count;
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
                {
                    throw new InvalidDataException($"{side}, step {i + 1}: {ex.Message}", ex);
                }
            }
            if (paused != 0) throw new InvalidDataException($"{side}: outstanding pauses");
            return copy;
        }
        var a = Read(left, "left");
        var b = Read(right, "right");
        for (int i = 0; i < a.Count; i++)
            if (Diff(i, "", a[i], b[i]) is { } d) return d;
        return null;
    }

    private sealed class ActorHistory
    {
        public List<string> Stashed { get; } = [];
        public HashSet<string> Processed { get; } = [];
    }

    private static void CheckHistory(JsonObject request, JsonObject step, Dictionary<(string, string), int> positions,
        Dictionary<(string, string), ActorHistory> history)
    {
        void Answer(JsonObject row, string section, string key)
        {
            int index = positions.GetValueOrDefault((section, key));
            positions[(section, key)] = index + 1;
            var script = request[section]?[key]?.AsArray();
            var expected = script == null ? new JsonObject() : script[Math.Min(index, script.Count - 1)];
            if (!JsonNode.DeepEquals(row["index"], index) || !JsonNode.DeepEquals(expected, row["answer"]))
                throw new InvalidDataException($"Invalid scripted answer for {section}.{key} at index {index}");
        }

        foreach (var row in Rows(step, "observations"))
        {
            switch (row["kind"]!.ToString())
            {
                case "tool": Answer(row, "tools", $"{row["tool"]}.{row["op"]}"); break;
                case "extern": Answer(row, "externs", row["name"]!.ToString()); break;
                case "commit":
                    var key = (row["actorName"]!.ToString(), row["key"]!.ToString());
                    if (!history.TryGetValue(key, out var prior)) history[key] = prior = new();
                    if (row["batch"] == null && Rows(step, "events").Any(e => e["eventKind"]!.ToString() == "ACTOR_STASHED"
                        && e["principal"]!.ToString() == $"{key.Item1}[{key.Item2}]"))
                        prior.Stashed.Add(row["envelopeId"]!.ToString());
                    else
                    {
                        var replayed = row["batch"] is JsonObject batch
                            ? Rows(batch, "replay_envelopes").Select(e => e["envelope_id"]!.ToString()) : [];
                        if (!prior.Stashed.SequenceEqual(replayed))
                            throw new InvalidDataException($"Inconsistent replay for {key}");
                        prior.Stashed.Clear();
                        prior.Processed.Add(row["envelopeId"]!.ToString());
                    }
                    break;
            }
        }
        foreach (var actor in Rows(step, "actors"))
        {
            var key = (actor["actor_name"]!.ToString(), actor["key"]!.ToString());
            var prior = history.GetValueOrDefault(key) ?? new ActorHistory();
            var state = actor["state"]!.AsObject();
            if (!prior.Processed.SetEquals(state["processed_ids"]!.AsArray().Select(id => id!.ToString())))
                throw new InvalidDataException($"Inconsistent processed IDs for {key}");
            if (!prior.Stashed.SequenceEqual(Rows(state, "stashed_envelopes").Select(e => e["envelope_id"]!.ToString())))
                throw new InvalidDataException($"Inconsistent stored stash for {key}");
        }
    }

    private static void Require(JsonObject row, string fields)
    {
        foreach (string field in fields.Split(' '))
        {
            var parts = field.Split(':');
            if (!row.TryGetPropertyValue(parts[0], out var node))
                throw new InvalidDataException($"Missing {parts[0]}");
            var kind = parts.Length == 1 ? "string" : parts[1];
            if (node == null && kind.EndsWith('?')) continue;
            bool valid = kind.TrimEnd('?') switch
            {
                "object" => node is JsonObject,
                "array" => node is JsonArray,
                "int" => node is JsonValue n && IsInteger(n),
                "number" => node?.GetValueKind() == JsonValueKind.Number,
                "bool" => node?.GetValueKind() is JsonValueKind.False or JsonValueKind.True,
                "time" => node is JsonValue t && t.TryGetValue<DateTimeOffset>(out _),
                _ => node?.GetValueKind() == JsonValueKind.String
            };
            if (!valid) throw new InvalidDataException($"Expected {field}");
        }
    }

    private static bool IsInteger(JsonValue value)
    {
        if (value.TryGetValue<long>(out _) || value.TryGetValue<int>(out _)) return true;
        // Decimal parsing can round. Confirm the integer against the original JSON token.
        return value.TryGetValue<decimal>(out var number) && number is >= long.MinValue and <= long.MaxValue
            && JsonNode.DeepEquals(value, (long)number);
    }

    private static IEnumerable<JsonObject> Rows(JsonObject row, string name)
        => row[name]!.AsArray().Select(n => n as JsonObject ?? throw new InvalidDataException($"Invalid {name} row"));

    private static void Sort(JsonArray array, Func<JsonNode, string> key)
    {
        var ordered = array.Select(n => n ?? throw new InvalidDataException("Null set member"))
            .OrderBy(key, StringComparer.Ordinal).ToArray();
        if (ordered.Select(key).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new InvalidDataException("Duplicate snapshot key or set member");
        array.Clear();
        foreach (var n in ordered) array.Add(n);
    }

    private static void Strings(JsonArray array, bool unordered = false)
    {
        if (array.Any(n => n?.GetValueKind() != JsonValueKind.String)) throw new InvalidDataException("Expected string array");
        if (unordered) Sort(array, n => n.GetValue<string>());
    }

    private static void Fields(JsonObject fields, JsonArray declarations)
    {
        foreach (var field in declarations)
        {
            var name = field!["name"]!.ToString();
            var type = field["typeName"]!.ToString();
            if (!fields.TryGetPropertyValue(name, out var value)) throw new InvalidDataException($"Missing field {name}");
            switch (type)
            {
                case "Set<Str>": case "List<Str>":
                    if (value is not JsonArray items) throw new InvalidDataException($"Expected {type} in {name}");
                    Strings(items, type == "Set<Str>");
                    break;
                case "Int": Require(fields, name + ":int"); break;
                case "Float": Require(fields, name + ":number"); break;
                case "Bool": Require(fields, name + ":bool"); break;
                case "Str": case "Id": Require(fields, name); break;
            }
        }
    }

    private static void Normalize(JsonObject step, JsonNode ir, JsonNode input, HashSet<string> correlations,
        HashSet<(string, string)> committed, int previouslyPaused)
    {
        Require(step, "elapsedMs:int paused:array observations:array events:array lawSha256 escalations:array actors:array memory:object privateMemory:array budgets:array shadow:array");
        Strings(step["paused"]!.AsArray(), true);
        Strings(step["escalations"]!.AsArray());
        if (step["shadow"]!.AsArray().Count != 0 || step["memory"]!.AsObject().Count != 0 || step["privateMemory"]!.AsArray().Count != 0)
            throw new InvalidDataException("Unexpected memory or shadow data for actor-only run");
        JsonArray State(string name) => ir["actors"]!.AsArray().Single(a => a!["name"]!.ToString() == name)!["stateFields"]!.AsArray();
        void ToolArgs(JsonObject row, string tool, string operation)
        {
            var decl = ir["tools"]!.AsArray().Single(t => t!["name"]!.ToString() == tool)!;
            var op = decl["opDecls"]!.AsArray().Single(o => o!["name"]!.ToString() == operation)!;
            Fields(row["args"]!.AsObject(), op["params"]!.AsArray());
        }
        void Payload(JsonObject row, string message)
            => Fields(row["payload"]!.AsObject(), ir["messages"]!.AsArray().Single(m => m!["name"]!.ToString() == message)!["fields"]!.AsArray());
        void Envelope(JsonObject env)
        {
            Require(env, "envelope_id correlation_id sender target msg_type payload:object");
            if (env["root_envelope_id"] == null) env.Remove("root_envelope_id");
            else Require(env, "root_envelope_id");
            Payload(env, env["msg_type"]!.ToString());
        }
        void Batch(JsonObject batch, JsonArray fields)
        {
            Require(batch, "batch_id input_envelope_id correlation_id created_at_utc:time law_sha256 memory_groups:array approval_fields:object effects:array replay_envelopes:array");
            batch.Remove("created_at_utc");
            foreach (var name in new[] { "attempts", "delivered_through", "hop_count", "limited_attempts", "failed_effect" })
            {
                if (batch.ContainsKey(name)) Require(batch, name + ":int");
                else batch[name] = 0;
            }
            foreach (var name in new[] { "dead", "never_sent" })
            {
                if (batch.ContainsKey(name)) Require(batch, name + ":bool");
                else batch[name] = false;
            }
            foreach (var name in new[] { "last_error", "first_failed_at_utc", "next_attempt_at_utc" })
            {
                if (!batch.ContainsKey(name)) batch[name] = null;
                Require(batch, name + (name == "last_error" ? ":string?" : ":time?"));
            }
            Strings(batch["memory_groups"]!.AsArray());
            Fields(batch["approval_fields"]!.AsObject(), fields);
            foreach (var env in Rows(batch, "replay_envelopes")) Envelope(env);
            foreach (var effect in Rows(batch, "effects"))
            {
                Require(effect, "effect_id kind");
                switch (effect["kind"]!.ToString())
                {
                    case "emit":
                        Require(effect, "envelope:object");
                        Envelope(effect["envelope"]!.AsObject());
                        break;
                    case "invoke_tool":
                        Require(effect, "tool_name op_name idempotency_key args:object");
                        ToolArgs(effect, effect["tool_name"]!.ToString(), effect["op_name"]!.ToString());
                        break;
                    default: throw new InvalidDataException("Unexpected effect kind");
                }
            }
        }
        foreach (var row in Rows(step, "observations"))
        {
            Require(row, "kind");
            switch (row["kind"]!.ToString())
            {
                case "commit":
                    Require(row, "correlationId envelopeId msgType actorName key state:object batch:object?");
                    var actor = row["actorName"]!.ToString();
                    committed.Add((actor, row["key"]!.ToString()));
                    Fields(row["state"]!.AsObject(), State(actor));
                    if (row["batch"] is JsonObject batch) Batch(batch, State(actor));
                    break;
                case "output":
                    Require(row, "correlationId envelopeId rootEnvelopeId:string? sender msgType payload:object");
                    Payload(row, row["msgType"]!.ToString());
                    break;
                case "tool":
                    Require(row, "index:int answer:object tool op args:object correlationId callerPrincipal callerKey:string? idempotencyKey:string?");
                    ToolArgs(row, row["tool"]!.ToString(), row["op"]!.ToString());
                    break;
                case "extern":
                    Require(row, "index:int answer:object name args:object");
                    var external = ir["externFns"]!.AsArray().Single(e => e!["name"]!.ToString() == row["name"]!.ToString())!;
                    Fields(row["args"]!.AsObject(), external["params"]!.AsArray());
                    break;
                case "error":
                    Require(row, "type message");
                    if (row["type"]!.ToString() is "OrgSecurityViolationException" or "OrgContractViolationError")
                    {
                        foreach (var code in new[] { "ENSURES_VIOLATION", "EVAL_ERROR" })
                            if (row["message"]!.ToString().Contains(code + ":", StringComparison.Ordinal))
                            {
                                row["type"] = "contract";
                                row["message"] = code;
                            }
                    }
                    break;
                default: throw new InvalidDataException($"Unknown observation {row["kind"]}");
            }
        }
        var events = Rows(step, "events").ToList();
        foreach (var flight in events)
        {
            Require(flight, "timestamp:time correlationId principal eventKind detail latencyMs:int inputTokens:int outputTokens:int costUsd:number?");
            if (flight.ContainsKey("eventId")) Require(flight, "eventId");
            flight.Remove("timestamp");
            flight.Remove("eventId");
            flight.Remove("latencyMs");
            if (flight["eventKind"]!.ToString() is "EXTERNAL_OUT" or "ACTOR_GUARD_BLOCK")
                flight.Remove("detail");
            if (flight["eventKind"]!.ToString() == "CONTRACT_VIOLATION")
                flight["detail"] = flight["detail"]!.ToString().Split(':')[0];
        }
        CheckActorTrace(step, ir, input, events, previouslyPaused);
        CheckSnapshots(step, correlations, committed, State, Envelope, Batch);
    }

    private static void CheckActorTrace(JsonObject step, JsonNode ir, JsonNode input, List<JsonObject> events, int previouslyPaused)
    {
        var observations = Rows(step, "observations").ToList();
        int Count(string kind) => observations.Count(o => o["kind"]!.ToString() == kind);
        int Flights(string kind) => events.Count(e => e["eventKind"]!.ToString() == kind);
        JsonArray Body(JsonNode actorName, JsonNode message)
        {
            var actor = ir["actors"]!.AsArray().Single(a => a!["name"]!.ToString() == actorName.ToString())!;
            return actor["handlers"]!.AsArray().Single(h => h!["msgType"]!.ToString() == message.ToString())!["body"]!.AsArray();
        }
        bool submit = input["op"]!.ToString() == "submit";
        if (Flights("EXTERNAL_IN") != (submit ? 1 : 0) || submit && !events.Any(e => e["eventKind"]!.ToString() == "EXTERNAL_IN"
                && e["correlationId"]!.ToString() == input["envelope"]!["correlationId"]!.ToString()))
            throw new InvalidDataException("Missing or unexpected ingress event");
        // Generated pre-commit calls are the first statement. They are observed on
        // entry even when the handler pauses or its postcondition rejects the result.
        if (submit && Flights("ACTOR_DEDUP") == 0)
        {
            var envelope = input["envelope"]!;
            var first = Body(envelope["target"]!, envelope["msgType"]!).FirstOrDefault();
            if (first?["$type"]?.ToString() == "let_extern" && !observations.Any(o => o["kind"]!.ToString() == "extern"
                    && o["name"]!.ToString() == first["externName"]!.ToString()))
                throw new InvalidDataException("Missing required extern invocation");
            if (first?["$type"]?.ToString() == "let_call" && !observations.Any(o => o["kind"]!.ToString() == "tool"
                    && o["tool"]!.ToString() == first["toolName"]!.ToString() && o["op"]!.ToString() == first["opName"]!.ToString()))
                throw new InvalidDataException("Missing required tool invocation");
        }
        int directStateless = 0;
        foreach (var actor in ir["actors"]!.AsArray().Where(a => a!["isStateless"]!.GetValue<bool>()))
        {
            var name = actor!["name"]!.ToString();
            var turns = events.Count(e => e["principal"]!.ToString() == $"{name}[stateless]" && e["eventKind"]!.ToString() == "ACTOR_TURN");
            var outputs = observations.Count(o => o["kind"]!.ToString() == "output" && o["sender"]!.ToString() == name);
            // Each generated stateless handler emits one output.
            bool direct = input["envelope"]?["target"]?.ToString() == name;
            if (direct) directStateless++;
            if (turns != outputs || direct && turns == 0)
                throw new InvalidDataException($"Incomplete stateless turn evidence for {name}");
        }
        // Generated actor cases drain synchronously: each emit yields one output (direct
        // or relayed), and each replay starts another turn before the step boundary.
        var writes = observations.Where(o => o["kind"]!.ToString() == "commit" && o["batch"] != null).ToList();
        // Generated decisions are unconditional, lowered statements before the emit.
        // A stash write has not reached them yet; its replay has its own commit.
        var decisions = new List<(string Principal, string Correlation)>();
        foreach (var write in writes)
        {
            var body = Body(write["actorName"]!, write["msgType"]!);
            foreach (var statement in body.Where(s => s!["$type"]!.ToString() == "let_decide"))
                decisions.Add(($"Decision:{statement!["decisionName"]}", write["correlationId"]!.ToString()));
        }
        if (!decisions.SequenceEqual(events.Where(e => e["eventKind"]!.ToString() == "DECISION_EVAL")
            .Select(e => (e["principal"]!.ToString(), e["correlationId"]!.ToString()))))
            throw new InvalidDataException("Incomplete decision evaluation evidence");
        var batches = writes.Select(o => o["batch"]!.AsObject()).ToList();
        var effects = batches.SelectMany(b => Rows(b, "effects")).ToList();
        if (effects.Count(e => e["kind"]!.ToString() == "invoke_tool") != Flights("OUTBOX_IRREVERSIBLE_CALL")
            || effects.Count(e => e["kind"]!.ToString() == "emit") + directStateless != Count("output"))
            throw new InvalidDataException("Incomplete outbox effect evidence");
        int pending = step["paused"]!.AsArray().Count;
        int started = (submit ? 1 : 0) - directStateless + previouslyPaused + batches.Sum(b => b["replay_envelopes"]!.AsArray().Count);
        int finished = Count("commit") + Count("error") + Flights("ACTOR_GUARD_BLOCK") + Flights("ACTOR_DEDUP");
        if (started != finished + pending)
            throw new InvalidDataException("Missing or unexpected stateful turn outcome");
        var codes = observations.Where(o => o["kind"]!.ToString() == "error" && o["type"]!.ToString() == "contract")
            .Select(o => o["message"]!.ToString());
        if (!codes.SequenceEqual(events.Where(e => e["eventKind"]!.ToString() == "CONTRACT_VIOLATION").Select(e => e["detail"]!.ToString())))
            throw new InvalidDataException("Incomplete contract violation evidence");
        // Calls are observed on entry; their flight is recorded on return, possibly in a later step.
        if (Count("tool") + previouslyPaused != Flights("ACTOR_TOOL_CALL") + Flights("OUTBOX_IRREVERSIBLE_CALL") + pending
            || Count("output") != Flights("EXTERNAL_OUT") || Count("extern") != Flights("EXTERN_FN_CALL")
            || Count("commit") != Flights("ACTOR_STASHED") + events.Count(e => e["eventKind"]!.ToString() == "ACTOR_TURN"
                && !e["principal"]!.ToString().EndsWith("[stateless]", StringComparison.Ordinal)))
            throw new InvalidDataException("Incomplete actor observations or flight records");
    }

    private static void CheckSnapshots(JsonObject step, HashSet<string> correlations, HashSet<(string, string)> committed,
        Func<string, JsonArray> stateFields, Action<JsonObject> envelope, Action<JsonObject, JsonArray> batchFields)
    {
        var stored = new HashSet<(string, string)>();
        foreach (var row in Rows(step, "actors"))
        {
            Require(row, "schema_version:int actor_name key state:object pending_batches:array");
            if (!JsonNode.DeepEquals(row["schema_version"], 1)) throw new InvalidDataException("Expected actor-v1");
            string actor = row["actor_name"]!.ToString();
            stored.Add((actor, row["key"]!.ToString()));
            var state = row["state"]!.AsObject();
            Require(state, "fields:object set_fields:array processed_ids:array stashed_envelopes:array");
            var declarations = stateFields(actor);
            Fields(state["fields"]!.AsObject(), declarations);
            Strings(state["set_fields"]!.AsArray(), true);
            var sets = declarations.Where(f => f!["typeName"]!.ToString().StartsWith("Set<", StringComparison.Ordinal))
                .Select(f => f!["name"]!.ToString()).Order(StringComparer.Ordinal);
            if (!sets.SequenceEqual(state["set_fields"]!.AsArray().Select(n => n!.ToString())))
                throw new InvalidDataException($"Invalid set_fields for {actor}");
            Strings(state["processed_ids"]!.AsArray(), true);
            if (state.ContainsKey("actor_version")) Require(state, "actor_version");
            if (state.ContainsKey("effect_ledger"))
            {
                Require(state, "effect_ledger:array");
                Strings(state["effect_ledger"]!.AsArray(), true);
            }
            foreach (var env in Rows(state, "stashed_envelopes")) envelope(env);
            foreach (var batch in Rows(row, "pending_batches")) batchFields(batch, stateFields(actor));
        }
        if (!committed.IsSubsetOf(stored)) throw new InvalidDataException("Missing committed actor snapshot");
        Sort(step["actors"]!.AsArray(), n => new JsonArray(n["actor_name"]!.ToString(), n["key"]!.ToString()).ToJsonString());
        foreach (var row in Rows(step, "budgets"))
            Require(row, "correlationId totalTokens:int totalUsd:number reservedUsd:number elapsedMs:int breached:bool breachedBudgetName:string? onExceededAction:string? escalateRole:string? breachReason:string?");
        Sort(step["budgets"]!.AsArray(), n => n["correlationId"]!.ToString());
        if (!correlations.SetEquals(Rows(step, "budgets").Select(b => b["correlationId"]!.ToString())))
            throw new InvalidDataException("Incomplete budget snapshots");
    }

    private static ScenarioDifference? Diff(int step, string field, JsonNode? a, JsonNode? b)
    {
        static string Text(JsonNode? value) => value?.ToJsonString() ?? "null";
        if (a is JsonObject x && b is JsonObject y)
        {
            foreach (var key in x.Select(p => p.Key).Union(y.Select(p => p.Key)).OrderBy(k => k == "kind" ? 0 : 1))
            {
                var path = field == "" ? key : field + "." + key;
                if (!x.ContainsKey(key) || !y.ContainsKey(key))
                    return new(step, path, x.ContainsKey(key) ? Text(x[key]) : "missing", y.ContainsKey(key) ? Text(y[key]) : "missing");
                if (Diff(step, path, x[key], y[key]) is { } d)
                {
                    if (key == "kind" && field.StartsWith("observations[", StringComparison.Ordinal) && !field.Contains('.'))
                    {
                        static string Kind(JsonObject row, string value) => row["kind"]!.ToString() == "error"
                            ? $"{value} ({row["message"]})" : value;
                        return d with { Left = Kind(x, d.Left), Right = Kind(y, d.Right) };
                    }
                    return d;
                }
            }
        }
        else if (a is JsonArray u && b is JsonArray v)
        {
            for (int i = 0; i < Math.Min(u.Count, v.Count); i++)
                if (Diff(step, $"{field}[{i}]", u[i], v[i]) is { } d) return d;
            if (u.Count != v.Count) return new(step, field + " count", u.Count.ToString(), v.Count.ToString());
        }
        else if (!JsonNode.DeepEquals(a, b)) return new(step, field, Text(a), Text(b));
        return null;
    }
}
