using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal sealed record ScenarioDifference(int Step, string Field, string Left, string Right);

internal static class ScenarioEvidence
{
    internal static ScenarioDifference? Compare(JsonObject request, TckResponse left, TckResponse right,
        bool shadow = false, bool mafVsLangGraph = false)
    {
        JsonArray Read(TckResponse response, string side)
        {
            if (!response.Ok || response.Result?["steps"] is not JsonArray steps || steps.Count != request["steps"]!.AsArray().Count)
                throw new InvalidDataException($"{side}: " + (response.Ok ? "missing or wrong step count" : response.Describe()));
            var copy = steps.DeepClone().AsArray();
            var correlations = new HashSet<string>();
            var actors = new HashSet<(string, string)>();
            var paused = new Dictionary<string, string>();
            var ir = request["bundle"]!["ir"]!;
            int shadows = 0;
            for (int i = 0; i < copy.Count; i++)
            {
                try
                {
                    var input = request["steps"]![i]!;
                    if (input["envelope"] is { } env) correlations.Add(env["correlationId"]!.ToString());
                    if (copy[i] is not JsonObject step) throw new InvalidDataException("Missing step object");
                    if (input["bundle"] is { } bundle) ir = bundle["ir"]!;
                    if (shadow && input["op"]!.ToString() == "submit") shadows++;
                    Normalize(step, ir, input, correlations, actors, shadows, mafVsLangGraph, paused);
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
                {
                    throw new InvalidDataException($"{side}, step {i + 1}: {ex.Message}", ex);
                }
            }
            if (paused.Count != 0) throw new InvalidDataException($"{side}: outstanding pauses");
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
        HashSet<(string, string)> committed, int shadows, bool mafVsLangGraph, Dictionary<string, string> paused)
    {
        Require(step, "elapsedMs:int paused:array observations:array events:array lawSha256 escalations:array actors:array memory:object privateMemory:array budgets:array shadow:array");
        Strings(step["paused"]!.AsArray(), true);
        Strings(step["escalations"]!.AsArray());
        NormalizeSnapshots(step, ir, shadows, mafVsLangGraph);
        var escalations = step["escalations"]!.AsArray();
        for (int i = 0; mafVsLangGraph && i < escalations.Count; i++)
            escalations[i] = ModelError(escalations[i]!.ToString());
        JsonArray State(string name) => ir["actors"]!.AsArray().Single(a => a!["name"]!.ToString() == name)!["stateFields"]!.AsArray();
        void Payload(JsonObject row, string message)
            => Fields(row["payload"]!.AsObject(), ir["messages"]!.AsArray().Single(m => m!["name"]!.ToString() == message)!["fields"]!.AsArray());
        void Envelope(JsonObject env, bool role = false)
        {
            Require(env, "envelope_id correlation_id sender target msg_type payload:object");
            if (env.ContainsKey("root_envelope_id")) Require(env, "root_envelope_id:string?");
            if (role) Require(env["payload"]!.AsObject(), "role hash");
            else Payload(env, env["msg_type"]!.ToString());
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
                if (name != "last_error" && batch[name] != null)
                    batch[name] = batch[name]!.GetValue<DateTimeOffset>().UtcTicks;
            }
            if (mafVsLangGraph) batch.Remove("never_sent");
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
                    case "assign_role_task":
                        Require(effect, "role_name task_name bound_hash context_args:object response_envelope:object");
                        Envelope(effect["response_envelope"]!.AsObject(), role: true);
                        break;
                    case "append_memory": case "curate_memory":
                        Require(effect, "memory_name entry");
                        break;
                    case "escalate":
                        Require(effect, "role_name reason");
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
                case "role":
                    Require(row, "index:int answer:object correlationId actor key role task boundHash contextArgs:object taskId");
                    break;
                case "model":
                    Require(row, "index:int answer:object agent deployment correlationId instructions tools:array messages:array");
                    Strings(row["tools"]!.AsArray());
                    var inbound = new JsonArray();
                    foreach (var message in Rows(row, "messages"))
                    {
                        Require(message, "role");
                        if (!message.ContainsKey("text")) throw new InvalidDataException("Missing message text");
                        if (message["role"]!.ToString() == "user")
                            inbound.Add(message["text"]?.GetValue<string>().ReplaceLineEndings("\n"));
                    }
                    if (inbound.Count == 0) throw new InvalidDataException("Missing inbound model message");
                    if (mafVsLangGraph)
                    {
                        row["messages"] = inbound;
                        row.Remove("instructions");
                    }
                    break;
                case "modelRetry": Require(row, "delayMs:int"); break;
                case "judge": Require(row, "index:int answer:object name evidence:array"); break;
                case "read":
                    Require(row, "entries:array");
                    Strings(row["entries"]!.AsArray());
                    break;
                case "error":
                    Require(row, "type message");
                    if (mafVsLangGraph) NormalizeError(row);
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
            else if (flight["eventKind"]!.ToString() == "CONTRACT_VIOLATION")
                flight["detail"] = flight["detail"]!.ToString().Split(':')[0];
            else if (mafVsLangGraph) NormalizeDetail(flight);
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
        string? resumed = null;
        if (input["op"]!.ToString() == "resume" && !paused.Remove(input["name"]!.ToString(), out resumed))
            throw new InvalidDataException("Missing pause");
        foreach (var row in observations)
        {
            var name = row["kind"]!.ToString() == "modelRetry" ? "modelRetry" : row["answer"]?["pause"]?.ToString();
            if (name != null && !paused.TryAdd(name, row["kind"]!.ToString())) throw new InvalidDataException("Duplicate pause");
        }
        int returnedTools = observations.Count(o => o["kind"]!.ToString() == "tool"
            && o["answer"]!["failure"] == null && o["answer"]!["pause"] == null);
        if (resumed == "tool") returnedTools++;
        var failedCalls = events.Count(e => e["eventKind"]!.ToString() is "OUTBOX_BATCH_RETRY_FAILED" or "OUTBOX_BATCH_DEAD"
            && e["detail"]!.ToString().Split(" error=").Last() is "temporary" or "permanent" or "unknown");
        if (!paused.Keys.ToHashSet().SetEquals(step["paused"]!.AsArray().Select(n => n!.ToString()))
            || returnedTools != Flights("ACTOR_TOOL_CALL") + Flights("OUTBOX_IRREVERSIBLE_CALL")
            || failedCalls > observations.Count(o => o["answer"]?["failure"] != null)
            || Count("output") != Flights("EXTERNAL_OUT") || Count("extern") != Flights("EXTERN_FN_CALL")
            || Count("error") < Flights("CONTRACT_VIOLATION")
            || Count("commit") != Flights("ACTOR_STASHED") + events.Count(e => e["eventKind"]!.ToString() == "ACTOR_TURN"
                && !e["principal"]!.ToString().EndsWith("[stateless]", StringComparison.Ordinal))
            || Count("role") != Flights("ROLE_TASK_REQUESTED") || Count("modelRetry") != Flights("MODEL_RATE_LIMIT_RETRY")
            || Count("model") != Count("modelRetry") + Flights("AGENT_RUN") + Flights("AGENT_ERROR")
                + Flights("AGENT_EMIT") + Flights("MEMORY_PROPOSE") + Flights("PRIVATE_MEMORY_WRITE")
            || input["op"]!.ToString() == "read" && Count("read") + Count("error") != 1
            || input["op"]!.ToString() is "hotSwap" or "upgrade" && Flights("BUNDLE_HOT_SWAPPED") + Count("error") != 1
            || input["op"]!.ToString() is "submit" or "resume" && events.Count <= Flights("EXTERNAL_IN") && observations.Count == 0)
            throw new InvalidDataException("Incomplete observations or flight records");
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

    private static void NormalizeSnapshots(JsonObject step, JsonNode ir, int shadows, bool mafVsLangGraph)
    {
        var memory = step["memory"]!.AsObject();
        var stores = ir["memories"]!.AsArray();
        if (memory.Count != stores.Count)
            throw new InvalidDataException("Wrong memory store count");
        var expected = ir["agents"]!.AsArray().SelectMany(a => (a!["privateMemories"]?.AsArray() ?? [])
            .Select(m => (a["name"]!.ToString(), m!["name"]!.ToString()))).ToHashSet();
        foreach (var row in Rows(step, "privateMemory"))
        {
            Require(row, "agent store entries:array");
            if (!expected.Remove((row["agent"]!.ToString(), row["store"]!.ToString())))
                throw new InvalidDataException("Unexpected private memory");
            Strings(row["entries"]!.AsArray());
        }
        if (expected.Count != 0) throw new InvalidDataException("Missing private memory");
        Sort(step["privateMemory"]!.AsArray(), n => new JsonArray(n["agent"]!.ToString(), n["store"]!.ToString()).ToJsonString());
        foreach (var store in stores)
        {
            var name = store!["name"]!.ToString();
            if (memory[name] is not JsonObject snapshot) throw new InvalidDataException($"Missing memory {name}");
            Require(snapshot, "canonical:array staged:array");
            Strings(snapshot["canonical"]!.AsArray());
            foreach (var entry in Rows(snapshot, "staged")) Require(entry, "proposedBy entry");
        }
        if (step["shadow"]!.AsArray().Count != shadows) throw new InvalidDataException("Wrong shadow record count");
        foreach (var record in Rows(step, "shadow"))
        {
            Require(record, "TimestampUtc:time CorrelationId EnvelopeId ActorName Key MsgType PrimaryLawSha256 CandidateLawSha256 PrimaryOutcome ShadowOutcome Diverged:bool");
            record.Remove("TimestampUtc");
            foreach (var side in new[] { "Primary", "Shadow" })
            {
                var outcome = side + "Outcome";
                if (mafVsLangGraph) record[outcome] = record[outcome]!.ToString().ToLowerInvariant();
                foreach (var name in new[] { side + "Decisions", side + "OutboxIntents" })
                {
                    Require(record, name + ":array");
                    Strings(record[name]!.AsArray());
                }
            }
        }
    }

    private static string ModelError(string text) => text
        .Replace("ModelError:HttpRequestException", "ModelError:_Failure")
        .Replace("ModelError:InvalidOperationException", "ModelError:RuntimeError");

    private static void NormalizeError(JsonObject row)
    {
        var message = row["message"]!.ToString();
        switch (row["type"]!.ToString())
        {
            case "HttpRequestException" when message is "temporary" or "permanent": row["type"] = "_Failure"; break;
            case "InvalidOperationException" when message == "unknown": row["type"] = "RuntimeError"; break;
            case "ToolBudgetExceededException": row["type"] = "ToolBudgetExceededError"; break;
            case "MemoryAccessDeniedException":
                row["type"] = "MemoryAccessDeniedError";
                row["message"] = message.Replace("Deny: Principal ", "Deny: ").Replace(" permission on memory ", " on ");
                break;
        }
    }

    private static void NormalizeDetail(JsonObject flight)
    {
        var text = flight["detail"]!.ToString();
        flight["detail"] = flight["eventKind"]!.ToString() switch
        {
            "SHADOW_DIVERGED" => text.ToLowerInvariant(),
            "BUNDLE_HOT_SWAPPED" => text.Replace("policy=MigrateInPlace ", "policy=migrate_in_place ")
                .Replace("policy=DrainInFlight ", "policy=drain_in_flight "),
            "ROLE_TASK_EXPIRED" => text.Split(' ').Single(p => p.StartsWith("task=", StringComparison.Ordinal)),
            "AGENT_EMIT" when text.IndexOf('(') is var start && start >= 0 && text.LastIndexOf(") -> ", StringComparison.Ordinal) is var end && end > start
                => text.Remove(start, end - start + 1),
            "AGENT_ERROR" => text.Replace("error=HttpRequestException: ", "error=_Failure: ")
                .Replace("error=InvalidOperationException: unknown", "error=RuntimeError: unknown"),
            "AGENT_ERROR_ESCALATE" => ModelError(text),
            _ => text
        };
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
