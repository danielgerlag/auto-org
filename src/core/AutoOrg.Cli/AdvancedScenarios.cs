using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Cli;

internal sealed class AdvancedScenarios(Func<int, int> next)
{
    private const string Model = """
        [models.tiers.worker]
        provider = "scripted"
        deployment = "local"

        """;
    private readonly JsonArray steps = [];
    private readonly JsonObject scripts = [];
    private readonly Dictionary<int, int> atomic = [];
    private string Pick(params string[] options) => options[next(options.Length)];
    private void Step(object step) => steps.Add(JsonSerializer.SerializeToNode(step));
    private void Submit(string target = "Desk", string key = "A", string correlationId = "C")
        => Step(new { op = "submit", envelope = new { envelopeId = "e" + steps.Count.ToString(CultureInfo.InvariantCulture),
            correlationId, sender = "Client", target, msgType = "Start", payload = new { id = key } } });
    private void Advance(int ms) => Step(new { op = "advance", ms });
    private void Retry() => Step(new { op = "retry" });
    private void Script(string section, string key, params object[] answers)
        => scripts[section] = new JsonObject { [key] = JsonSerializer.SerializeToNode(answers) };
    private ComparisonCase Program(string body, string bindings = "", IReadOnlyDictionary<string, string>? files = null,
        [System.Runtime.CompilerServices.CallerMemberName] string family = "")
    {
        scripts["steps"] = steps;
        return new("org Generated version \"1.0.0\"\nmsg Start(id: Id)\n" + body.ReplaceLineEndings("\n"),
            bindings.ReplaceLineEndings("\n"), scripts, files, atomic) { Family = family };
    }

    internal static ComparisonCase? Generate(int slot, Func<int, int> next)
    {
        var run = new AdvancedScenarios(next);
        return slot switch
        {
            0 => run.Overlap(),
            1 => run.Delivery(),
            3 => run.Roles(),
            5 => run.Memory(),
            8 => run.Models(),
            9 => run.Hops(),
            11 => run.Upgrade(),
            13 => run.Shadow(),
            14 => run.Tokens(),
            15 => run.Budget(),
            _ => null
        };
    }

    internal static ComparisonCase Mixed(int slot, Func<int,int> next)
    {
        var run = new AdvancedScenarios(next);
        var sample = slot switch
        {
            0 => run.Delivery() with { Family = "RecoveryDuplicate" },
            1 => run.Overlap() with { Family = "OverlapDuplicate" },
            2 => run.Roles() with { Family = "ApprovalDuplicate" },
            3 => run.ReminderUpgrade(),
            _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };
        // Redeliver the exact input, including the envelope ID, after the causal prefix.
        run.steps.Add(run.steps[0]!.DeepClone());
        run.Retry();
        return sample;
    }

    private ComparisonCase ReminderUpgrade()
    {
        Submit();
        Advance(1 + next(999));
        var sample = Program("""
            msg Done(id: Id, n: Int)
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Client { n = n + 1 reminder wake after 1h }
              on reminder wake { n = n + 2 emit Done(id, n) -> External }
            }
            """);
        var upgrade = sample with { Source = sample.Source.Replace("1.0.0", "2.0.0").Replace("n + 2", "n + 3") };
        Step(new { op = "upgrade", bundle = upgrade.Manifest(), policy = "migrate_in_place" });
        Submit(key: "B");
        Advance(3_600_000);
        Step(new { op = "pollReminders" });
        return sample;
    }

    private ComparisonCase Overlap()
    {
        var key = Pick("A", "B");
        Script("tools", "Lookup.find", new { pause = "first", result = "slow" }, new { result = "fast" });
        void Send(string type, object payload) => Step(new { op = "submit", envelope = new
            { envelopeId = "e" + steps.Count.ToString(CultureInfo.InvariantCulture), correlationId = "C", sender = "Client", target = "Desk", msgType = type, payload } });
        Send("Add", new { id = key, tag = Pick("left", "first") });
        Send("Add", new { id = key, tag = Pick("right", "second") });
        Step(new { op = "resume", name = "first" });
        atomic[steps.Count - 1] = 0;
        Send("SetValue", new { id = key, value = -1 - next(10) });
        Submit(key: key);
        Submit(key: key);
        return Program($$"""
            msg Add(id: Id, tag: Str)
            msg SetValue(id: Id, value: Int)
            msg Seen(id: Id, n: Int, result: Str)
            readonly tool Lookup { find(id: Id) -> Str }
            irreversible tool Audit { save(id: Id) -> Str }
            actor Desk[id: Id] {
              state { tags: Set<Str> = {} n: Int = 0 }
              reentrant on a: Add from Client {
                tags += a.tag
                let found = call Lookup.find(id)
                emit Seen(id, size(tags), found) -> {{Pick("Relay, External", "External, Relay")}}
              }
              on s: SetValue from Client { n = s.value }
              on s: Start from Client { call Audit.save(id) }
            }
            stateless actor Relay {
              on r: Seen from Desk { emit Seen(r.id, r.n, r.result) -> External }
            }
            verify V {
              bounds { Id: {"{{key}}"} value: {0, 1} auto_domains: false max_world_inputs_per_key: 1 }
              input Client: SetValue -> Desk
              input Client: Start -> Desk
              invariant Nonnegative: forall d in Desk: d.n >= 0
              effect Audit.save from Desk { at_most_once Once by id }
            }
            """);
    }

    private ComparisonCase Delivery()
    {
        var failure = Pick("temporary", "unknown", "permanent");
        Script("tools", "Sink.save", new { failure }, next(2) == 0 ? new { } : new { failure = Pick("unknown", "temporary", "permanent") }, new { });
        Submit();
        Retry();
        Advance(next(2) == 0 ? 999 : 1000);
        Retry();
        Advance(1);
        Retry();
        Advance(next(4) == 0 ? 86_400_000 : 2000);
        Retry();
        Submit(key: Pick("A", "B"));
        return Program($$"""
            msg Done(id: Id, n: Int)
            irreversible tool Sink { save(id: Id, n: Int) -> Str }
            irreversible tool Audit { log(id: Id) -> Str }
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Client {
                n = n + 1
                {{Pick("", "call Audit.log(id)", "emit Done(id, n) -> External")}}
                call Sink.save(id, n)
                {{Pick("call Audit.log(id)", "emit Done(id, n) -> External")}}
              }
            }
            """, "[delivery]\nfailure_backoff_sec = [1, 8]\nfailure_max_attempts = " + Pick("1", "2", "3") + "\n");
    }

    private ComparisonCase Roles()
    {
        bool late = next(2) == 0;
        object answer = new { response = new { approved = next(2) == 0 }, principal = Pick("alice", "bob") };
        object timeout = new { timedOut = true, reason = "expired" };
        Script("roles", "Check", next(2) == 0 ? [answer, timeout] : [timeout, answer]);
        Submit("Gate");
        if (late)
        {
            scripts["roles"]!["Check"]![0]!["pause"] = "human";
            Advance(86_400_000);
            Step(new { op = "resume", name = "human" });
            atomic[steps.Count - 1] = 0;
        }
        Submit("Gate", Pick("A", "B"));
        return Program($$"""
            msg Done(id: Id, n: Int)
            role Lead sla 1h timeout expire
            {{Pick("approval Check(id: Id) { prompt \"Proceed?\" }", "task Check(id: Id) { prompt \"Proceed?\" response { approved: Bool } authorizes when approved }")}}
            actor Gate[id: Id] {
              state { sent: Bool = false }
              on s: Start from Client { sent = true emit Start(id) -> Desk }
            }
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Gate { assign Check(id) -> Lead on_hash id }
              on r: Check from Lead { {{Pick("", "require r.approved")}} n = n + 1 emit Done(id, n) -> External }
              on timeout Check { n = n + 2 emit Done(id, n) -> External }
            }
            """, "[delivery]\nmax_hops = 1\n");
    }

    private ComparisonCase Memory()
    {
        var item = Pick("note", "work", "other");
        Step(new { op = "seed", store = "Notes", key = "old", value = "seed" });
        if (next(2) == 0)
            Step(new { op = "propose", agent = "Writer", store = "Notes", value = item });
        else
        {
            Script("models", "local", new { call = new { name = "private_write_Diary", args = new { key = "last", value = item } } },
                new { call = new { name = "propose_memory_Notes", args = new { lesson = item } } },
                new { call = new { name = "emit_Done_to_External", args = new { id = "A" } } }, new { });
            Submit("Writer");
        }
        if (next(2) == 0) Step(new { op = "propose", agent = "Writer", store = "Notes", value = "extra" });
        Submit();
        Step(new { op = "read", agent = "Writer", store = "Notes" });
        Step(new { op = "write", agent = "Writer", store = "Notes", key = "new", value = "new" });
        return Program($$"""
            msg Done(id: Id)
            role Lead sla 1h timeout expire
            memory Notes : kv Internal
            memory Audit : log Internal
            group Authors { Notes: read | propose {{Pick("", "| write")}} }
            group Editors { Notes: read | curate Audit: append }
            agent Writer {
              model "worker" turns 5
              memory Authors
              private_memory { Diary: kv }
              receives Start
              emits Done -> External
              escalates Lead
              "Take notes."
            }
            actor Desk[id: Id] {
              memory Editors
              state { n: Int = 0 }
              on s: Start from Client {
                n = n + 1
                {{Pick("", "append Audit(\"before\")")}}
                curate Notes("{{item}}")
                append Audit(id)
              }
            }
            """, Model);
    }

    private ComparisonCase Models()
    {
        var durable = next(2) == 0;
        Submit(durable ? "Desk" : "Helper");
        var answers = new List<object>();
        int failures = next(5);
        for (int i = 0; i < failures; i++)
        {
            answers.Add(new { failure = "temporary" });
            if (i == 3) break;
            Advance(2000 << i);
            Step(new { op = "resume", name = "modelRetry" });
        }
        var emit = new { call = new { name = "emit_Done_to_External", args = new { id = "A" } }, inputTokens = 1 + next(20) };
        if (failures > 0) atomic[steps.Count - 1] = 0;
        if (next(2) == 0) answers.Add(emit);
        answers.Add(next(3) == 0 ? new { text = "done", outputTokens = 3 } : new { failure = Pick("permanent", "unknown") });
        Script("models", "local", answers.ToArray());
        Advance(1000);
        Retry();
        return Program($$"""
            msg Done(id: Id)
            role Lead sla 1h timeout expire
            actor Desk[id: Id] {
              state { sent: Bool = false }
              on s: Start from Client { sent = true {{Pick("", "emit Done(id) -> External")}} emit Start(id) -> Helper }
            }
            agent Helper {
              model "worker" turns 5
              receives Start
              emits Done -> External
              escalates Lead
              "Answer."
            }
            """, Model);
    }

    private ComparisonCase Hops()
    {
        var relay = next(2) == 0;
        var answers = new List<object>();
        int rounds = 2 + next(3);
        for (int i = 0; i < rounds; i++)
        {
            if (relay)
            {
                answers.Add(new { call = new { name = "emit_Start_to_Echo", args = new { id = "A" } } });
                answers.Add(new { });
            }
            answers.Add(new { call = new { name = "emit_Next_to_Desk", args = new { id = "A" } } });
            answers.Add(new { });
        }
        Script("models", "local", answers.ToArray());
        Submit();
        return Program($$"""
            msg Next(id: Id)
            role Lead sla 1h timeout expire
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Client { emit Start(id) -> {{(relay ? "Relay" : "Echo")}} }
              on m: Next from Echo { n = n + 1 emit Start(id) -> {{(relay ? "Relay" : "Echo")}} }
            }
            agent Relay {
              model "worker" turns 3
              receives Start
              emits Start -> Echo
              escalates Lead
              "Forward."
            }
            agent Echo {
              model "worker" turns 3
              receives Start
              emits Next -> Desk
              escalates Lead
              "Return."
            }
            """, Model + "[delivery]\nmax_hops = " + Pick("1", "2", "3") + "\n");
    }

    private ComparisonCase Upgrade()
    {
        Submit();
        var sample = Program($$"""
            msg Done(id: Id, n: Int)
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Client { n = n + 1 {{Pick("", "emit Done(id, n) -> External")}} }
            }
            """);
        var swapped = sample with { Source = sample.Source.Replace("1.0.0", "1.0.1").Replace("n + 1", "n + 3") };
        Step(new { op = "hotSwap", bundle = swapped.Manifest() });
        Submit(key: Pick("A", "B"));
        var upgraded = sample with { Source = sample.Source.Replace("1.0.0", "2.0.0").Replace("n + 1", Pick("n + 2", "n + n")) };
        Step(new { op = "upgrade", bundle = upgraded.Manifest(), policy = Pick("migrate_in_place", "drain_in_flight") });
        Submit();
        Submit(key: "B", correlationId: "D");
        return sample;
    }

    private ComparisonCase Shadow()
    {
        Submit();
        Submit(key: Pick("A", "B"));
        return Program($$"""
            msg Done(id: Id, route: Str)
            decision Route(n: Int) -> Str first { n {{Pick(">", ">=")}} tunable(2, 0..4) => "high" else => "low" }
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Client { n = n + 1 emit Done(id, Route({{Pick("n", "n + 1")}})) -> External }
            }
            """, "[shadow]\ntunables_file = \"candidate.toml\"\nsample_rate = 1.0\n",
            new Dictionary<string, string> { ["candidate.toml"] = "[tunables]\n\"Route#0\" = " + Pick("0", "1", "3", "4") + "\n" });
    }

    private ComparisonCase Budget()
    {
        Submit();
        Advance(999 + next(3));
        Submit(key: "B");
        Submit();
        Submit(correlationId: "D");
        return Program($$"""
            role Lead sla 1h timeout expire
            budget Cap { {{Pick("max_latency_ms: 1000", "max_usd_per_correlation: 0.15")}} on_exceeded: {{Pick("halt", "escalate(Lead)")}} }
            irreversible tool Sink { save(id: Id) -> Str }
            actor Desk[id: Id] {
              state { n: Int = 0 }
              on s: Start from Client { n = n + 1 call Sink.save(id) {{Pick("", "call Sink.save(id)")}} }
            }
            """, "[tools.Sink]\nbackend = \"native\"\ncost_usd_per_call = 0.10\n");
    }

    private ComparisonCase Tokens()
    {
        Script("models", "local",
            new { call = new { name = "emit_Done_to_External", args = new { id = "A" } }, inputTokens = 3 },
            new { text = "done", outputTokens = 2 + next(3) },
            new { call = new { name = "emit_Done_to_External", args = new { id = "A" } }, inputTokens = 2 },
            new { text = "done", outputTokens = 1 });
        Submit("Helper");
        Submit("Helper");
        return Program($$"""
            msg Done(id: Id)
            role Lead sla 1h timeout expire
            budget Cap { max_tokens_per_correlation: 5 on_exceeded: {{Pick("halt", "escalate(Lead)")}} }
            agent Helper {
              model "worker" turns 4
              receives Start
              emits Done -> External
              escalates Lead
              "Answer."
            }
            """, Model + "input_usd_per_1m = 10.0\noutput_usd_per_1m = 20.0\n");
    }
}
