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
            int paused = 0;
            for (int i = 0; i < copy.Count; i++)
            {
                try
                {
                    var input = request["steps"]![i]!;
                    if (input["envelope"] is { } env) correlations.Add(env["correlationId"]!.ToString());
                    if (copy[i] is not JsonObject step) throw new InvalidDataException("Missing step object");
                    Normalize(step, request["bundle"]!["ir"]!, input, correlations, actors, paused);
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
                "int" => node is JsonValue n && (n.TryGetValue<long>(out _) || n.TryGetValue<int>(out _)),
                "number" => node?.GetValueKind() == JsonValueKind.Number,
                "bool" => node?.GetValueKind() is JsonValueKind.False or JsonValueKind.True,
                "time" => node is JsonValue t && t.TryGetValue<DateTimeOffset>(out _),
                _ => node?.GetValueKind() == JsonValueKind.String
            };
            if (!valid) throw new InvalidDataException($"Expected {field}");
        }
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
        void Payload(JsonObject row, string message)
            => Fields(row["payload"]!.AsObject(), ir["messages"]!.AsArray().Single(m => m!["name"]!.ToString() == message)!["fields"]!.AsArray());
        void Envelope(JsonObject env)
        {
            Require(env, "envelope_id correlation_id sender target msg_type payload:object");
            if (env.ContainsKey("root_envelope_id")) Require(env, "root_envelope_id:string?");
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
                    break;
                case "extern":
                    Require(row, "index:int answer:object name args:object");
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
        if (input["op"]!.ToString() == "submit" && !events.Any(e => e["eventKind"]!.ToString() == "EXTERNAL_IN"
                && e["correlationId"]!.ToString() == input["envelope"]!["correlationId"]!.ToString()))
            throw new InvalidDataException("Missing ingress event");
        var observations = Rows(step, "observations").ToList();
        int Count(string kind) => observations.Count(o => o["kind"]!.ToString() == kind);
        int Flights(string kind) => events.Count(e => e["eventKind"]!.ToString() == kind);
        foreach (var actor in ir["actors"]!.AsArray().Where(a => a!["isStateless"]!.GetValue<bool>()))
        {
            var name = actor!["name"]!.ToString();
            var turns = events.Count(e => e["principal"]!.ToString() == $"{name}[stateless]" && e["eventKind"]!.ToString() == "ACTOR_TURN");
            var outputs = observations.Count(o => o["kind"]!.ToString() == "output" && o["sender"]!.ToString() == name);
            // Each generated stateless handler emits one output.
            if (turns != outputs || input["envelope"]?["target"]?.ToString() == name && turns == 0)
                throw new InvalidDataException($"Incomplete stateless turn evidence for {name}");
        }
        // Calls are observed on entry; their flight is recorded on return, possibly in a later step.
        if (Count("tool") + previouslyPaused != Flights("ACTOR_TOOL_CALL") + Flights("OUTBOX_IRREVERSIBLE_CALL") + step["paused"]!.AsArray().Count
            || Count("output") != Flights("EXTERNAL_OUT") || Count("extern") != Flights("EXTERN_FN_CALL")
            || Count("error") < Flights("CONTRACT_VIOLATION")
            || Count("commit") != Flights("ACTOR_STASHED") + events.Count(e => e["eventKind"]!.ToString() == "ACTOR_TURN"
                && !e["principal"]!.ToString().EndsWith("[stateless]", StringComparison.Ordinal))
            || events.Count <= (input["op"]!.ToString() == "submit" ? 1 : 0) && observations.Count == 0)
            throw new InvalidDataException("Incomplete actor observations or flight records");
        var stored = new HashSet<(string, string)>();
        foreach (var row in Rows(step, "actors"))
        {
            Require(row, "schema_version:int actor_name key state:object pending_batches:array");
            if (row["schema_version"]!.GetValue<int>() != 1) throw new InvalidDataException("Expected actor-v1");
            string actor = row["actor_name"]!.ToString();
            stored.Add((actor, row["key"]!.ToString()));
            var state = row["state"]!.AsObject();
            Require(state, "fields:object set_fields:array processed_ids:array stashed_envelopes:array");
            Fields(state["fields"]!.AsObject(), State(actor));
            Strings(state["set_fields"]!.AsArray(), true);
            Strings(state["processed_ids"]!.AsArray(), true);
            if (state.ContainsKey("actor_version")) Require(state, "actor_version");
            if (state.ContainsKey("effect_ledger"))
            {
                Require(state, "effect_ledger:array");
                Strings(state["effect_ledger"]!.AsArray(), true);
            }
            foreach (var env in Rows(state, "stashed_envelopes")) Envelope(env);
            foreach (var batch in Rows(row, "pending_batches")) Batch(batch, State(actor));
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
