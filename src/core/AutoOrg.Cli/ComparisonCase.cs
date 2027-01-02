using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal sealed record ComparisonCase(string Source, string Bindings, JsonObject Inputs,
    IReadOnlyDictionary<string, string>? Sidecars = null, IReadOnlyDictionary<int, int>? AtomicRanges = null)
{
    internal const string Generator = "aorg.workflows.v2";
    internal string Family { get; init; } = "Actor";
    internal JsonArray Steps => Inputs["steps"]!.AsArray();

    private void WriteBindings(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "bindings.toml"), Bindings);
        if (Sidecars != null)
            foreach (var (name, contents) in Sidecars)
                File.WriteAllText(Path.Combine(directory, name), contents);
    }

    internal void Write(string directory)
    {
        WriteBindings(directory);
        File.WriteAllText(Path.Combine(directory, "workflow.aorg"), Source);
        File.WriteAllText(Path.Combine(directory, "inputs.json"), Inputs.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    internal JsonObject Manifest()
    {
        var spec = AorgParser.Parse(Source);
        var proof = ProofCertifier.Certify(spec);
        if (!proof.Passed) throw new InvalidDataException(string.Join("; ", proof.Failures));
        // DevBfs needs only the summary. The full certificate includes the issuance wall clock.
        var summary = ProofAttestation.FromCertificate(proof.Certificate!) with { Certificate = null };
        return JsonNode.Parse(OrgBundle.Build(spec, Source, summary).ToManifestJson())!.AsObject();
    }

    internal JsonObject Request(string directory, JsonObject manifest)
    {
        WriteBindings(directory);
        var request = Inputs.DeepClone().AsObject();
        request["bundle"] = manifest.DeepClone();
        request["bindingsPath"] = Path.Combine(directory, "bindings.toml");
        return request;
    }

    // SplitMix64: specify both the stream and its mapping to choices, independent of System.Random.
    internal static ComparisonCase Generate(int seed, int index)
    {
        ulong state = ((ulong)seed << 32) | (uint)index;
        int Next(int limit)
        {
            unchecked
            {
                var z = (state += 0x9e3779b97f4a7c15UL);
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                return (int)((z ^ (z >> 31)) % (uint)limit);
            }
        }
        T Pick<T>(params T[] values) => values[Next(values.Length)];
        // Keep the original actor corpus and its published counterexamples replayable.
        if (index >= 128 && index % 16 < 4) return AdvancedScenarios.Mixed(index % 16, Next);
        if (index >= 40 && AdvancedScenarios.Generate(index % 16, Next) is { } advanced) return advanced;
        var pool = ActorProgramPool.Statements(Next(3) == 0, true);
        var statements = Enumerable.Range(0, 1 + Next(5)).Select(_ => pool[Next(pool.Count)]).ToList();
        var number = Pick("m.pn", "c", "len(m.pk)", "len(m.items)", "size(tags)");
        var integer = $"{number} {Pick("+", "-")} {Pick("1", "2", "m.pn", "c")}";
        var real = $"{Pick("m.px", "v", "abs(m.px)", "max(v, m.px)")} {Pick("+", "-")} {Pick("0.5", "1.25", "3.0")}";
        var guard = Pick("m.pn != 0", "m.px >= 0", "!(m.pk in tags)", "true");
        var target = Pick("External", "Relay");
        var source = $$"""
            org Generated version "1.0.0"
            msg Work(id: Id, pn: Int, px: Float, pk: Str, items: List<Str>)
            msg Open(id: Id)
            msg Check(id: Id)
            msg Probe(id: Id)
            msg Result(id: Id, n: Int, x: Float, width: Int, tier: Str, flag: Bool, items: List<Str>)
            msg Seen(id: Id, value: Str, n: Int)
            readonly tool Lookup { find(id: Id) -> Str }
            irreversible tool Audit { save(id: Id, n: Int) -> Str }
            extern bounded(n: Int) -> Int ensures result >= 0
            decision Tier(n: Int, x: Float) -> Str first {
              n > tunable(1, 0..4) => "high"
              x >= tunable(0.5, 0.25..1.0) => "mid"
              else => "low"
            }
            actor Desk[id: Id] {
              state { ready: Bool = false c: Int = 0 v: Float = 0.5 f: Bool = false t: Str = "" tags: Set<Str> = {} }
              on o: Open from Client { ready = true }
              on m: Work from Client {
                stash_until ready
                require {{guard}}
                tags += m.pk
                {{string.Join("\n    ", statements)}}
                emit Result(id, {{integer}}, {{real}}, len(m.pk), Tier(m.pn, m.px), f, m.items) -> {{target}}
              }
              reentrant on p: Probe from Client {
                let found = call Lookup.find(id)
                c = c + 1
                call Audit.save(id, c)
                emit Seen(id, found, c) -> External
              }
              on a: Check from Client { let b = extern bounded(c) c = b }
            }
            stateless actor Relay {
              on r: Result from Desk { emit Result(r.id, r.n, r.x, r.width, r.tier, r.flag, r.items) -> External }
              on p: Probe from Client { emit Seen(p.id, "echo", 0) -> External }
            }
            """;
        var inputs = JsonNode.Parse("""
            {"steps":[],"tools":{"Lookup.find":[{"pause":"first","result":"slow"},{"result":"fast"}]},
             "externs":{"bounded":[{"result":1}]}}
            """)!.AsObject();
        if (Next(3) == 0) inputs["externs"]!["bounded"]![0]!["result"] = -1;
        var steps = inputs["steps"]!.AsArray();
        void Submit(string type, string key = "A", string actor = "Desk", int? n = null)
        {
            var payload = new JsonObject { ["id"] = key };
            if (type == "Work")
            {
                payload["pn"] = n ?? Pick(-1, 0, 1, 2, 3, Next(50));
                payload["px"] = Pick(0.1, -0.5, 0.75, 0.25, 1.0, 1e-20, 2e6, 9007199254740992d, double.MaxValue, double.Epsilon);
                payload["pk"] = Pick("", "ab", "\U0001F680", "e\u0301", "z");
                payload["items"] = Next(3) == 0 ? new JsonArray() : new JsonArray("z", "a", "z");
            }
            var envelopeId = "e" + steps.Count.ToString(CultureInfo.InvariantCulture);
            steps.Add(JsonSerializer.SerializeToNode(new { op = "submit", envelope = new
                { envelopeId, correlationId = "corr-" + key, sender = "Client", target = actor, msgType = type, payload } }));
        }
        Submit("Work");
        if (Next(2) == 0) Submit("Work");
        Submit("Open");
        steps.Add(steps.Last()!.DeepClone());
        Submit("Open", "B");
        int count = 1 + Next(5);
        for (int i = 0; i < count; i++) Submit("Work", Pick("A", "B"));
        int pause = steps.Count;
        Submit("Probe");
        Submit("Probe");
        steps.Add(new JsonObject { ["op"] = "resume", ["name"] = "first" });
        Submit("Probe", "A", "Relay");
        Submit("Check");
        Submit("Work", n: Pick(int.MaxValue, int.MinValue, 46341));
        var bindings = "[tunables]\n\"Tier#0\" = " + Pick("0", "2", "4") + "\n\"Tier#1\" = " + Pick("0.25", "0.75", "1.0") + "\n";
        return new(source.ReplaceLineEndings("\n"), bindings, inputs,
            AtomicRanges: new Dictionary<int, int> { [pause + 2] = pause });
    }
}
