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
            var history = new Dictionary<(string, string), ActorHistory>();
            var paused = new Dictionary<string, string>();
            var positions = new Dictionary<(string, string), int>();
            var escalations = new List<string>();
            var attempts = new Dictionary<string, (int Count, bool Dead)>();
            var external = new HashSet<string>();
            var tools = new HashSet<string>();
            var roles = new Dictionary<string, JsonObject>();
            var privateWrites = new Dictionary<(string Agent, string Store, string Key), string>();
            var ir = request["bundle"]!["ir"]!;
            var law = request["bundle"]!["lawSha256"];
            // A removed actor's dead batches and state remain visible after a compatible swap.
            var actorSchemas = new Dictionary<string, JsonArray>();
            var pinned = new Dictionary<(string, string), JsonArray>();
            JsonArray State(string name, string key) =>
                pinned.TryGetValue((name, key), out var fields) || actorSchemas.TryGetValue(name, out fields)
                    ? fields : throw new InvalidDataException($"Unknown actor {name}");
            void RememberActors(JsonNode law)
            {
                foreach (var actor in law["actors"]!.AsArray())
                    actorSchemas[actor!["name"]!.ToString()] = actor["stateFields"]!.AsArray();
            }
            RememberActors(ir);
            int shadows = 0;
            long elapsed = 0;
            for (int i = 0; i < copy.Count; i++)
            {
                try
                {
                    var input = request["steps"]![i]!;
                    if (input["envelope"] is { } env) correlations.Add(env["correlationId"]!.ToString());
                    if (copy[i] is not JsonObject step) throw new InvalidDataException("Missing step object");
                    if (input["bundle"] is { } bundle && step["observations"] is JsonArray { Count: 0 })
                    {
                        // In-memory snapshots need not carry actor_version. Drain pins existing keys, not new ones.
                        if (input["policy"]?.ToString() == "drain_in_flight")
                            foreach (var key in actors) pinned.TryAdd(key, actorSchemas[key.Item1]);
                        else if (input["op"]!.ToString() == "upgrade")
                            pinned.Clear();
                        ir = bundle["ir"]!;
                        law = bundle["lawSha256"];
                        RememberActors(ir);
                    }
                    if (shadow && input["op"]!.ToString() == "submit") shadows++;
                    Normalize(step, ir, input, correlations, actors, shadows, mafVsLangGraph, paused, State);
                    if (!JsonNode.DeepEquals(step["lawSha256"], law))
                        throw new InvalidDataException("Wrong active law hash");
                    if (input["op"]!.ToString() == "advance") elapsed += input["ms"]!.GetValue<int>();
                    if (!JsonNode.DeepEquals(step["elapsedMs"], elapsed))
                        throw new InvalidDataException("Wrong virtual clock");
                    CheckHistory(request, step, positions, history);
                    CheckPrivateWrites(step, privateWrites);
                    CheckEscalations(step, ir, escalations);
                    CheckFailures(step, attempts);
                    if (!ir["actors"]!.AsArray().Any(a => a!["isStateless"]!.GetValue<bool>()))
                        CheckDeliveries(step, ir, input, external, tools, roles, i == 0 ? null : copy[i - 1]!.AsObject());
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
                {
                    throw new InvalidDataException($"{side}, step {i + 1}: {ex.Message}", ex);
                }
            }
            if (paused.Count != 0 || roles.Count != 0) throw new InvalidDataException($"{side}: outstanding pauses");
            return copy;
        }
        var a = Read(left, "left");
        var b = Read(right, "right");
        for (int i = 0; i < a.Count; i++)
            if (Diff(i, "", a[i], b[i]) is { } d) return d;
        return null;
    }

    private static void CheckPrivateWrites(JsonObject step, Dictionary<(string Agent, string Store, string Key), string> writes)
    {
        const string prefix = "private_write_";
        foreach (var model in Rows(step, "observations").Where(o => o["kind"]!.ToString() == "model"))
        {
            var call = model["answer"]!["call"];
            if (call?["name"]?.ToString() is not { } name || !name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var args = call["args"]!;
            writes[(model["agent"]!.ToString(), name[prefix.Length..], args["key"]!.ToString())] = args["value"]!.ToString();
        }
        foreach (var ((agent, store, key), value) in writes)
        {
            var snapshot = Rows(step, "privateMemory").Single(r => r["agent"]!.ToString() == agent && r["store"]!.ToString() == store);
            if (!snapshot["entries"]!.AsArray().Any(e => e!.ToString() == $"{key}: {value}"))
                throw new InvalidDataException($"Missing private write for {agent}.{store}");
        }
    }

    private static void CheckEscalations(JsonObject step, JsonNode ir, List<string> expected)
    {
        var required = new List<(string Kind, string Escalation)>();
        var reports = new HashSet<string>();
        foreach (var flight in Rows(step, "events"))
        {
            var correlation = flight["correlationId"]!.ToString();
            var kind = flight["eventKind"]!.ToString();
            if (kind is "AGENT_RUN" or "AGENT_ERROR" && !reports.Remove(correlation)
                && Rows(step, "budgets").Any(b => b["correlationId"]!.ToString() == correlation && b["breached"]!.GetValue<bool>()))
                throw new InvalidDataException("Missing budget report before agent settlement");
            string escalation;
            switch (kind)
            {
                case "AGENT_RUN": case "AGENT_ERROR":
                    var agent = ir["agents"]!.AsArray().Single(a => flight["principal"]!.ToString()
                        .StartsWith($"Agent:{a!["name"]}(", StringComparison.Ordinal))!;
                    var run = flight["detail"]!.ToString();
                    if (kind == "AGENT_ERROR")
                    {
                        if (run.Contains("emitted=True", StringComparison.Ordinal) || agent["escalatesToRole"] == null) continue;
                        var failure = Rows(step, "observations").Last(o => o["kind"]!.ToString() == "model"
                            && o["agent"]!.ToString() == agent["name"]!.ToString() && o["correlationId"]!.ToString() == correlation)["answer"]!["failure"]?.ToString();
                        if (failure == "temporary" && Rows(step, "actors").SelectMany(a => Rows(a, "pending_batches")).Any(batch =>
                            Rows(batch, "effects").Skip(BatchCount(batch, "delivered_through")).FirstOrDefault()?["envelope"] is { } envelope
                            && envelope["target"]!.ToString() == agent["name"]!.ToString() && envelope["correlation_id"]!.ToString() == correlation))
                            continue;
                        var marker = run.IndexOf(", error=", StringComparison.Ordinal);
                        var separator = marker < 0 ? -1 : run.IndexOf(':', marker + 8);
                        if (separator <= marker + 8)
                            throw new InvalidDataException("Missing model error type");
                        var error = run[(marker + 8)..separator];
                        required.Add(("AGENT_ERROR_ESCALATE", $"{agent["escalatesToRole"]}:{correlation}:ModelError:{error}"));
                        continue;
                    }
                    var cap = run.IndexOf(", cap=", StringComparison.Ordinal);
                    if (cap >= 0 || agent["emits"]!.AsArray().Count > 0 && run.Contains("emitted=False", StringComparison.Ordinal))
                    {
                        var reason = cap >= 0 ? run[(cap + 6)..^1] : "AgentDidNotEmit";
                        required.Add(("MAX_TURNS_ESCALATE", $"{agent["escalatesToRole"]}:{correlation}:{reason}"));
                    }
                    continue;
                case "MAX_TURNS_ESCALATE": case "AGENT_ERROR_ESCALATE":
                    const string prefix = "Deterministic harness escalation (";
                    var detail = flight["detail"]!.ToString();
                    var end = detail.LastIndexOf(") -> ", StringComparison.Ordinal);
                    if (!detail.StartsWith(prefix, StringComparison.Ordinal) || end <= prefix.Length)
                        throw new InvalidDataException("Missing harness escalation reason");
                    escalation = $"{detail[(end + 5)..]}:{correlation}:{detail[prefix.Length..end]}";
                    if (!required.Remove((kind, escalation)))
                        throw new InvalidDataException("Unexpected turn escalation");
                    break;
                case "BUDGET_EXCEEDED":
                    reports.Add(correlation);
                    var budget = Rows(step, "budgets").Single(b => b["correlationId"]!.ToString() == correlation);
                    if (!budget["breached"]!.GetValue<bool>()) throw new InvalidDataException("Missing budget breach");
                    if (budget["onExceededAction"]!.ToString() != "escalate") continue;
                    escalation = $"{budget["escalateRole"]}:{correlation}:BudgetExceeded";
                    break;
                default: continue;
            }
            if (!expected.Contains(escalation)) expected.Add(escalation);
        }
        if (required.Count != 0 || !expected.SequenceEqual(step["escalations"]!.AsArray().Select(e => e!.ToString())))
            throw new InvalidDataException("Escalations disagree with governance flights");
    }

    private static void CheckFailures(JsonObject step, Dictionary<string, (int Count, bool Dead)> attempts)
    {
        var outcomes = Rows(step, "events").Where(e => e["eventKind"]!.ToString() is "OUTBOX_BATCH_RETRY_FAILED" or "OUTBOX_BATCH_DEAD").ToList();
        foreach (var batch in Rows(step, "actors").SelectMany(a => Rows(a, "pending_batches")))
        {
            var id = batch["batch_id"]!.ToString();
            var count = BatchCount(batch, "attempts");
            var dead = batch["dead"]!.GetValue<bool>();
            if (attempts.GetValueOrDefault(id) == (count, dead)) continue;
            attempts[id] = (count, dead);
            var kind = dead ? "OUTBOX_BATCH_DEAD" : "OUTBOX_BATCH_RETRY_FAILED";
            if (!outcomes.Any(e => e["eventKind"]!.ToString() == kind
                    && e["detail"]!.ToString().StartsWith($"batch={id} attempts={count} ", StringComparison.Ordinal)))
                throw new InvalidDataException($"Missing {kind} for {id}");
        }
    }

    private static void CheckDeliveries(JsonObject step, JsonNode ir, JsonNode input, HashSet<string> external,
        HashSet<string> tools, Dictionary<string, JsonObject> roles, JsonObject? previous)
    {
        var observations = Rows(step, "observations").ToList();
        var events = Rows(step, "events").ToList();
        if (input["op"]!.ToString() == "submit")
            CheckStatefulIngress(step, ir, input["envelope"]!, events, previous);
        var commits = observations.Where(o => o["kind"]!.ToString() == "commit").ToList();
        foreach (var commit in commits) CheckEffects(commit, ir);
        var outputs = observations.Where(o => o["kind"]!.ToString() == "output").ToList();
        var effects = commits.Where(c => c["batch"] != null).SelectMany(c => Rows(c["batch"]!.AsObject(), "effects")).ToList();
        static IEnumerable<JsonObject> Pending(JsonObject snapshot) => Rows(snapshot, "actors").SelectMany(a => Rows(a, "pending_batches"))
            .SelectMany(b => Rows(b, "effects").Skip(BatchCount(b, "delivered_through")));
        var outstanding = Pending(step).ToList();
        var waiting = outstanding.Where(e => e["kind"]!.ToString() == "emit").Select(e => e["envelope"]!["envelope_id"]!.ToString()).ToHashSet();
        var released = previous == null ? [] : Pending(previous).Where(e => e["kind"]!.ToString() == "emit"
            && !waiting.Contains(e["envelope"]!["envelope_id"]!.ToString())).ToList();
        CheckAgentEmits(step, ir, events, effects.Concat(released));
        foreach (var effect in effects.Where(e => e["kind"]!.ToString() == "invoke_tool"))
            tools.Add(effect["idempotency_key"]!.ToString());
        foreach (var call in observations.Where(o => o["kind"]!.ToString() == "tool" && o["answer"]!["failure"] == null))
            if (!tools.Remove(call["idempotencyKey"]!.ToString())) throw new InvalidDataException("Unexpected successful tool delivery");
        if (!tools.SetEquals(outstanding.Where(e => e["kind"]!.ToString() == "invoke_tool").Select(e => e["idempotency_key"]!.ToString())))
            throw new InvalidDataException("Missing successful tool delivery");
        CheckSharedMemory(step, input, previous, observations, effects, events);
        if (step["shadow"]!.AsArray().Count > 0)
        {
            var decisions = Rows(step, "shadow").Skip(previous?["shadow"]!.AsArray().Count ?? 0)
                .SelectMany(s => s["PrimaryDecisions"]!.AsArray()).ToList();
            if (decisions.Count != events.Count(e => e["eventKind"]!.ToString() == "DECISION_EVAL")
                || decisions.Count != commits.Count)
                throw new InvalidDataException("Missing primary decision evidence");
        }
        var drops = events.Where(e => e["eventKind"]!.ToString() == "DELIVERY_MAX_HOPS_EXCEEDED").ToList();
        bool Dropped(string target, string correlation)
        {
            var drop = drops.FirstOrDefault(e => e["correlationId"]!.ToString() == correlation
                && e["detail"]!.ToString().Contains($" -> {target} at hop ", StringComparison.Ordinal));
            return drop != null && drops.Remove(drop);
        }
        foreach (var effect in effects.Where(e => e["kind"]!.ToString() == "emit"))
        {
            var env = effect["envelope"]!;
            var target = env["target"]!.ToString();
            var id = env["envelope_id"]!.ToString();
            if (target == "External") external.Add(id);
            else if (ir["actors"]!.AsArray().Any(a => a!["name"]!.ToString() == target)
                && !commits.Any(c => c["actorName"]!.ToString() == target && c["envelopeId"]!.ToString() == id)
                && !waiting.Contains(id) && !Dropped(target, env["correlation_id"]!.ToString()))
                throw new InvalidDataException($"Missing actor delivery for {id}");
        }
        outputs.RemoveAll(o => external.Remove(o["envelopeId"]!.ToString()));
        if (!external.IsSubsetOf(waiting)) throw new InvalidDataException("Missing external actor output");

        foreach (var emit in events.Where(e => e["eventKind"]!.ToString() == "AGENT_EMIT"))
        {
            var target = emit["detail"]!.ToString().Split(" -> ").Last();
            var correlation = emit["correlationId"]!.ToString();
            var externalTarget = target == "External";
            if (!externalTarget && !ir["actors"]!.AsArray().Any(a => a!["name"]!.ToString() == target)) continue;
            var candidates = externalTarget ? outputs : commits;
            var delivered = candidates.FirstOrDefault(c => c["correlationId"]!.ToString() == correlation
                && (externalTarget ? $"Agent:{c["sender"]}" == emit["principal"]!.ToString()
                    : c["actorName"]!.ToString() == target && c["envelopeId"]!.ToString().StartsWith("agt_", StringComparison.Ordinal)));
            if (delivered != null) candidates.Remove(delivered);
            else if (!Dropped(target, correlation))
                throw new InvalidDataException($"Missing agent emit to {target}");
        }

        var replies = new List<JsonObject>();
        if (effects.Count(e => e["kind"]!.ToString() == "assign_role_task") != observations.Count(o => o["kind"]!.ToString() == "role"))
            throw new InvalidDataException("Missing role request");
        if (input["op"]!.ToString() == "resume" && roles.Remove(input["name"]!.ToString(), out var resumed))
            replies.Add(resumed);
        foreach (var role in observations.Where(o => o["kind"]!.ToString() == "role"))
        {
            if (!effects.Any(e => e["kind"]!.ToString() == "assign_role_task" && e["effect_id"]!.ToString() == role["taskId"]!.ToString()))
                throw new InvalidDataException("Missing role assignment");
            if (role["answer"]!["pause"] is { } pause) roles.Add(pause.ToString(), role);
            else replies.Add(role);
        }
        foreach (var reply in replies)
        {
            bool expired = reply["answer"]!["timedOut"]?.GetValue<bool>() == true;
            var message = (expired ? "__role_task_timeout__:" : "") + reply["task"];
            var actor = reply["actor"]!.ToString();
            var key = reply["key"]!.ToString();
            if (!events.Any(e => e["eventKind"]!.ToString() == (expired ? "ROLE_TASK_EXPIRED" : "ROLE_TASK_RESPONDED"))
                || !commits.Any(c => c["actorName"]!.ToString() == actor && c["key"]!.ToString() == key && c["msgType"]!.ToString() == message)
                    && !events.Any(e => e["eventKind"]!.ToString() == "ACTOR_GUARD_BLOCK" && e["principal"]!.ToString() == $"{actor}[{key}]"))
                throw new InvalidDataException($"Missing role reply outcome for {actor}[{key}]");
        }
    }

    private static void CheckEffects(JsonObject commit, JsonNode ir)
    {
        // Advanced handlers have straight-line effects after any guard, one target per emit and only irreversible tools.
        var actor = ir["actors"]!.AsArray().Single(a => a!["name"]!.ToString() == commit["actorName"]!.ToString())!;
        var handler = actor["handlers"]!.AsArray().Single(h => h!["msgType"]!.ToString() == commit["msgType"]!.ToString())!;
        var expected = handler["body"]!.AsArray().Select(s => s!["$type"]!.ToString() switch
        {
            "let_call" => $"tool:{s["toolName"]}.{s["opName"]}",
            "emit" => $"emit:{s["msgType"]}:{s["targets"]![0]}",
            "schedule_reminder" => $"schedule:{s["reminderName"]}:{s["afterDuration"]}",
            "assign_role_task" => $"role:{s["taskName"]}",
            "append_memory" or "curate_memory" => $"{s["$type"]}:{s["memoryName"]}",
            _ => null
        }).Where(e => e != null);
        var actual = commit["batch"]?["effects"]?.AsArray().Select(e => e!["kind"]!.ToString() switch
        {
            "invoke_tool" => $"tool:{e["tool_name"]}.{e["op_name"]}",
            "emit" => $"emit:{e["envelope"]!["msg_type"]}:{e["envelope"]!["target"]}",
            "schedule_reminder" => $"schedule:{e["reminder_name"]}:{e["after_duration"]}",
            "assign_role_task" => $"role:{e["task_name"]}",
            _ => $"{e["kind"]}:{e["memory_name"]}"
        }) ?? [];
        if (!expected.SequenceEqual(actual)) throw new InvalidDataException("Incomplete committed effects");
    }

    private static void CheckSharedMemory(JsonObject step, JsonNode input, JsonObject? previous,
        List<JsonObject> observations, List<JsonObject> effects, List<JsonObject> events)
    {
        // Generated memory programs use distinct KV keys and synchronous, non-failing append/curate effects.
        foreach (var (store, snapshot) in step["memory"]!.AsObject())
        {
            var prior = previous?["memory"]?[store];
            var canonical = prior?["canonical"]!.AsArray().Count ?? 0;
            var staged = prior?["staged"]?.AsArray().Select(e => e!["entry"]!.ToString()).ToList() ?? [];
            if (input["store"]?.ToString() == store && !observations.Any(o => o["kind"]!.ToString() == "error"))
            {
                if (input["op"]!.ToString() is "seed" or "write") canonical++;
                if (input["op"]!.ToString() == "propose") staged.Add(input["value"]!.ToString());
            }
            foreach (var model in observations.Where(o => o["kind"]!.ToString() == "model"))
                if (model["answer"]!["call"] is { } call && call["name"]!.ToString() == $"propose_memory_{store}")
                    staged.Add(call["args"]!["lesson"]!.ToString());
            foreach (var effect in effects.Where(e => e["memory_name"]?.ToString() == store))
            {
                canonical++;
                if (effect["kind"]!.ToString() == "curate_memory") staged.Remove(effect["entry"]!.ToString());
            }
            if (canonical != snapshot!["canonical"]!.AsArray().Count || staged.Count != snapshot["staged"]!.AsArray().Count)
                throw new InvalidDataException($"Incomplete shared memory history for {store}");
        }
        if (effects.Count(e => e["kind"]!.ToString() == "append_memory") != events.Count(e => e["eventKind"]!.ToString() == "MEMORY_APPEND")
            || effects.Count(e => e["kind"]!.ToString() == "curate_memory") != events.Count(e => e["eventKind"]!.ToString() == "MEMORY_CURATED"))
            throw new InvalidDataException("Missing memory delivery flights");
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
                case "model": Answer(row, "models", row["deployment"]!.ToString()); break;
                case "role": Answer(row, "roles", row["task"]!.ToString()); break;
                case "judge": Answer(row, "judges", row["name"]!.ToString()); break;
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

    private static int BatchCount(JsonObject batch, string field)
    {
        // Require already verified integrality, including exponent and decimal spellings.
        var value = batch[field]!.AsValue();
        var count = value.TryGetValue<int>(out var integer) ? integer
            : value.TryGetValue<long>(out var wide) ? wide : value.GetValue<decimal>();
        if (count is < 0 or > int.MaxValue || field == "delivered_through" && count > batch["effects"]!.AsArray().Count)
            throw new InvalidDataException($"Invalid batch {field}");
        return (int)count;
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
        HashSet<(string, string)> committed, int shadows, bool mafVsLangGraph, Dictionary<string, string> paused,
        Func<string, string, JsonArray> stateFields)
    {
        Require(step, "elapsedMs:int paused:array observations:array events:array lawSha256 escalations:array actors:array memory:object privateMemory:array budgets:array shadow:array");
        Strings(step["paused"]!.AsArray(), true);
        Strings(step["escalations"]!.AsArray());
        NormalizeSnapshots(step, ir, shadows, mafVsLangGraph);
        var escalations = step["escalations"]!.AsArray();
        for (int i = 0; mafVsLangGraph && i < escalations.Count; i++)
            escalations[i] = ModelError(escalations[i]!.ToString());
        void RoleArgs(JsonNode task, JsonNode args)
        {
            var decl = ir["roleTasks"]!.AsArray().Single(t => t!["name"]!.ToString() == task.ToString())!;
            Fields(args.AsObject(), decl["params"]!.AsArray());
        }
        void ToolArgs(JsonObject row, string tool, string operation)
        {
            var decl = ir["tools"]!.AsArray().Single(t => t!["name"]!.ToString() == tool)!;
            var op = decl["opDecls"]!.AsArray().Single(o => o!["name"]!.ToString() == operation)!;
            Fields(row["args"]!.AsObject(), op["params"]!.AsArray());
        }
        void Payload(JsonObject row, string message)
            => Fields(row["payload"]!.AsObject(), ir["messages"]!.AsArray().Single(m => m!["name"]!.ToString() == message)!["fields"]!.AsArray());
        void Envelope(JsonObject env, bool role = false)
        {
            Require(env, "envelope_id correlation_id sender target msg_type payload:object");
            if (env["root_envelope_id"] == null) env.Remove("root_envelope_id");
            else Require(env, "root_envelope_id");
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
                    case "assign_role_task":
                        Require(effect, "role_name task_name bound_hash context_args:object response_envelope:object");
                        RoleArgs(effect["task_name"]!, effect["context_args"]!);
                        Envelope(effect["response_envelope"]!.AsObject(), role: true);
                        break;
                    case "append_memory": case "curate_memory":
                        Require(effect, "memory_name entry");
                        break;
                    case "escalate":
                        Require(effect, "role_name reason");
                        break;
                    case "schedule_reminder":
                        Require(effect, "reminder_name after_duration");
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
                    var key = row["key"]!.ToString();
                    committed.Add((actor, key));
                    var declarations = stateFields(actor, key);
                    Fields(row["state"]!.AsObject(), declarations);
                    if (row["batch"] is JsonObject batch) Batch(batch, declarations);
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
                case "role":
                    Require(row, "index:int answer:object correlationId actor key role task boundHash contextArgs:object taskId");
                    RoleArgs(row["task"]!, row["contextArgs"]!);
                    break;
                case "model":
                    Require(row, "index:int answer:object agent deployment correlationId instructions tools:array messages:array");
                    Strings(row["tools"]!.AsArray());
                    var inbound = new JsonArray();
                    var instructions = row["instructions"]!.ToString();
                    foreach (var message in Rows(row, "messages"))
                    {
                        Require(message, "role");
                        if (!message.ContainsKey("text")) throw new InvalidDataException("Missing message text");
                        if (message["role"]!.ToString() == "user")
                        {
                            var text = message["text"]?.GetValue<string>();
                            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Missing inbound model text");
                            inbound.Add(text.ReplaceLineEndings("\n"));
                        }
                        if (message["role"]!.ToString() == "system")
                            instructions += "\n\n" + message["text"]?.GetValue<string>();
                    }
                    if (inbound.Count == 0) throw new InvalidDataException("Missing inbound model message");
                    if (mafVsLangGraph)
                    {
                        row["messages"] = inbound;
                        row["instructions"] = instructions.ReplaceLineEndings("\n")
                            .Replace("- You have a hard turn/tool call budget of ", "- Hard turn ceiling: ")
                            .Replace("- When your work is ready, you MUST call one of your `emit_*` tools to pass a typed message to the next actor/agent.",
                                "- When ready, you MUST call one of your `emit_*` tools to pass a typed message forward.");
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
                        foreach (var code in new[] { "ENSURES_VIOLATION", "EVAL_ERROR", "INVARIANT_VIOLATION", "EFFECT_VIOLATION" })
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
        CheckTrace(step, ir, input, events, paused);
        CheckSnapshots(step, correlations, committed, stateFields, env => Envelope(env), Batch);
    }

    private static void CheckTrace(JsonObject step, JsonNode ir, JsonNode input, List<JsonObject> events, Dictionary<string, string> paused)
    {
        int Flights(string kind) => events.Count(e => e["eventKind"]!.ToString() == kind);
        bool submit = input["op"]!.ToString() == "submit";
        int expectedIngress = input["op"]!.ToString() == "pollReminders" ? 2 : submit ? 1 : 0;
        if (Flights("EXTERNAL_IN") != expectedIngress || submit && !events.Any(e => e["eventKind"]!.ToString() == "EXTERNAL_IN"
                && e["correlationId"]!.ToString() == input["envelope"]!["correlationId"]!.ToString()))
            throw new InvalidDataException($"Missing or unexpected ingress event. Expected {expectedIngress}, got {Flights("EXTERNAL_IN")}");
        if (ir["actors"]!.AsArray().Any(a => a!["isStateless"]!.GetValue<bool>()))
            CheckActorTrace(step, ir, input, events, paused.Count);
        CheckCalls(step, input, events, paused);
    }

    private static void CheckAgentEmits(JsonObject step, JsonNode ir, List<JsonObject> events, IEnumerable<JsonObject> effects)
    {
        foreach (var agent in ir["agents"]!.AsArray())
        {
            var name = agent!["name"]!.ToString();
            var deliveries = effects.Count(effect => effect["kind"]!.ToString() == "emit" && effect["envelope"]!["target"]!.ToString() == name);
            deliveries += events.Count(e => e["eventKind"]!.ToString() == "AGENT_EMIT"
                && e["detail"]!.ToString().EndsWith($" -> {name}", StringComparison.Ordinal));
            if (deliveries == 0) continue;
            var completed = events.Count(e => e["eventKind"]!.ToString() is "AGENT_RUN" or "AGENT_ERROR"
                && e["principal"]!.ToString().StartsWith($"Agent:{name}(", StringComparison.Ordinal));
            var dropped = events.Count(e => e["eventKind"]!.ToString() == "DELIVERY_MAX_HOPS_EXCEEDED"
                && e["detail"]!.ToString().Contains($" -> {name} at hop ", StringComparison.Ordinal));
            var waiting = step["paused"]!.AsArray().Any(p => p!.ToString() == "modelRetry")
                && Rows(step, "observations").Any(o => o["kind"]!.ToString() == "model" && o["agent"]!.ToString() == name);
            if (deliveries > completed + dropped + (waiting ? 1 : 0))
                throw new InvalidDataException($"Missing agent delivery outcome for {name}");
        }
    }

    private static void CheckStatefulIngress(JsonObject step, JsonNode ir, JsonNode envelope, List<JsonObject> events, JsonObject? previous)
    {
        // A redelivery must not commit a second turn for a processed envelope.
        var target = envelope["target"]!.ToString();
        var correlation = envelope["correlationId"]!.ToString();
        var observations = Rows(step, "observations").ToList();
        if (ir["actors"]!.AsArray().Any(a => a!["name"]!.ToString() == target))
        {
            var key = envelope["payload"]!["id"]!.ToString();
            bool duplicate = previous != null && Rows(previous, "actors").Any(a =>
                a["actor_name"]!.ToString() == target && a["key"]!.ToString() == key &&
                a["state"]!["processed_ids"]!.AsArray().Any(id => id!.ToString() == envelope["envelopeId"]!.ToString()));
            if (observations.Count(o => o["kind"]!.ToString() == "commit" && o["actorName"]!.ToString() == target
                    && o["key"]!.ToString() == key && o["correlationId"]!.ToString() == correlation
                    && o["envelopeId"]!.ToString() == envelope["envelopeId"]!.ToString()) != (duplicate ? 0 : 1))
                throw new InvalidDataException($"Missing or duplicate stateful ingress commit for {target}[{key}]");
        }
        else if (!observations.Any(o => o["kind"]!.ToString() == "model" && o["agent"]!.ToString() == target
                     && o["correlationId"]!.ToString() == correlation))
        {
            // Generated agent budgets are token caps. Admission denial cannot incur new usage.
            JsonObject? Budget(JsonObject snapshot) => Rows(snapshot, "budgets").SingleOrDefault(b => b["correlationId"]!.ToString() == correlation);
            var prior = previous == null ? null : Budget(previous);
            var current = Budget(step);
            if (prior?["breached"]?.GetValue<bool>() != true
                || !JsonNode.DeepEquals(prior["totalTokens"], current?["totalTokens"])
                || !JsonNode.DeepEquals(prior["totalUsd"], current?["totalUsd"])
                || !events.Any(e => e["eventKind"]!.ToString() == "BUDGET_EXCEEDED" && e["correlationId"]!.ToString() == correlation))
                throw new InvalidDataException($"Missing agent ingress outcome for {target}");
        }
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
        // Generated pre-commit calls follow at most unconditional assignments. They are observed on
        // entry even when the handler pauses or its postcondition rejects the result.
        if (submit && Flights("ACTOR_DEDUP") == 0)
        {
            var envelope = input["envelope"]!;
            var first = Body(envelope["target"]!, envelope["msgType"]!).FirstOrDefault(s => s!["$type"]!.ToString() != "assign");
            if (first?["$type"]?.ToString() == "let_extern" && !observations.Any(o => o["kind"]!.ToString() == "extern"
                    && o["name"]!.ToString() == first["externName"]!.ToString()))
                throw new InvalidDataException("Missing required extern invocation");
            if (first?["$type"]?.ToString() == "let_call"
                && ir["tools"]!.AsArray().Single(t => t!["name"]!.ToString() == first["toolName"]!.ToString())!["effect"]!.ToString() != "ExternalIrreversible"
                && !observations.Any(o => o["kind"]!.ToString() == "tool"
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
            var targets = body.Where(s => s!["$type"]!.ToString() == "emit").SelectMany(s => s!["targets"]!.AsArray()).Select(t => t!.ToString());
            var delivered = Rows(write["batch"]!.AsObject(), "effects").Where(e => e["kind"]!.ToString() == "emit");
            if (!targets.SequenceEqual(delivered.Select(e => e["envelope"]!["target"]!.ToString())))
                throw new InvalidDataException("Incomplete actor emit targets");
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
    }

    private static void CheckCalls(JsonObject step, JsonNode input, List<JsonObject> events, Dictionary<string, string> paused)
    {
        var observations = Rows(step, "observations").ToList();
        int Count(string kind) => observations.Count(o => o["kind"]!.ToString() == kind);
        int Flights(string kind) => events.Count(e => e["eventKind"]!.ToString() == kind);
        // Calls are observed on entry; their flight is recorded on return, possibly in a later step.
        string? resumed = null;
        if (input["op"]!.ToString() == "resume" && !paused.Remove(input["name"]!.ToString(), out resumed))
            throw new InvalidDataException("Missing pause");
        foreach (var row in observations)
        {
            var kind = row["kind"]!.ToString();
            var name = kind == "modelRetry" ? "modelRetry" : row["answer"]?["pause"]?.ToString();
            if (kind == "tool" && row["answer"]!["failure"] != null) kind = "failedTool";
            if (name != null && !paused.TryAdd(name, kind)) throw new InvalidDataException("Duplicate pause");
        }
        int returnedTools = observations.Count(o => o["kind"]!.ToString() == "tool"
            && o["answer"]!["failure"] == null && o["answer"]!["pause"] == null);
        if (resumed == "tool") returnedTools++;
        int failedTools = observations.Count(o => o["kind"]!.ToString() == "tool"
            && o["answer"]!["failure"] != null && o["answer"]!["pause"] == null);
        if (resumed == "failedTool") failedTools++;
        var failedCalls = events.Count(e => e["eventKind"]!.ToString() is "OUTBOX_BATCH_RETRY_FAILED" or "OUTBOX_BATCH_DEAD"
            && e["detail"]!.ToString().Split(" error=").Last() is "temporary" or "permanent" or "unknown");
        if (!paused.Keys.ToHashSet().SetEquals(step["paused"]!.AsArray().Select(n => n!.ToString()))
            || returnedTools != Flights("ACTOR_TOOL_CALL") + Flights("OUTBOX_IRREVERSIBLE_CALL")
            || failedCalls < failedTools || failedCalls > failedTools + Flights("AGENT_ERROR")
            || Count("output") != Flights("EXTERNAL_OUT") || Count("extern") != Flights("EXTERN_FN_CALL")
            || Count("commit") != Flights("ACTOR_STASHED") + events.Count(e => e["eventKind"]!.ToString() == "ACTOR_TURN"
                && !e["principal"]!.ToString().EndsWith("[stateless]", StringComparison.Ordinal))
            || Count("role") != Flights("ROLE_TASK_REQUESTED") || Count("modelRetry") != Flights("MODEL_RATE_LIMIT_RETRY")
            || Count("model") != Count("modelRetry") + Flights("AGENT_RUN") + Flights("AGENT_ERROR")
                - events.Count(e => e["eventKind"]!.ToString() == "AGENT_RUN"
                    && e["detail"]!.ToString().Contains(", cap=exceeded hard ", StringComparison.Ordinal)
                    && !e["detail"]!.ToString().Contains(" (used=", StringComparison.Ordinal))
                + Flights("AGENT_EMIT") + Flights("MEMORY_PROPOSE") + Flights("PRIVATE_MEMORY_WRITE")
            || input["op"]!.ToString() == "read" && Count("read") + Count("error") != 1
            || input["op"]!.ToString() is "hotSwap" or "upgrade" && Flights("BUNDLE_HOT_SWAPPED") + Count("error") != 1
            || input["op"]!.ToString() is "submit" or "resume" && events.Count <= Flights("EXTERNAL_IN") && observations.Count == 0)
            throw new InvalidDataException("Incomplete observations or flight records");
    }

    private static void CheckSnapshots(JsonObject step, HashSet<string> correlations, HashSet<(string, string)> committed,
        Func<string, string, JsonArray> stateFields, Action<JsonObject> envelope, Action<JsonObject, JsonArray> batchFields)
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
            var declarations = stateFields(actor, row["key"]!.ToString());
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
            foreach (var batch in Rows(row, "pending_batches")) batchFields(batch, declarations);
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
