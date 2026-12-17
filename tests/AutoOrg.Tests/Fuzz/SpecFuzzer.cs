using System.Text;

namespace AutoOrg.Tests.Fuzz;

/// <summary>Which optional language features a generated spec uses (for reporting coverage of a fuzz run).</summary>
[Flags]
public enum FuzzFeature : long
{
    None = 0,
    Agent = 1L << 0,
    Approval = 1L << 1,
    Timer = 1L << 2,
    Reminder = 1L << 3,
    Stash = 1L << 4,
    Temporal = 1L << 5,
    Singleton = 1L << 6,
    DuplicateEmit = 1L << 7,
    ExternalEmit = 1L << 8,
    UnhandledMessage = 1L << 9,
    AclMiss = 1L << 10,
    SetState = 1L << 11,
    TwoKeys = 1L << 12,
    Escalate = 1L << 13,
    Reentrant = 1L << 14,
    ToolCall = 1L << 15,
    RepeatingTick = 1L << 16,
    CancelTick = 1L << 17,
    GlobalInvariant = 1L << 18,
    OffsetCompare = 1L << 19,
    LengthCompare = 1L << 20,
    AbsCompare = 1L << 21,
    JudgeThreshold = 1L << 22,
    ExternEnsures = 1L << 23,
    TypedBounds = 1L << 24,

    // TLA+ parity block (<see cref="SpecFuzzer.ParityBlock"/>): constructs the TLA+ backend once translated differently.
    MixedNumeric = 1L << 25,
    Tunable = 1L << 26,
    Utility = 1L << 27,
    StrOps = 1L << 28,
    StrKey = 1L << 29,
    IrreversibleCost = 1L << 30,
    ReentrantSet = 1L << 31,
    LargeFloat = 1L << 32,

    // Value-representation block (<see cref="SpecFuzzer.TypeProbe"/>).
    SubMilliGap = 1L << 33,
    PlaceholderLiteral = 1L << 34,
    IntIntoFloat = 1L << 35,
    WideInt = 1L << 36,

    // Numeric fidelity & unique hit-policy probes (<see cref="SpecFuzzer.NumericProbe"/>).
    FloatRange = 1L << 37,
    FloatRounding = 1L << 38,
    UniqueDecision = 1L << 39,
}

public sealed record FuzzSpec(int Seed, string Source, FuzzFeature Features, string? ExpectedError = null);

/// <summary>
/// Deterministic, seedable generator of small well-formed <c>.aorg</c> specs for differential testing of the BFS
/// checker, TLC, and the runtime. Actors only emit to actors declared after them (plus agents and External), so every
/// generated state space is finite; bounds are kept tiny so TLC finishes in seconds.
/// </summary>
public static class SpecFuzzer
{
    private sealed record Msg(string Name, bool HasN, bool HasB);

    private sealed class Actor(string name, bool keyed)
    {
        public string Name { get; } = name;
        public bool Keyed { get; } = keyed;
        public bool HasG { get; set; }
        public bool HasTags { get; set; }
        public bool Reentrant { get; set; }
        public bool CallsTool { get; set; }
        /// <summary>Domain probe (see <see cref="DomainProbe"/>): an extra state field and handler.</summary>
        public string? ExtraState { get; set; }
        public string? ExtraHandler { get; set; }
        // msg type -> senders that emit it to this actor
        public SortedDictionary<string, SortedSet<string>> Inbound { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unhandled { get; } = [];
        public HashSet<string> AclMissing { get; } = [];
        public StringBuilder Body { get; } = new();
    }

    private sealed class Ctx(Random rng, Random ext, List<Msg> msgs, List<Actor> actors)
    {
        public Random Rng { get; } = rng;
        /// <summary>Draws for features added after the first generator version, so older seeds keep their specs.</summary>
        public Random Ext { get; } = ext;
        public List<Msg> Msgs { get; } = msgs;
        public List<Actor> Actors { get; } = actors;
        public FuzzFeature Features { get; set; }
        public string? Role { get; set; }
        public string? AgentName { get; set; }
        public Msg? AgentReceives { get; set; }
        public bool Chance(double p) => Rng.NextDouble() < p;
        public bool ExtChance(double p) => Ext.NextDouble() < p;
        public T Pick<T>(IReadOnlyList<T> items) => items[Rng.Next(items.Count)];
    }

    public static FuzzSpec Generate(int seed)
    {
        var rng = new Random(seed);
        var msgs = Enumerable.Range(0, rng.Next(2, 5))
            .Select(i => new Msg($"M{i}", rng.NextDouble() < 0.5, rng.NextDouble() < 0.4))
            .ToList();
        int actorCount = rng.Next(1, 4);
        var actors = Enumerable.Range(0, actorCount)
            .Select(i => new Actor($"A{i}", !(i > 0 && rng.NextDouble() < 0.12)))
            .ToList();
        var ctx = new Ctx(rng, new Random(unchecked(seed * 31 + 17)), msgs, actors);
        var probe = DomainProbe(seed);
        if (probe is not null)
        {
            actors[0].ExtraState = probe.State;
            actors[0].ExtraHandler = probe.Handler;
            ctx.Features |= probe.Feature;
        }
        // Its own stream, so neither the base generator's draws nor other extensions change when it does.
        var parity = ParityBlock.Generate(new Random(unchecked(seed * 53 + 101)));
        ctx.Features |= parity?.Features ?? FuzzFeature.None;
        var typeProbe = TypeProbe.Generate(new Random(unchecked(seed * 97 + 13)));
        ctx.Features |= typeProbe?.Feature ?? FuzzFeature.None;
        var numericProbe = probe is null ? NumericProbe.Generate(new Random(unchecked(seed * 131 + 37))) : null;
        ctx.Features |= numericProbe?.Feature ?? FuzzFeature.None;
        foreach (var a in actors)
        {
            a.HasG = ctx.Chance(0.5);
            a.HasTags = ctx.Chance(0.4);
            if (!a.Keyed) ctx.Features |= FuzzFeature.Singleton;
            if (a.HasTags) ctx.Features |= FuzzFeature.SetState;
            a.Reentrant = a.Keyed && ctx.ExtChance(0.2);
            a.CallsTool = a.Reentrant || ctx.ExtChance(0.15);
            if (a.Reentrant) ctx.Features |= FuzzFeature.Reentrant;
            if (a.CallsTool) ctx.Features |= FuzzFeature.ToolCall;
        }

        bool agent = ctx.Chance(0.35);
        if (agent || ctx.Chance(0.35))
            ctx.Role = "R";
        if (agent)
        {
            ctx.AgentName = "G";
            ctx.AgentReceives = ctx.Pick(msgs);
            ctx.Features |= FuzzFeature.Agent;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"org Fuzz{seed} version \"1.0\" {{");
        foreach (var m in msgs)
        {
            var fields = new List<string> { "id: Id" };
            if (m.HasN) fields.Add("n: Int");
            if (m.HasB) fields.Add("b: Bool");
            sb.AppendLine($"  msg {m.Name}({string.Join(", ", fields)})");
        }
        if (ctx.Role is not null)
        {
            sb.AppendLine($"  role {ctx.Role} {{ sla: 1h on_timeout -> expire }}");
            sb.AppendLine("  role_task Approve(id: Id) { prompt: \"Approve\" response { approved: Bool } authorizes when approved }");
        }
        if (probe is not null) sb.Append(probe.Decls);
        if (parity is not null) sb.Append(parity.Declarations);
        if (typeProbe is not null) sb.Append(typeProbe.Declarations);
        if (numericProbe is not null) sb.Append(numericProbe.Declarations);

        // World input feeds the first actor; a second world_emit sometimes feeds the agent or the first actor again.
        var worldEmits = new List<string>();
        var w0 = ctx.Pick(msgs);
        worldEmits.Add($"world_emit Env : {w0.Name} -> A0");
        AddInbound(actors[0], w0.Name, "Env");

        Actor? agentTarget = null;
        Msg? agentEmits = null;
        if (ctx.AgentName is not null)
        {
            agentTarget = ctx.Pick(actors);
            agentEmits = ctx.Pick(msgs);
            AddInbound(agentTarget, agentEmits.Name, ctx.AgentName);
            if (ctx.Chance(0.3))
                worldEmits.Add($"world_emit Feed : {ctx.AgentReceives!.Name} -> {ctx.AgentName}");
        }
        else if (ctx.Chance(0.2))
        {
            var w1 = ctx.Pick(msgs);
            worldEmits.Add($"world_emit Env2 : {w1.Name} -> A0");
            AddInbound(actors[0], w1.Name, "Env2");
        }

        for (int i = 0; i < actors.Count; i++)
            GenerateActor(ctx, i);

        if (ctx.AgentName is not null)
        {
            sb.AppendLine($"  agent {ctx.AgentName} {{");
            sb.AppendLine("    harness { model: tier(\"m\"), max_turns: 3 }");
            sb.AppendLine("    memory_groups: []");
            sb.AppendLine("    tools: []");
            sb.AppendLine("    decisions: []");
            sb.AppendLine($"    receives: [{ctx.AgentReceives!.Name}]");
            sb.AppendLine($"    emits: [{agentEmits!.Name} -> {agentTarget!.Name}]");
            sb.AppendLine($"    escalates_to: {ctx.Role}");
            sb.AppendLine("    directive: \"fuzz\"");
            sb.AppendLine("  }");
        }
        bool tool = actors.Any(a => a.CallsTool);
        if (tool)
            sb.AppendLine("  tool T { effect: read_only op probe(n: Int) -> Int }");
        foreach (var a in actors)
            sb.Append(a.Body);
        if (parity is not null) sb.Append(parity.Actors);
        if (typeProbe is not null) sb.Append(typeProbe.Actors);
        if (numericProbe is not null) sb.Append(numericProbe.Actors);

        sb.AppendLine("  verify V {");
        // A domain probe adds a world input with several payload fields; keep its specs to one key so BFS stays small.
        var ids = ctx.Chance(0.25) && probe is null ? "Id: {\"K1\", \"K2\"}" : "Id: {\"K1\"}";
        if (ids.Contains("K2", StringComparison.Ordinal)) ctx.Features |= FuzzFeature.TwoKeys;
        var bounds = new List<string>
        {
            ids,
            $"MaxMailboxes: {{{rng.Next(2, 5)}}}",
            $"MaxAgentSteps: {{{rng.Next(1, 4)}}}",
            $"MaxWorldInputsPerKey: {{{rng.Next(1, 3)}}}",
        };
        if (tool) bounds.Add("probe: {0, 1}");
        if (probe is { Bounds.Length: > 0 }) bounds.Add(probe.Bounds);
        if (probe is not null) worldEmits.Add("world_emit EnvD : MD -> A0");
        // `AutoDomains: {false}` applies to the whole verify block, so it would switch the domain probe off.
        if (typeProbe is { Bounds.Length: > 0 }) bounds.Add(typeProbe.Bounds);
        if (numericProbe is { Bounds.Length: > 0 }) bounds.Add(numericProbe.Bounds);
        if (parity is not null) bounds.AddRange(parity.Bounds.Where(b => probe is null || !b.StartsWith("AutoDomains:", StringComparison.Ordinal)));
        sb.AppendLine($"    bounds {{ {string.Join(" ", bounds)} }}");
        foreach (var w in worldEmits) sb.AppendLine($"    {w}");
        if (parity is not null) sb.Append(parity.VerifyLines);
        if (typeProbe is not null) sb.Append(typeProbe.VerifyLines);
        if (numericProbe is not null) sb.Append(numericProbe.VerifyLines);

        int invariants = rng.Next(1, 3);
        for (int i = 0; i < invariants; i++)
        {
            var a = ctx.Pick(actors);
            sb.AppendLine($"    invariant Inv{i}: always forall x in {a.Name}: {InvariantPredicate(ctx, a)}");
        }
        if (ctx.ExtChance(0.25))
        {
            var a = ctx.Actors[ctx.Ext.Next(ctx.Actors.Count)];
            sb.AppendLine($"    invariant Few: always forall x in {a.Name}: x.c <= 1");
        }
        if (ctx.AgentName is not null && ctx.ExtChance(0.3))
        {
            ctx.Features |= FuzzFeature.GlobalInvariant;
            sb.AppendLine("    invariant Cost: always correlation_cost <= 0.25");
        }
        if (probe is not null)
            sb.AppendLine("    invariant NoHit: always forall x in A0: !x.hit");
        if (ctx.Chance(0.35))
        {
            ctx.Features |= FuzzFeature.Temporal;
            var a = ctx.Pick(actors);
            sb.AppendLine($"    temporal Live: eventually forall x in {a.Name}: {LivenessPredicate(ctx, a)}");
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return new FuzzSpec(seed, sb.ToString(), ctx.Features, numericProbe?.ExpectedError);
    }

    /// <summary>
    /// A self-contained part of the spec: actor P keyed by a Str field (optionally reentrant) fed by its own world inputs,
    /// and Q keyed by the same Str field, fed by P with keys outside every bound. P mixes Int and Float arithmetic and
    /// comparisons, table decisions with tunables, utility scores, string emptiness/length, irreversible tool spend
    /// before a guard, large Float values, and reentrant set updates interleaving with a second handler.
    /// </summary>
    public sealed record ParityBlock(string Declarations, string Actors, IReadOnlyList<string> Bounds, string VerifyLines, FuzzFeature Features)
    {
        public static ParityBlock? Generate(Random r)
        {
            if (r.NextDouble() >= 0.45) return null;
            bool Chance(double p) => r.NextDouble() < p;
            var features = FuzzFeature.StrKey | FuzzFeature.MixedNumeric;
            bool reentrant = Chance(0.35), irreversible = Chance(0.35), tunable = Chance(0.4), utility = Chance(0.4);
            bool large = Chance(0.2), strOps = Chance(0.6), q = Chance(0.5), autoDomains = Chance(0.2);

            var decl = new StringBuilder();
            decl.AppendLine("  msg PIn(pk: Str, pn: Int, px: Float)");
            if (reentrant) decl.AppendLine("  msg PMark(pk: Str)");
            if (q) decl.AppendLine("  msg PNext(pk: Str, pn: Int)");
            if (irreversible)
            {
                features |= FuzzFeature.IrreversibleCost;
                decl.AppendLine("  tool Pay { effect: external_irreversible op pay(pk: Str) -> Str cost_usd: 0.30 }");
            }
            if (reentrant)
            {
                features |= FuzzFeature.ReentrantSet;
                decl.AppendLine("  tool Look { effect: read_only op get(pk: Str) -> Int }");
            }
            if (tunable)
            {
                features |= FuzzFeature.Tunable;
                decl.AppendLine("  decision PTier(pn: Int, px: Float) -> Str by table(first) {");
                decl.AppendLine("    when pn > tunable(1, 0..2) => \"Hi\"");
                decl.AppendLine("    when px >= tunable(0.5, 0.25..1.0) => \"Mid\"");
                decl.AppendLine("    when true => \"Lo\"");
                decl.AppendLine("  }");
            }
            if (utility)
            {
                features |= FuzzFeature.Utility;
                // Spans dividing the weights keep every score a whole number of milli-units.
                decl.AppendLine("  decision PScore(pn: Int, px: Float) -> Float by utility {");
                decl.AppendLine("    require pn >= 0");
                decl.AppendLine($"    maximize {(Chance(0.5) ? "0.5" : "1.0")} * linear(pn, 0..4) + 1.0 * linear(px, 0.0..{(Chance(0.5) ? "1.0" : "0.5")})");
                decl.AppendLine("  }");
            }

            var stmts = new List<string>();
            var pool = new List<string> { "c = c + m.pn", "v = c", "f = m.px > m.pn", "f = v >= 1", "if m.px > 1 { c = c + 1 }", "if m.pn >= m.px { f = !f }" };
            if (!large) pool.AddRange(["v = v + m.pn", "v = m.px", "v = m.px + 1", "if min(m.px, m.pn) < 1 { v = v + 1 }"]);
            if (large)
            {
                features |= FuzzFeature.LargeFloat;
                pool.AddRange(["if m.px > 1999999.5 { f = true }", "if m.px >= 2000000 { c = c + 1 }"]);
            }
            if (strOps)
            {
                features |= FuzzFeature.StrOps;
                pool.AddRange(["t = m.pk", "if is_empty(t) { t = \"z\" }", "if len(m.pk) > 1 { c = c + 1 }", "if non_empty(m.pk) && m.pk != \"ab\" { f = !f }", "f = size(t) == 2"]);
            }
            if (tunable)
            {
                pool.Add("let d = decide PTier(m.pn, m.px)\n      if d == \"Hi\" { f = true }");
                pool.Add("let d2 = decide PTier(c, v)\n      if d2 == \"Lo\" { c = c + 1 }");
            }
            if (utility) pool.AddRange(["let s = decide PScore(m.pn, m.px)\n      u = s", "let s2 = decide PScore(m.pn, v)\n      if s2 > 1 { f = true }"]);
            if (q) pool.AddRange(["emit PNext(m.pk, m.pn) -> Q", "emit PNext(\"q\", c) -> Q"]);
            if (reentrant) pool.Add("tags += m.pk");
            int count = r.Next(2, 5);
            for (int i = 0; i < count && pool.Count > 0; i++)
            {
                int pick = r.Next(pool.Count);
                stmts.Add(pool[pick]);
                pool.RemoveAt(pick);
            }
            if (reentrant)
                stmts.Insert(r.Next(stmts.Count + 1), Chance(0.5) ? "let rr = call Look.get(m.pk)\n      c = c + rr" : "call Look.get(m.pk)");
            if (irreversible)
            {
                // Spend staged in the outbox, then a guard that may block the turn.
                int at = r.Next(stmts.Count + 1);
                stmts.Insert(at, "call Pay.pay(m.pk)");
                stmts.Insert(at + 1, Chance(0.5) ? "require m.px <= 1" : "require !is_empty(m.pk)");
            }
            else if (Chance(0.4))
            {
                stmts.Insert(r.Next(stmts.Count + 1), Chance(0.5) ? "require m.px <= 1" : "require len(m.pk) != 1");
            }

            var actors = new StringBuilder();
            actors.AppendLine($"  {(reentrant ? "reentrant " : "")}actor P keyed_by(pk: Str) {{");
            actors.AppendLine($"    state {{ c: Int = 0 v: Float = {(Chance(0.5) ? "0" : "0.5")} u: Float = 0 t: Str = \"\" f: Bool = false{(reentrant ? " tags: Set<Str> = {} marked: Bool = false" : "")} }}");
            actors.AppendLine("    on m: PIn from WP {");
            foreach (var s in stmts) actors.AppendLine($"      {s}");
            actors.AppendLine("    }");
            if (reentrant)
                actors.AppendLine("    on z: PMark from WP {\n      tags += \"m\"\n      marked = true\n    }");
            actors.AppendLine("  }");
            if (q)
                actors.AppendLine("  actor Q keyed_by(pk: Str) {\n    state { got: Int = 0 }\n    on p: PNext from P { got = got + 1 }\n  }");

            var bounds = new List<string>
            {
                $"pk: {{{(Chance(0.7) ? "\"ab\"" : "\"\", \"ab\"")}}}",
                $"pn: {{{(Chance(0.4) ? "0, 2" : "1")}}}",
                $"px: {{{(large ? "0.5, 2000000.0" : Chance(0.4) ? "0.5, 2.0" : "1.25")}}}",
            };
            if (reentrant) bounds.Add("get: {0, 1}");
            if (!autoDomains) bounds.Add("AutoDomains: {false}");

            var verify = new StringBuilder();
            verify.AppendLine("    world_emit WP : PIn -> P");
            if (reentrant) verify.AppendLine("    world_emit WP : PMark -> P");
            var invariants = new List<string> { "p.f implies p.c >= 1", "p.v <= 2", "!(p.u > 1.25)", "len(p.t) <= 1", "p.c <= 1 || p.f" };
            if (reentrant) invariants.Add("p.marked implies \"m\" in p.tags");
            verify.AppendLine($"    invariant PInv: always forall p in P: {invariants[r.Next(invariants.Count)]}");
            if (q && Chance(0.5)) verify.AppendLine("    invariant QOnce: always forall q in Q: q.got <= 1");
            if (irreversible && Chance(0.6)) verify.AppendLine("    invariant PSpend: always correlation_cost <= 0.50");
            if (Chance(0.25)) verify.AppendLine("    temporal PLive: eventually forall p in P: p.f || p.c >= 1");
            return new ParityBlock(decl.ToString(), actors.ToString(), bounds, verify.ToString(), features);
        }
    }

    /// <summary>
    /// Values whose representation is easy to get wrong: Float regions narrower than a micro-unit (TLA+ must refuse
    /// them rather than round), string literals equal to the domains' placeholder names, an Int emitted into a Float
    /// field (delivered as a double), and an Int bound beyond int32 (rejected at the runtime boundary). Actor T keyed by
    /// `tk` sets `hit` (checked by `TNoHit`); most conditions are reachable, the rest add an unsatisfiable conjunct.
    /// </summary>
    public sealed record TypeProbe(string Declarations, string Actors, string Bounds, string VerifyLines, FuzzFeature Feature)
    {
        /// <summary>Features whose values TLA+ cannot represent exactly, so TLC may refuse the spec.</summary>
        public const FuzzFeature TlaUnrepresentable = FuzzFeature.WideInt | FuzzFeature.FloatRounding;

        public static TypeProbe? Generate(Random r)
        {
            if (r.NextDouble() >= 0.3) return null;
            string Pick(params string[] xs) => xs[r.Next(xs.Length)];
            bool reachable = r.NextDouble() < 0.75;
            string If(string cond, string unsat) => $"if {(reachable ? cond : $"{cond} && {unsat}")} {{ hit = true }}";
            switch (r.Next(10))
            {
                case 0 or 1 or 2:
                {
                    var bounds = Pick("0.0|0.0000001", "0.0000000001|0.0000000002", "1.0|1.0000001", "0.25|0.2500004").Split('|');
                    return Build(FuzzFeature.SubMilliGap, "tx: Float", If($"m.tx > {bounds[0]} && m.tx < {bounds[1]}", $"m.tx <= {bounds[0]}"));
                }
                case 3 or 4 or 5:
                    return r.NextDouble() < 0.5
                        ? Build(FuzzFeature.PlaceholderLiteral, "ts: Str", If(Pick("m.ts != \"ts_val\"", "m.ts != \"ts_val\" && m.ts != \"ts_val_2\""), "m.ts != m.ts"))
                        : Build(FuzzFeature.PlaceholderLiteral, "ts: Str, tu: Str", If("m.ts != m.tu && m.ts != \"str_a\" && m.ts != \"str_b\"", "m.ts != m.ts"));
                case 6 or 7 or 8:
                {
                    // An Int literal emitted into a Float field arrives as a double, so k + k never overflows int32.
                    long k = long.Parse(Pick("3", "1500", "2000000000"), System.Globalization.CultureInfo.InvariantCulture);
                    var threshold = reachable ? $"{k}.5" : $"{2 * k}.5";
                    var receiver = $"  actor TFlt keyed_by(tk: Id) {{\n    state {{ hitf: Bool = false }}\n    on f: TF from T {{ if f.fx + f.fx > {threshold} {{ hitf = true }} }}\n  }}\n";
                    return Build(FuzzFeature.IntIntoFloat, "tn: Int", $"if m.tn > 0 {{ emit TF(m.tk, {k}) -> TFlt }}",
                        extraMsg: "  msg TF(tk: Id, fx: Float)\n", extraActor: receiver,
                        extraVerify: "    invariant TNoHitF: always forall t in TFlt: !t.hitf\n");
                }
                default:
                    // A bound beyond int32: the runtime rejects such an input, so the checker reports PAYLOAD_TYPE.
                    return Build(FuzzFeature.WideInt, "tw: Int", If("m.tw != 0", "m.tw != m.tw"), bounds: $"tw: {{{Pick("3000000000", "-2147483649")}}}");
            }
        }

        private static TypeProbe Build(FuzzFeature feature, string fields, string body, string bounds = "", string extraMsg = "", string extraActor = "", string extraVerify = "")
        {
            var decl = $"  msg TQ(tk: Id, {fields})\n{extraMsg}";
            var actors = $"  actor T keyed_by(tk: Id) {{\n    state {{ hit: Bool = false }}\n    on m: TQ from WT {{\n      {body}\n    }}\n  }}\n{extraActor}";
            var verify = $"    world_emit WT : TQ -> T\n    invariant TNoHit: always forall t in T: !t.hit\n{extraVerify}";
            return new TypeProbe(decl, actors, bounds, verify, feature);
        }
    }

    /// <summary>
    /// Probes for TLA+ numeric fidelity and `table(unique)` hit policy: large/wide Floats (per-spec scaling &amp; pair
    /// encoding), IEEE double rounding boundaries (`0.1 + 0.2 > 0.3` vs safe non-boundary/dyadic comparisons), and
    /// `table(unique)` overlap, incompleteness, and valid disjoint tables.
    /// </summary>
    public sealed record NumericProbe(string Declarations, string Actors, string Bounds, string VerifyLines, FuzzFeature Feature, string? ExpectedError = null)
    {
        public static NumericProbe? Generate(Random r)
        {
            if (r.NextDouble() >= 0.35) return null;
            bool reachable = r.NextDouble() < 0.7;
            switch (r.Next(3))
            {
                case 0:
                {
                    var (val, hitThresh, missThresh) = r.Next(3) switch
                    {
                        0 => ("5000000.25", "5000000.0", "5000000.5"),
                        1 => ("100000000.001", "100000000.0", "100000000.002"),
                        _ => ("2000000000.5", "2000000000.0", "2000000001.0")
                    };
                    var thresh = reachable ? hitThresh : missThresh;
                    return Build(FuzzFeature.FloatRange, "nx: Float", $"if m.nx > {thresh} {{ hit = true }}", bounds: $"nx: {{{val}}}");
                }
                case 1:
                {
                    return r.Next(3) switch
                    {
                        0 => Build(FuzzFeature.FloatRounding, "nx: Float", "if m.nx + 0.2 > 0.3 { hit = true }", bounds: "nx: {0.1}"),
                        1 => Build(FuzzFeature.FloatRounding, "nx: Float", reachable ? "if m.nx + 0.2 > 0.25 { hit = true }" : "if m.nx + 0.2 > 0.35 { hit = true }", bounds: "nx: {0.1}"),
                        _ => Build(FuzzFeature.FloatRounding, "nx: Float", reachable ? "if m.nx + 0.25 <= 0.75 { hit = true }" : "if m.nx + 0.25 > 0.75 { hit = true }", bounds: "nx: {0.5}")
                    };
                }
                default:
                {
                    var (rows, body, bnd, error) = r.Next(3) switch
                    {
                        0 => ("when x >= 0 => \"A\"\n    when x <= 2 => \"B\"", "let r = decide ND(m.nu)\n      if r == \"Z\" { hit = true }", "nu: {1}", "AORG011"),
                        1 => ("when x > 5 => \"A\"", "let r = decide ND(m.nu)\n      if r == \"A\" { hit = true }", "nu: {1}", "AORG010"),
                        _ => ("when x < 2 => \"A\"\n    when x >= 2 => \"B\"", reachable ? "let r = decide ND(m.nu)\n      if r == \"B\" { hit = true }" : "let r = decide ND(m.nu)\n      if r == \"Z\" { hit = true }", "nu: {1, 2}", null)
                    };
                    var extraDecl = $"  decision ND(x: Int) -> Str by table(unique) {{\n    {rows}\n  }}\n";
                    return Build(FuzzFeature.UniqueDecision, "nu: Int", body, bounds: bnd, extraDecl: extraDecl) with { ExpectedError = error };
                }
            }
        }

        private static NumericProbe Build(FuzzFeature feature, string fields, string body, string bounds = "", string extraDecl = "")
        {
            var decl = $"  msg NQ(nk: Id, {fields})\n{extraDecl}";
            var actors = $"  actor N keyed_by(nk: Id) {{\n    state {{ hit: Bool = false }}\n    on m: NQ from WN {{\n      {body}\n    }}\n  }}\n";
            var verify = "    world_emit WN : NQ -> N\n    invariant NNoHit: always forall n in N: !n.hit\n";
            return new NumericProbe(decl, actors, bounds, verify, feature);
        }
    }
    private static void AddInbound(Actor a, string msg, string sender)
    {
        if (!a.Inbound.TryGetValue(msg, out var senders))
            a.Inbound[msg] = senders = new SortedSet<string>(StringComparer.Ordinal);
        senders.Add(sender);
    }

    private static void GenerateActor(Ctx ctx, int index)
    {
        var a = ctx.Actors[index];
        var b = a.Body;
        b.AppendLine($"  {(a.Reentrant ? "reentrant " : "")}actor {a.Name}{(a.Keyed ? " keyed_by(id: Id)" : "")} {{");
        var state = new List<string> { "c: Int = 0", "f: Bool = false" };
        if (a.HasG) state.Add("g: Bool = false");
        if (a.HasTags) state.Add("tags: Set<Str> = {}");
        if (a.ExtraState is not null) state.Add(a.ExtraState);
        b.AppendLine($"    state {{ {string.Join(" ", state)} }}");

        bool approval = ctx.Role is not null && a.Keyed && ctx.Chance(0.45);
        string? tick = ctx.Chance(0.25) ? (ctx.Chance(0.5) ? "timer" : "reminder") : null;
        bool approvalRequested = false, tickScheduled = false;

        // Snapshot: emits generated below only target later actors, never this one.
        foreach (var (msgName, senders) in a.Inbound.ToList())
        {
            if (a.Unhandled.Contains(msgName)) continue;
            var msg = ctx.Msgs.First(m => m.Name == msgName);
            var from = senders.Where(s => !a.AclMissing.Contains($"{msgName}:{s}")).ToList();
            if (from.Count == 0) continue;
            b.AppendLine($"    on m: {msgName} from {string.Join(" | ", from)} {{");
            var stmts = new List<string>();
            if (ctx.Chance(0.15))
            {
                ctx.Features |= FuzzFeature.Stash;
                stmts.Add($"stash_until {Cond(ctx, a, null)}");
            }
            if (ctx.Chance(0.4)) stmts.Add($"require {Cond(ctx, a, msg)}");
            if (a.CallsTool && ctx.ExtChance(0.7))
            {
                // A pre-commit effect: a reentrant actor may interleave other turns while it waits on it.
                stmts.Add("let r = call T.probe(c)");
                stmts.Add(ctx.ExtChance(0.5) ? "if r > 0 { c = c + 1 } else { f = true }" : "c = c + r");
            }
            stmts.AddRange(Block(ctx, index, msg, depth: 0));
            if (approval && !approvalRequested && ctx.Chance(0.7))
            {
                approvalRequested = true;
                ctx.Features |= FuzzFeature.Approval;
                stmts.Add($"assign Approve(id) -> {{{ctx.Role}}} on_hash {(ctx.Chance(0.5) ? "id" : "\"H1\"")}");
            }
            if (tick is not null && !tickScheduled && ctx.Chance(0.7))
            {
                tickScheduled = true;
                ctx.Features |= tick == "timer" ? FuzzFeature.Timer : FuzzFeature.Reminder;
                bool repeating = ctx.ExtChance(0.3);
                if (repeating) ctx.Features |= FuzzFeature.RepeatingTick;
                stmts.Add($"schedule_{tick} t after 10s{(repeating ? " every 10s" : "")}");
            }
            else if (tickScheduled && ctx.ExtChance(0.4))
            {
                ctx.Features |= FuzzFeature.CancelTick;
                stmts.Add($"cancel_{tick} t");
            }
            foreach (var s in stmts) b.AppendLine($"      {s}");
            b.AppendLine("    }");
        }
        if (approvalRequested)
        {
            b.AppendLine($"    on sig: Approve from {ctx.Role} {{");
            if (ctx.Chance(0.3)) b.AppendLine($"      require {Cond(ctx, a, null)}");
            foreach (var s in Block(ctx, index, null, depth: 1)) b.AppendLine($"      {s}");
            b.AppendLine("    }");
        }
        if (tickScheduled)
        {
            b.AppendLine($"    on {tick} t {{");
            foreach (var s in Block(ctx, index, null, depth: 1)) b.AppendLine($"      {s}");
            b.AppendLine("    }");
        }
        if (a.ExtraHandler is not null) b.Append(a.ExtraHandler);
        b.AppendLine("  }");
    }

    private static List<string> Block(Ctx ctx, int actorIndex, Msg? msg, int depth)
    {
        var a = ctx.Actors[actorIndex];
        var stmts = new List<string>();
        int count = ctx.Rng.Next(1, depth == 0 ? 4 : 3);
        for (int i = 0; i < count; i++)
        {
            int roll = ctx.Rng.Next(100);
            if (roll < 40) stmts.Add(Assignment(ctx, a, msg));
            else if (roll < 55 && depth < 2)
            {
                var then = Block(ctx, actorIndex, msg, depth + 1);
                var line = $"if {Cond(ctx, a, msg)} {{ {string.Join(" ", then)} }}";
                if (ctx.Chance(0.5))
                    line += $" else {{ {string.Join(" ", Block(ctx, actorIndex, msg, depth + 1))} }}";
                stmts.Add(line);
            }
            else if (roll < 63 && ctx.Role is not null && a.Keyed)
            {
                ctx.Features |= FuzzFeature.Escalate;
                stmts.Add($"escalate {ctx.Role} reason \"fuzz\"");
            }
            else
            {
                var emit = Emit(ctx, actorIndex, msg);
                if (emit is null) stmts.Add(Assignment(ctx, a, msg));
                else
                {
                    stmts.Add(emit);
                    if (ctx.Chance(0.15))
                    {
                        ctx.Features |= FuzzFeature.DuplicateEmit;
                        stmts.Add(emit);
                    }
                }
            }
        }
        return stmts;
    }

    private static string Assignment(Ctx ctx, Actor a, Msg? msg)
    {
        var options = new List<string> { "c = c + 1", "f = true", "f = !f", "c = 0", "f = c > 0" };
        if (a.HasG) options.AddRange(["g = true", "g = !f"]);
        if (a.HasTags) options.AddRange(["tags += \"a\"", "tags += \"b\""]);
        if (msg is { HasN: true }) options.Add("c = m.n");
        if (msg is { HasB: true }) options.Add(a.HasG ? "g = m.b" : "f = m.b");
        return ctx.Pick(options);
    }

    private static string? Emit(Ctx ctx, int actorIndex, Msg? inbound)
    {
        var a = ctx.Actors[actorIndex];
        // A singleton actor's timer/approval handler has no correlation id in scope to emit with.
        string? idExpr = inbound is not null ? "m.id" : a.Keyed ? "id" : null;
        if (idExpr is null) return null;

        var targets = new List<string>();
        for (int k = actorIndex + 1; k < ctx.Actors.Count; k++) targets.Add(ctx.Actors[k].Name);
        targets.Add("External");
        if (ctx.AgentName is not null) targets.Add(ctx.AgentName);
        var target = ctx.Pick(targets);
        var msg = target == ctx.AgentName ? ctx.AgentReceives! : ctx.Pick(ctx.Msgs);

        if (target == "External") ctx.Features |= FuzzFeature.ExternalEmit;
        else if (target != ctx.AgentName)
        {
            var dst = ctx.Actors.First(x => x.Name == target);
            bool firstSend = !dst.Inbound.ContainsKey(msg.Name);
            AddInbound(dst, msg.Name, a.Name);
            if (firstSend && ctx.Chance(0.12))
            {
                dst.Unhandled.Add(msg.Name);
                ctx.Features |= FuzzFeature.UnhandledMessage;
            }
            else if (!dst.Unhandled.Contains(msg.Name) && ctx.Chance(0.06))
            {
                dst.AclMissing.Add($"{msg.Name}:{a.Name}");
                ctx.Features |= FuzzFeature.AclMiss;
            }
        }

        var args = new List<string> { idExpr };
        if (msg.HasN)
        {
            var opts = new List<string> { "0", "1", "2", "c" };
            if (inbound is { HasN: true }) opts.Add("m.n");
            args.Add(ctx.Pick(opts));
        }
        if (msg.HasB)
        {
            var opts = new List<string> { "true", "false", "f" };
            if (inbound is { HasB: true }) opts.Add("m.b");
            args.Add(ctx.Pick(opts));
        }
        return $"emit {msg.Name}({string.Join(", ", args)}) -> {target}";
    }

    private static string Cond(Ctx ctx, Actor a, Msg? msg)
    {
        var atoms = new List<string> { "f", "!f", "c < 1", "c < 2", "c == 0", "c >= 1" };
        if (a.HasG) atoms.AddRange(["g", "!g"]);
        if (a.HasTags) atoms.AddRange(["\"a\" in tags", "!(\"b\" in tags)"]);
        if (msg is { HasN: true }) atoms.AddRange(["m.n > 0", "m.n <= 1", "m.n == c"]);
        if (msg is { HasB: true }) atoms.AddRange(["m.b", "!m.b"]);
        var first = ctx.Pick(atoms);
        if (!ctx.Chance(0.3)) return first;
        return $"{first} {(ctx.Chance(0.5) ? "&&" : "||")} {ctx.Pick(atoms)}";
    }

    private static string InvariantPredicate(Ctx ctx, Actor a)
    {
        var options = new List<string>
        {
            $"x.c <= {ctx.Rng.Next(0, 3)}",
            "x.f implies x.c >= 1",
            "x.c >= 2 implies x.f",
            "!x.f || x.c <= 1",
            "x.f implies !x.escalated",
        };
        if (a.HasG) options.AddRange(["!(x.f && x.g)", "x.g implies x.f"]);
        if (a.HasTags) options.AddRange(["\"a\" in x.tags implies x.f", "!(\"a\" in x.tags && \"b\" in x.tags)"]);
        return ctx.Pick(options);
    }

    private static string LivenessPredicate(Ctx ctx, Actor a)
    {
        var options = new List<string> { "x.f || x.escalated", "x.c >= 1 || x.escalated", "x.f", "!x.f" };
        if (a.HasG) options.Add("x.g || x.f");
        if (a.HasTags) options.Add("\"a\" in x.tags || x.escalated");
        return ctx.Pick(options);
    }

    private sealed record Probe(string Decls, string State, string Handler, string Bounds, FuzzFeature Feature);

    /// <summary>
    /// Value-domain probe: a dedicated world input `MD` handled by A0 whose condition sets `hit` (checked by `NoHit`),
    /// built from constructs whose domains are easy to get wrong (two-variable offsets, lengths, `abs`, judge thresholds
    /// through state, tight extern `ensures`, Bool/enum/Hash bounds). Most conditions are reachable, so a checker that
    /// passes them is caught by the random-execution oracle; the rest add an unsatisfiable conjunct and must pass.
    /// Draws from its own stream, so specs without a probe are unchanged.
    /// </summary>
    private static Probe? DomainProbe(int seed)
    {
        // Mixed so consecutive seeds don't get correlated first draws.
        var d = new Random(unchecked((int)((uint)seed * 2654435761u ^ 0x5bd1e995u)));
        if (d.NextDouble() >= 0.4) return null;
        string Pick(params string[] xs) => xs[d.Next(xs.Length)];
        int k = d.Next(2, 7);
        bool reachable = d.NextDouble() < 0.75;
        string fields, cond, unsat, decls = "", state = "hit: Bool = false", bounds = "", pre = "";
        FuzzFeature feature;
        switch (d.Next(6))
        {
            case 0:
                feature = FuzzFeature.OffsetCompare;
                fields = "dn: Int, dx: Int";
                cond = Pick($"m.dn > m.dx + {k}", $"m.dx <= m.dn - {k}", $"m.dn > {k} - m.dx", $"m.dn - {k} >= m.dx");
                unsat = "m.dn != m.dn";
                break;
            case 1:
            {
                feature = FuzzFeature.LengthCompare;
                fields = "ds: Str";
                var len = Pick(k.ToString(System.Globalization.CultureInfo.InvariantCulture), "280");
                cond = Pick($"size(m.ds) > {len}", $"len(m.ds) == {len}", $"count(m.ds) >= {len}");
                unsat = "size(m.ds) < 0";
                break;
            }
            case 2:
                feature = FuzzFeature.AbsCompare;
                fields = "dn: Int";
                cond = Pick($"abs(m.dn) > {k} && m.dn < 0", $"abs(m.dn - 2) == {k + 2} && m.dn < 0", $"abs(m.dn) + 1 > {k} && m.dn < 0");
                unsat = "m.dn != m.dn";
                break;
            case 3:
                feature = FuzzFeature.JudgeThreshold;
                fields = "";
                decls = "  judge JD(body: Str) { model: decision_tier(\"j\") questions { risk: noul(\"r\") } }\n";
                state += $" lim: Float = {Pick("0.9", "0.98", "0.985", "0.99")}";
                pre = "let j = judge JD(\"doc\") ";
                cond = "j.risk > lim";
                unsat = "j.risk > 1.0";
                break;
            case 4:
                feature = FuzzFeature.ExternEnsures;
                fields = "dn: Int";
                decls = $"  extern fn bump(v: Int) -> Int ensures {Pick("result > v", "result >= v + 2")}\n";
                pre = "let r = extern bump(m.dn) ";
                cond = Pick($"m.dn > {k}", $"m.dn == {k} && r < {k + 4}");
                unsat = "r <= m.dn";
                break;
            default:
                feature = FuzzFeature.TypedBounds;
                if (d.NextDouble() < 0.5)
                {
                    decls = "  enum Tier { Lo, Hi }\n";
                    fields = "dt: Tier, db: Bool";
                    bounds = "dt: {Lo} db: {false}";
                    cond = "m.dt == Hi && m.db";
                    unsat = "!m.db";
                }
                else
                {
                    fields = "dh: Hash";
                    bounds = "dh: {\"H1\"}";
                    cond = "m.dh == \"H2\"";
                    unsat = "m.dh != m.dh";
                }
                break;
        }
        decls = $"  msg MD(id: Id{(fields.Length > 0 ? ", " + fields : "")})\n" + decls;
        var guard = reachable ? cond : $"{cond} && {unsat}";
        var handler = $"    on m: MD from EnvD {{\n      {pre}if {guard} {{ hit = true }}\n    }}\n";
        return new Probe(decls, state, handler, bounds, feature);
    }
}
