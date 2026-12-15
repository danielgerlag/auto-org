using System.Text;

namespace AutoOrg.Tests.Fuzz;

/// <summary>Which optional language features a generated spec uses (for reporting coverage of a fuzz run).</summary>
[Flags]
public enum FuzzFeature
{
    None = 0,
    Agent = 1 << 0,
    Approval = 1 << 1,
    Timer = 1 << 2,
    Reminder = 1 << 3,
    Stash = 1 << 4,
    Temporal = 1 << 5,
    Singleton = 1 << 6,
    DuplicateEmit = 1 << 7,
    ExternalEmit = 1 << 8,
    UnhandledMessage = 1 << 9,
    AclMiss = 1 << 10,
    SetState = 1 << 11,
    TwoKeys = 1 << 12,
    Escalate = 1 << 13,
    Reentrant = 1 << 14,
    ToolCall = 1 << 15,
    RepeatingTick = 1 << 16,
    CancelTick = 1 << 17,
    GlobalInvariant = 1 << 18,
    OffsetCompare = 1 << 19,
    LengthCompare = 1 << 20,
    AbsCompare = 1 << 21,
    JudgeThreshold = 1 << 22,
    ExternEnsures = 1 << 23,
    TypedBounds = 1 << 24,
}

public sealed record FuzzSpec(int Seed, string Source, FuzzFeature Features);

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
            sb.AppendLine($"  role {ctx.Role} {{ sla: 1h on_timeout -> default_reject }}");
        if (probe is not null) sb.Append(probe.Decls);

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
        sb.AppendLine($"    bounds {{ {string.Join(" ", bounds)} }}");
        foreach (var w in worldEmits) sb.AppendLine($"    {w}");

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
        return new FuzzSpec(seed, sb.ToString(), ctx.Features);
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
                stmts.Add($"request_approval {{{ctx.Role}}} on_hash {(ctx.Chance(0.5) ? "id" : "\"H1\"")}");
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
            b.AppendLine($"    on sig: ApprovalGranted from {ctx.Role} {{");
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
