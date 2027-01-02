using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    private sealed class Scenario(JsonObject request) : TimeProvider, IRoleTaskHandler, IOrgExternDispatcher
    {
        private readonly Dictionary<(string, string), int> _positions = [];
        private readonly HashSet<string> _correlations = [];
        private readonly Dictionary<string, ActorDecl> _storedActors = [];
        private readonly List<Task> _workers = [];
        private readonly Dictionary<string, TaskCompletionSource> _paused = [];
        private readonly List<FlightEvent> _events = [];
        private readonly List<JsonObject> _observations = [];
        private TaskCompletionSource _boundary = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _ms;
        private long _retryDue;
        private bool _closing;
        private string? _invalid;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_ms);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ms;
        private static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web)!;
        private static string Text(JsonNode obj, string key) => obj[key]?.GetValue<string>() ?? throw new InvalidDataException($"Missing {key}");

        private void Observe(string kind, object data)
        {
            var row = Node(data).AsObject();
            row["kind"] = kind;
            lock (_observations) _observations.Add(row);
        }

        // Only one operation runs at a time. A scripted wait hands control to the next step.
        private Task PauseAsync(string name, CancellationToken ct)
        {
            if (_closing) throw new OperationCanceledException();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_paused.TryAdd(name, gate))
                throw new InvalidDataException(_invalid = $"Duplicate pause: {name}");
            _boundary.SetResult();
            return gate.Task.WaitAsync(ct);
        }

        private Task RetryAsync(TimeSpan delay, CancellationToken ct)
        {
            _retryDue = _ms + (long)delay.TotalMilliseconds;
            Observe("modelRetry", new { delayMs = (long)delay.TotalMilliseconds });
            return PauseAsync("modelRetry", ct);
        }

        private async Task<JsonObject> AnswerAsync(string section, string key, string kind, object data, CancellationToken ct)
        {
            var index = _positions.GetValueOrDefault((section, key));
            _positions[(section, key)] = index + 1;
            var script = request[section]?[key]?.AsArray();
            var answer = script is null ? new JsonObject() : script[Math.Min(index, script.Count - 1)]!.AsObject();
            var row = Node(data).AsObject();
            row["index"] = index;
            row["answer"] = answer.DeepClone();
            Observe(kind, row);
            if (answer["pause"] is { } pause) await PauseAsync(pause.GetValue<string>(), ct);
            switch (answer["failure"]?.GetValue<string>())
            {
                case null: return answer;
                case "temporary": throw new HttpRequestException("temporary", null, HttpStatusCode.ServiceUnavailable);
                case "unknown": throw new InvalidOperationException("unknown");
                case "permanent": throw new HttpRequestException("permanent", null, HttpStatusCode.BadRequest);
                default: throw new InvalidDataException(_invalid = "Unknown failure");
            }
        }

        private sealed class Tool(Scenario run, string name) : IOrgToolAdapter
        {
            public string ToolName => name;
            public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
            {
                var answer = await run.AnswerAsync("tools", $"{name}.{opName}", "tool",
                    new { ctx.CorrelationId, ctx.CallerPrincipal, ctx.CallerKey, tool = name, op = opName, args, ctx.IdempotencyKey }, ct);
                return answer.ContainsKey("result") ? UnwrapNode(answer["result"]) : "ok";
            }
        }

        public async Task<object?> InvokeAsync(string name, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
            => UnwrapNode((await AnswerAsync("externs", name, "extern", new { name, args }, ct))["result"]);

        public async Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest r, CancellationToken ct)
        {
            var answer = await AnswerAsync("roles", r.TaskName, "role", new
            {
                r.CorrelationId, actor = r.ActorName, key = r.ActorKey, role = r.RoleName, task = r.TaskName,
                r.BoundHash, r.ContextArgs, taskId = r.EffectId
            }, ct);
            return new(DeserializeMap(answer["response"]?.AsObject()), answer["principal"]?.GetValue<string>() ?? "operator",
                answer["timedOut"]?.GetValue<bool>() ?? false, answer["reason"]?.GetValue<string>() ?? "expired");
        }

        private sealed class Driver(Scenario run, string provider) : IOrgModelDriver
        {
            public string Name => provider;
            public ModelRetryPolicy Retry { get; } = new() { WaitAsync = run.RetryAsync };
            public void Validate(OrgRuntimeConfig config) { }
            public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
            public bool HandlesJudge(DecisionTierBinding tier) => tier.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase);
            public Func<string, string, float[]?>? TryCreateEmbedder() => null;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            public async Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken ct)
            {
                var a = await run.AnswerAsync("judges", judge.Name, "judge", new { judge.Name, evidence }, ct);
                return new(DeserializeMap(a["result"]?.AsObject()), 0, a["inputTokens"]?.GetValue<int>() ?? 0,
                    a["outputTokens"]?.GetValue<int>() ?? 0, "scripted");
            }

            public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest r)
            {
                var agent = new ChatClientAgent(r.Wrap(new Client(run, r)), instructions: r.Instructions, name: r.Agent.Name, tools: r.Tools);
                return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = r.CancellationToken });
            }
        }

        private sealed class Client(Scenario run, ModelAgentRequest r) : IChatClient
        {
            private int _id;
            public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                var a = await run.AnswerAsync("models", r.Tier.Deployment, "model", new
                {
                    r.CorrelationId, agent = r.Agent.Name, r.Tier.Deployment, r.Instructions,
                    tools = options?.Tools?.Select(t => t.Name).ToArray() ?? [],
                    messages = messages.Select(m => new { role = m.Role.Value, m.Text })
                }, cancellationToken);
                var message = a["call"] is { } call
                    ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{++_id}", Text(call, "name"), DeserializeMap(call["args"]?.AsObject()))])
                    : new ChatMessage(ChatRole.Assistant, a["text"]?.GetValue<string>() ?? "done");
                return new ChatResponse(message)
                {
                    Usage = new UsageDetails { InputTokenCount = a["inputTokens"]?.GetValue<int>() ?? 0, OutputTokenCount = a["outputTokens"]?.GetValue<int>() ?? 0 }
                };
            }
            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }

        public async Task<TckResponse> RunAsync(CancellationToken ct)
        {
            foreach (var section in new[] { "tools", "models", "externs", "judges", "roles" })
            foreach (var (key, script) in request[section]?.AsObject() ?? [])
            {
                if (script is not JsonArray { Count: > 0 } answers)
                    throw new InvalidDataException($"Expected nonempty script for {section}.{key}");
                foreach (var a in answers)
                {
                    if (a is not JsonObject answer || a["failure"]?.GetValue<string>() is not (null or "unknown" or "temporary" or "permanent")
                        || (answer.TryGetPropertyValue("pause", out var pause) && pause?.GetValue<string>() is null or "" or "modelRetry"))
                        throw new InvalidDataException($"Invalid answer for {section}.{key}");
                    if (answer.TryGetPropertyValue("call", out var node))
                    {
                        if (node is not JsonObject call || Text(call, "name").Length == 0
                            || (call.TryGetPropertyValue("args", out var args) && args is not JsonObject))
                            throw new InvalidDataException($"Invalid call for {section}.{key}");
                    }
                    foreach (var field in new[] { "inputTokens", "outputTokens" })
                        if (answer.TryGetPropertyValue(field, out var count) && count?.GetValue<int>() is null or < 0)
                            throw new InvalidDataException($"Invalid {field} for {section}.{key}");
                }
            }
            var bundle = OrgBundle.FromManifestJson(request["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
            RememberActors(bundle.Spec);
            var cfg = OrgRuntimeConfig.FromBindingsFile(Text(request, "bindingsPath"), bundle.Spec);
            var providers = cfg.ModelTiers.Values.Select(t => t.Provider).Concat(cfg.DecisionTiers.Values.Select(t => t.Provider));
            var steps = request["steps"]!.AsArray();
            var tools = bundle.Spec.Tools.Select(t => t.Name).Concat(steps.Where(s => s?["bundle"] is not null)
                .SelectMany(s => s!["bundle"]!["ir"]!["tools"]!.AsArray().Select(t => Text(t!, "name"))));
            int schedule = 0;
            var reminders = new InMemoryReminderStore(this, () => Interlocked.Increment(ref schedule).ToString("x8"));
            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, tools.Distinct().Select(n => new Tool(this, n)),
                this, this, reminderStore: reminders, timeProvider: this, modelDrivers: providers.Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new Driver(this, n)))
                { OnErrorLog = _ => { } };
            engine.OutboxRetry = engine.OutboxRetry with { Jitter = false };
            engine.InternalDelivery.AutomaticDeferredRetries = false;
            engine.OnExternalOutput += o => Observe("output", new { o.EnvelopeId, o.RootEnvelopeId, o.CorrelationId, o.Sender, o.MsgType, o.Payload });
            engine.OnActorCommitted = (env, entry) => Observe("commit", new
            {
                env.CorrelationId, env.EnvelopeId, env.MsgType, entry.ActorName, entry.Key,
                state = entry.State.SnapshotForSerialization(),
                batch = JsonNode.Parse(ActorStateCodec.SerializeEntry(entry))!["pending_batches"]!.AsArray().SingleOrDefault()
            });
            engine.OnSignal += signal =>
            {
                if (signal.Data is FlightEvent flight) _events.Add(flight);
            };
            var results = new JsonArray();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                foreach (var step in steps)
                {
                    _boundary = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var action = Text(step!, "op");
                    if (action == "resume")
                    {
                        var name = Text(step!, "name");
                        if (name == "modelRetry" && _ms < _retryDue) throw new InvalidDataException("Retry not due");
                        if (!_paused.Remove(name, out var gate)) throw new InvalidDataException($"No pause: {name}");
                        gate.SetResult();
                    }
                    else
                    {
                        ValidateStep(action, step!);
                        _workers.Add(Task.Run(() => ExecuteAsync(engine, action, step!, stop.Token)));
                    }
                    await _boundary.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    if (_invalid is not null) throw new InvalidDataException(_invalid);
                    results.Add(await SnapshotAsync(engine, ct));
                    _observations.Clear();
                    _events.Clear();
                }
                if (_paused.Count != 0) throw new InvalidDataException("Unreleased scenario pause");
                return new(true, new JsonObject { ["steps"] = results });
            }
            finally
            {
                _closing = true;
                stop.Cancel();
                foreach (var gate in _paused.Values) gate.TrySetCanceled();
                var workers = Task.WhenAll(_workers);
                try { await workers; }
                catch (OperationCanceledException) when (workers.IsCanceled && stop.IsCancellationRequested)
                {
                    // Preserve the schedule error that triggered cancellation of paused turns.
                }
            }
        }

        private static void ValidateStep(string action, JsonNode step)
        {
            switch (action)
            {
                case "submit":
                    foreach (var field in new[] { "envelopeId", "sender", "target", "correlationId", "msgType" })
                        if (Text(step["envelope"]!, field).Length == 0) throw new InvalidDataException($"Empty {field}");
                    if (step["envelope"]!["payload"] is not JsonObject) throw new InvalidDataException("Invalid payload");
                    break;
                case "advance":
                    if (step["ms"]!.Deserialize<long>() < 0) throw new InvalidDataException("Negative advance");
                    break;
                case "retry" or "pollReminders": break;
                case "hotSwap" or "upgrade":
                    if (step["bundle"] is not JsonObject) throw new InvalidDataException("Missing bundle");
                    if (step.AsObject().ContainsKey("policy") && Text(step, "policy") is not ("drain_in_flight" or "migrate_in_place"))
                        throw new InvalidDataException("Invalid upgrade policy");
                    break;
                case "seed" or "read" or "write" or "propose":
                    _ = Text(step, "store");
                    _ = Text(step, action == "seed" ? "key" : "agent");
                    if (action == "write" && step.AsObject().ContainsKey("key")) _ = Text(step, "key");
                    if (action != "read") _ = Text(step, "value");
                    break;
                default: throw new InvalidDataException($"Unknown step: {action}");
            }
        }

        private async Task ExecuteAsync(OrgFabricEngine engine, string action, JsonNode step, CancellationToken ct)
        {
            try
            {
                switch (action)
                {
                    case "submit":
                        var e = step["envelope"]!;
                        var corr = Text(e, "correlationId");
                        _correlations.Add(corr);
                        await engine.SubmitExternalAsync(corr, Text(e, "sender"), Text(e, "target"), Text(e, "msgType"),
                            DeserializeMap(e["payload"]?.AsObject()), Text(e, "envelopeId"), ct);
                        break;
                    case "advance":
                        _ms = checked(_ms + step["ms"]!.Deserialize<long>());
                        break;
                    case "pollReminders":
                        await engine.PollDueRemindersAsync(ct);
                        break;
                    case "retry":
                        await engine.RecoverPendingOutboxesAsync(ct);
                        break;
                    case "hotSwap":
                        engine.HotSwapBundle(OrgBundle.FromManifestJson(step["bundle"]!.ToJsonString(), ProofPolicy.DevBfs));
                        break;
                    case "upgrade":
                        var policy = step["policy"]?.GetValue<string>() == "drain_in_flight" ? UpgradePolicy.DrainInFlight : UpgradePolicy.MigrateInPlace;
                        await engine.UpgradeBundleAsync(OrgBundle.FromManifestJson(step["bundle"]!.ToJsonString(), ProofPolicy.DevBfs), policy, ct);
                        break;
                    case "seed":
                        engine.Memory.SeedKeyValue(Text(step, "store"), Text(step, "key"), Text(step, "value"));
                        break;
                    default:
                        var agent = engine.ActiveBundle.Spec.Agents.Single(a => a.Name == Text(step, "agent"));
                        var store = Text(step, "store");
                        if (action == "read") Observe("read", new { entries = engine.Memory.ReadCanonical(agent.Name, agent.MemoryGroups, store) });
                        else if (action == "write") engine.Memory.WriteCanonical(agent.Name, agent.MemoryGroups, store, step["key"]?.GetValue<string>(), Text(step, "value"));
                        else engine.Memory.Propose(agent.Name, agent.MemoryGroups, store, Text(step, "value"));
                        break;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Observe("error", new { type = ex.GetType().Name, ex.Message });
            }
            finally { _boundary.TrySetResult(); }
        }

        private void RememberActors(OrgSpec spec)
        {
            // Keep retired names, but never coerce pinned keys to a different law's field types.
            foreach (var actor in spec.Actors)
                _storedActors.TryAdd(actor.Name, actor with { StateFields = [] });
        }

        private async Task<JsonObject> SnapshotAsync(OrgFabricEngine engine, CancellationToken ct)
        {
            var spec = engine.ActiveBundle.Spec;
            RememberActors(spec);
            var entries = await engine.ActorStore.LoadAllAsync(_storedActors, ct);
            return Node(new
            {
                elapsedMs = _ms, paused = _paused.Keys, observations = _observations, events = _events,
                engine.ActiveBundle.LawSha256, engine.Escalations,
                actors = entries.Select(e => JsonNode.Parse(ActorStateCodec.SerializeEntry(e))),
                memory = spec.Memories.ToDictionary(m => m.Name, m => new
                {
                    canonical = engine.Memory.PeekCanonical(m.Name),
                    staged = engine.Memory.PeekStaged(m.Name).Select(s => new { s.ProposedBy, s.Entry })
                }),
                privateMemory = spec.Agents.SelectMany(a => a.PrivateMemoryDecls.Select(m =>
                    new { agent = a.Name, store = m.Name, entries = engine.Memory.ReadPrivate(a.Name, a.Name, m.Name) })),
                budgets = _correlations.Select(engine.Budgets.PeekSnapshot),
                shadow = JsonSerializer.SerializeToNode(engine.ShadowRunner?.Records ?? [])
            }).AsObject();
        }
    }
}
