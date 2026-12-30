using System.Globalization;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Tests.Fuzz;

// ======================================================================================================
// Spec model (structural, so failures can be shrunk)
// ======================================================================================================

internal abstract record FStmt;
internal sealed record FSimple(string Text) : FStmt;
internal sealed record FIf(string Cond, IReadOnlyList<FStmt> Then, IReadOnlyList<FStmt> Else) : FStmt;

/// <summary>A message, timer (`Kind == "timer"`), or reminder (`Kind == "reminder"`) handler.</summary>
internal sealed record FHandler(string Kind, string Param, string Msg, string From, bool Reentrant, IReadOnlyList<FStmt> Body);

internal sealed record FActor(
    string Name,
    bool Keyed,
    bool Reentrant,
    string StateBlock,
    IReadOnlyList<FHandler> Handlers);

internal sealed record FAgent(
    string Name,
    IReadOnlyList<string> Receives,
    IReadOnlyList<(string Msg, IReadOnlyList<string> Targets)> Emits);

internal sealed record FContract(string Kind, string Name, string Msg, string QuantVar, string Expr);

internal sealed record FDomain(
    string Name,
    IReadOnlyList<string> Actors,
    IReadOnlyList<string> Agents,
    IReadOnlyList<string> Imports,
    IReadOnlyList<string> Exports,
    IReadOnlyList<FContract> Contracts);

internal sealed record FInvariant(string VerifyName, string Name, string Actor, string QuantVar, string Expr);

internal sealed record FEffect(
    string VerifyName,
    string Name,
    string Tool,
    string Op,
    string Actor,
    string? Predicate,
    string? KeyArgument);

internal sealed record FSpec(
    int Seed,
    string Decls,
    IReadOnlyList<FActor> Actors,
    IReadOnlyList<FAgent> Agents,
    IReadOnlyList<FDomain> Domains,
    IReadOnlyList<FInvariant> Invariants,
    IReadOnlyList<FEffect>? Effects = null)
{
    public IReadOnlyList<FEffect> EffectList => Effects ?? [];

    public string Render()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"org Fuzz{(uint)Seed} version \"1.0.0\"");
        sb.Append(Decls);
        foreach (var ag in Agents)
        {
            sb.Append($"  agent {ag.Name} {{ ");
            if (ag.Receives.Count > 0) sb.Append($"receives {string.Join(", ", ag.Receives)} ");
            if (ag.Emits.Count > 0) sb.Append($"emits {string.Join(", ", ag.Emits.Select(e => $"{e.Msg} -> {string.Join(" | ", e.Targets)}"))} ");
            sb.AppendLine("}");
        }
        foreach (var actor in Actors)
        {
            var keyPart = actor.Keyed ? "[id: Id]" : "";
            sb.AppendLine($"  {(actor.Reentrant ? "reentrant " : "")}actor {actor.Name}{keyPart} {{");
            sb.AppendLine("    memory Stores");
            sb.AppendLine($"    state {{ {actor.StateBlock} }}");
            foreach (var h in actor.Handlers)
            {
                var re = h.Reentrant ? "reentrant " : "";
                if (h.Kind is "timer" or "reminder")
                    sb.AppendLine($"    {re}on {h.Kind} {h.Msg} {{");
                else
                    sb.AppendLine($"    {re}on {h.Param}: {h.Msg} from {h.From} {{");
                RenderBody(sb, h.Body, 6);
                sb.AppendLine("    }");
            }
            sb.AppendLine("  }");
        }
        foreach (var d in Domains)
        {
            sb.Append($"  domain {d.Name} {{");
            if (d.Actors.Count > 0) sb.Append($" actors: [{string.Join(", ", d.Actors)}]");
            if (d.Agents.Count > 0) sb.Append($" agents: [{string.Join(", ", d.Agents)}]");
            if (d.Imports.Count > 0) sb.Append($" imports: [{string.Join(", ", d.Imports)}]");
            if (d.Exports.Count > 0) sb.Append($" exports: [{string.Join(", ", d.Exports)}]");
            foreach (var c in d.Contracts)
                sb.Append($" {c.Kind} {c.Name}: forall {c.QuantVar} in {c.Msg}: {c.Expr}");
            sb.AppendLine(" }");
        }
        var verifyNames = Invariants.Select(i => i.VerifyName)
            .Concat(EffectList.Select(e => e.VerifyName))
            .Distinct(StringComparer.Ordinal);
        foreach (var vName in verifyNames)
        {
            sb.AppendLine($"  verify {vName} {{");
            foreach (var inv in Invariants.Where(i => i.VerifyName == vName))
                sb.AppendLine($"    invariant {inv.Name}: forall {inv.QuantVar} in {inv.Actor}: {inv.Expr}");
            foreach (var grp in EffectList.Where(e => e.VerifyName == vName).GroupBy(e => (e.Tool, e.Op, e.Actor)))
            {
                sb.AppendLine($"    effect {grp.Key.Tool}.{grp.Key.Op} from {grp.Key.Actor} {{");
                foreach (var ef in grp)
                {
                    if (ef.KeyArgument is not null)
                        sb.AppendLine($"      at_most_once {ef.Name} by {ef.KeyArgument}");
                    else
                        sb.AppendLine($"      invariant {ef.Name}: {ef.Predicate}");
                }
                sb.AppendLine("    }");
            }
            sb.AppendLine("  }");
        }
        return sb.ToString();
    }

    private static void RenderBody(StringBuilder sb, IReadOnlyList<FStmt> body, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var s in body)
        {
            switch (s)
            {
                case FSimple fs: sb.Append(pad).AppendLine(fs.Text); break;
                case FIf fi:
                    sb.Append(pad).AppendLine($"if {fi.Cond} {{");
                    RenderBody(sb, fi.Then, indent + 2);
                    sb.Append(pad).AppendLine("} else {");
                    RenderBody(sb, fi.Else, indent + 2);
                    sb.Append(pad).AppendLine("}");
                    break;
            }
        }
    }
}

// ======================================================================================================
// Random generator
// ======================================================================================================

internal sealed class FuzzGenerator(int seed)
{
    private readonly Random _r = new(seed);
    private int _locals;

    private static readonly string[] IntLits =
        ["0", "1", "2", "3", "5", "10", "50", "51", "100", "1000", "2147483647", "2147483646", "-1", "-50", "-2147483647", "(0 - 2147483647 - 1)"];
    private static readonly string[] FloatLits =
    [
        "0.0", "0.5", "1.0", "1.5", "-1.5", "0.65", "100.0", "2147483648.0", "10000000000000000.0", "0.000000001", "-2147483648.0",
        // Near the double range limit: sums overflow to ±∞, which the runtime refuses as a numeric operand.
        AorgExprPrinter.FormatDouble(1e308), AorgExprPrinter.FormatDouble(double.MaxValue), AorgExprPrinter.FormatDouble(-1e308)
    ];
    // Numeric-looking strings parse where a number is expected; the others make numeric evaluation fail.
    private static readonly string[] StrLits = ["\"A\"", "\"B\"", "\"\"", "\"k1\"", "\"Boss\"", "\"2.5\"", "\"-0\"", "\"1e400\""];
    private static readonly string[] Cmp = ["<", "<=", ">", ">=", "==", "!="];
    private static readonly string[] Sizes = ["size", "len", "count"];
    private static readonly string[] Emptiness = ["is_empty", "non_empty", "not_empty"];
    private const string RoleDecls = """
          task Approve(id: Id) {
            prompt "Approve task"
            response { approved: Bool }
            authorizes when approved
          }
          role Boss sla 4h timeout expire
          role Lead sla 1h timeout expire
          memory LogEntries: log Internal
          memory Notes: kv Internal
          group Stores { LogEntries: append Notes: curate }

        """;

    private sealed class Scope
    {
        public List<string> Ints = [], Floats = [], Bools = [], Strs = [], Sets = [], Lvls = [];
        public string? Long;
        public Scope Clone() => new() { Ints = [.. Ints], Floats = [.. Floats], Bools = [.. Bools], Strs = [.. Strs], Sets = [.. Sets], Lvls = [.. Lvls], Long = Long };
    }

    private sealed class GenCtx
    {
        public required string ActorName { get; init; }
        public required bool Keyed { get; init; }
        public required IReadOnlyList<string> PeerActors { get; init; }
        public string? AgentName { get; init; }
        public string? EffectTool { get; init; }
        public bool HasTimer { get; init; }
        public bool HasReminder { get; init; }
        public bool EmitsOut { get; set; }
        public bool EmitsBridge { get; set; }
        public bool EmitsBack { get; set; }
        public bool CalledEffect { get; set; }
    }

    private bool P(double p) => _r.NextDouble() < p;
    private T Pick<T>(IReadOnlyList<T> l) => l[_r.Next(l.Count)];

    private string Int(Scope s, int d)
    {
        if (d <= 0 || P(0.35))
        {
            if (s.Sets.Count > 0 && P(0.10)) return $"{Pick(Sizes)}({Pick(s.Sets)})";
            if (s.Strs.Count > 0 && P(0.10)) return $"{Pick(Sizes)}({Str(s)})";
            return s.Ints.Count > 0 && P(0.6) ? Pick(s.Ints) : Pick(IntLits);
        }
        string a() => Int(s, d - 1);
        return _r.Next(6) switch
        {
            0 => $"({a()} + {a()})",
            1 => $"({a()} - {a()})",
            2 => $"min({a()}, {a()})",
            3 => $"max({a()}, {a()})",
            4 => $"abs({a()})",
            _ => $"(-{a()})"
        };
    }

    private string Float(Scope s, int d)
    {
        if (d <= 0 || P(0.4))
            return s.Floats.Count > 0 && P(0.6) ? Pick(s.Floats) : Pick(FloatLits);
        string a() => Float(s, d - 1);
        if (P(0.06)) return $"max({Str(s)}, {a()})"; // a string as a number: parses, or fails to evaluate
        if (P(0.03)) return $"min({(s.Bools.Count > 0 ? Pick(s.Bools) : "true")}, {a()})"; // a bool is never a number
        return _r.Next(6) switch
        {
            0 => $"({a()} + {a()})",
            1 => $"({a()} - {a()})",
            2 => $"({Int(s, d - 1)} + {a()})",
            3 => $"min({a()}, {Int(s, d - 1)})",
            4 => $"abs({a()})",
            _ => $"(-{a()})"
        };
    }

    private string Str(Scope s) => s.Strs.Count > 0 && P(0.6) ? Pick(s.Strs) : Pick(StrLits);

    private string EffectHashExpr(Scope s, string opName)
    {
        return _r.Next(4) switch
        {
            0 => $"effect_hash(\"{opName}\")",
            1 => $"effect_hash(\"{opName}\", {Str(s)})",
            2 => $"effect_hash(\"{opName}\", {Str(s)}, {Int(s, 1)})",
            _ => $"effect_hash(\"{opName}\", {Str(s)}, {Int(s, 1)}, {Bool(s, 0)})"
        };
    }

    // Values of `enum Lvl`: variants, enum state and message fields. Payloads may still carry any string.
    private static readonly string[] LvlLits = ["Low", "Mid", "High"];
    private string Lvl(Scope s) => s.Lvls.Count > 0 && P(0.6) ? Pick(s.Lvls) : Pick(LvlLits);

    private string Bool(Scope s, int d)
    {
        if (d <= 0 || P(0.3))
        {
            switch (_r.Next(9))
            {
                case 0 when s.Bools.Count > 0: return Pick(s.Bools);
                case 1: return $"({Int(s, 1)} {Pick(Cmp)} {Int(s, 1)})";
                case 2: return $"({(P(0.15) ? Str(s) : Float(s, 1))} {Pick(Cmp)} {Float(s, 1)})";
                case 3: return $"({Str(s)} {(P(0.5) ? "==" : "!=")} {Str(s)})";
                case 4 when s.Sets.Count > 0: return $"({Str(s)} in {Pick(s.Sets)})";
                case 5 when s.Sets.Count > 0:
                {
                    var st = Pick(s.Sets);
                    return P(0.45) ? $"{Pick(Emptiness)}({st})"
                        : P(0.5) ? $"({st} subset_of {{{Str(s)}, {Str(s)}}})"
                        : $"({{{Str(s)}}} subset_of {st})";
                }
                case 6: return P(0.5) ? "true" : "false";
                case 7 when s.Strs.Count > 0: return $"{Pick(Emptiness)}({Str(s)})";
                case 8 when s.Lvls.Count > 0 && P(0.6): return $"({Pick(s.Lvls)} {(P(0.5) ? "==" : "!=")} {Lvl(s)})";
                default: return $"({Int(s, 1)} {Pick(Cmp)} {Pick(IntLits)})";
            }
        }
        string b() => Bool(s, d - 1);
        return _r.Next(6) switch
        {
            0 => $"({b()} && {b()})",
            1 => $"({b()} || {b()})",
            2 => $"({b()} implies {b()})",
            3 => $"!{b()}",
            4 => $"({Int(s, d)} {Pick(Cmp)} {Float(s, d - 1)})",
            _ => $"({Int(s, d)} {Pick(Cmp)} {Int(s, d)})"
        };
    }

    // Keep a provable family alongside arbitrary programs: every commit exercises set updates, string
    // length and an outbox branch, even when random guards elsewhere would block or roll back the turn.
    public FSpec RoleTurns(string size, string empty)
    {
        const string state = "roles: Set<Role> = {} tags: Set<Str> = {} s: Str = \"\" width: Int = 0 nr: Int = 0 nt: Int = 0 " +
                             "seen: Bool = false blank: Bool = true";
        FStmt[] escalate = [new FSimple("escalate Lead reason \"blank\""), new FSimple("blank = true")];
        FStmt[] curate = [new FSimple("curate Notes(s)"), new FSimple("blank = false")];
        var ifEmpty = empty == "is_empty";
        var handler = new FHandler("message", "g", "Approve", "Boss | Lead", P(0.5),
        [
            new FSimple("roles += g.role"),
            new FSimple("append LogEntries(g.role)"),
            new FSimple("s = g.hash"),
            new FIf($"{empty}(s)", ifEmpty ? escalate : curate, ifEmpty ? curate : escalate),
            new FSimple("tags += s"),
            new FSimple($"width = {size}(s)"),
            new FSimple($"nr = {size}(roles)"),
            new FSimple($"nt = {size}(tags)"),
            new FSimple("seen = true")
        ]);
        return new FSpec(seed, RoleDecls, [new FActor("A", true, false, state, [handler])], [], [],
        [
            new FInvariant("V", "Members", "A", "a",
                $"a.seen implies ((Boss in a.roles || Lead in a.roles) && a.s in a.tags && {(ifEmpty ? "!" : "")}{empty}(a.roles))"),
            new FInvariant("V", "Sizes", "A", "a", "a.width >= 0 && a.nr == size(a.roles) && a.nt == size(a.tags) && a.blank == is_empty(a.s)")
        ]);
    }

    // Keep a randomized provable effect + effect_hash family alongside arbitrary programs so every fuzz run
    // exercises proved effect invariants, at_most_once witnesses, effect_hash expressions, and mixed approved_by specs.
    public FSpec EffectTurns()
    {
        bool reentrant = P(0.25);
        bool withApproval = P(0.45);
        bool withProducer = P(0.35);
        int cap = Pick(new[] { 50, 100, 250 });
        var decls = new StringBuilder();
        decls.AppendLine("  msg PayReq(id: Id, amount: Int, tag: Str, flag: Bool)");
        decls.AppendLine("  msg ForwardPay(id: Id, amount: Int, tag: Str, flag: Bool)");
        decls.AppendLine("  msg Ping(id: Id, delta: Int)");
        decls.Append(RoleDecls);
        decls.AppendLine("  irreversible tool Bank { pay(id: Id, amount: Int, tag: Str, flag: Bool) -> Str }");
        decls.AppendLine("  decision PayHash(k: Id, amt: Int) -> Hash first { amt >= 0 => effect_hash(\"Bank.pay\", k, amt) else => effect_hash(\"Bank.pay\", k, 0) }");
        decls.AppendLine("  extern CalcFee(k: Id, amt: Int) -> Int ensures result >= 0 && result <= amt");
        decls.AppendLine($"  extern HashCheck(k: Id, amt: Int) -> Hash ensures {(P(0.7) ? "result == effect_hash(\"Bank.pay\", k, amt) || result == \"\"" : "result == effect_hash(\"Bank.pay\", k, amt)")}");

        var state = $"paid: Bool = false total: Int = 0 pending: Int = 0 pending_tag: Str = \"\" " +
                    $"digest: Hash = {(P(0.5) ? "effect_hash(\"init\")" : "\"\"")} roles: Set<Role> = {{}}";

        var payBody = new List<FStmt>
        {
            new FSimple("require !paid && pending == 0"),
            new FSimple("require m.amount > 0")
        };
        if (P(0.5))
        {
            payBody.Add(new FSimple("let fee = extern CalcFee(id, m.amount)"));
            payBody.Add(new FSimple("require fee >= 0"));
        }
        var autoBranch = new List<FStmt>
        {
            new FSimple("let h = PayHash(id, m.amount)")
        };
        if (P(0.8))
        {
            // Rely directly on HashCheck's `ensures` postcondition without a duplicate `require`:
            // if the prover's extern-postcondition assumption or the runtime ENSURES_VIOLATION rollback
            // broke, the else branch would commit total = -1 and violate both PaidPositive and MatchesState.
            autoBranch.Add(new FSimple("let eh = extern HashCheck(id, m.amount)"));
            autoBranch.Add(new FIf("eh == \"\"", [new FSimple("digest = h")], [new FSimple("digest = eh")]));
            autoBranch.Add(new FIf("digest == effect_hash(\"Bank.pay\", id, m.amount)",
            [
                new FSimple("total = m.amount"),
                new FSimple("paid = true"),
                new FSimple("call Bank.pay(id, m.amount, m.tag, m.flag)")
            ],
            [
                new FSimple("total = -1"),
                new FSimple("paid = true"),
                new FSimple("call Bank.pay(id, -1, m.tag, m.flag)")
            ]));
        }
        else
        {
            autoBranch.Add(new FSimple("digest = h"));
            autoBranch.Add(new FSimple("require digest == effect_hash(\"Bank.pay\", id, m.amount)"));
            autoBranch.Add(new FSimple("total = m.amount"));
            autoBranch.Add(new FSimple("paid = true"));
            autoBranch.Add(new FSimple("call Bank.pay(id, m.amount, m.tag, m.flag)"));
        }
        var approveBranch = new List<FStmt>
        {
            new FSimple("pending = m.amount"),
            new FSimple("pending_tag = m.tag"),
            new FSimple("digest = effect_hash(\"Bank.pay\", id, m.amount)"),
            new FSimple("assign Approve(id) -> {Boss} for Bank.pay(id, m.amount, m.tag, true)")
        };
        payBody.Add(new FIf($"m.amount <= {cap}", autoBranch, approveBranch));

        var approveBody = new List<FStmt>
        {
            new FSimple("require !paid && pending > 0"),
            new FSimple("roles += g.role"),
            new FSimple("total = pending"),
            new FSimple("digest = effect_hash(\"Bank.pay\", id, pending)"),
            new FSimple("paid = true"),
            new FSimple("call Bank.pay(id, pending, pending_tag, true)")
        };

        var pingBody = new List<FStmt>
        {
            new FSimple("require !paid"),
            new FSimple("digest = effect_hash(\"ping\", id, p.delta)")
        };

        var gateHandlers = new List<FHandler>
        {
            new("message", "m", withProducer ? "ForwardPay" : "PayReq", withProducer ? "Front" : "Ext", reentrant, payBody),
            new("message", "g", "Approve", "Boss", false, approveBody),
            new("message", "p", "Ping", "Ext", false, pingBody)
        };

        var actors = new List<FActor> { new("Gate", true, false, state, gateHandlers) };
        if (withProducer)
        {
            var frontHandler = new FHandler("message", "m", "PayReq", "Ext", false,
            [
                new FSimple("require m.amount > 0"),
                new FSimple("emit ForwardPay(id, m.amount, m.tag, m.flag) -> Gate")
            ]);
            actors.Insert(0, new FActor("Front", true, false, "seen: Bool = false", [frontHandler]));
        }

        var invs = new List<FInvariant>
        {
            new("V", "HighNeedsBoss", "Gate", "g", $"(g.paid && g.total > {cap}) implies (Boss in g.roles)"),
            new("V", "PaidPositive", "Gate", "g", "g.paid implies g.total > 0")
        };

        var effects = new List<FEffect>
        {
            new("V", "MatchesState", "Bank", "pay", "Gate",
                "state.paid && amount > 0 && amount == state.total", null),
            new("V", "HighNeedsRole", "Bank", "pay", "Gate",
                $"amount > {cap} implies (Boss in state.roles)", null)
        };
        if (!reentrant)
            effects.Add(new("V", "OncePerKey", "Bank", "pay", "Gate", null, "id"));
        if (withApproval)
            effects.Add(new("V", "ApprovalGate", "Bank", "pay", "Gate", $"amount > {cap} implies approved_by(Boss)", null));

        return new FSpec(seed, decls.ToString(), actors, [], [], invs, effects);
    }

    public FSpec Generate()
    {
        if (P(0.10)) return RoleTurns(Pick(Sizes), Pick(Emptiness));
        if (P(0.22)) return EffectTurns();
        var decls = new StringBuilder();
        decls.AppendLine("  msg M0(id: Id, a: Int, b: Int, f: Float, s: Str, flag: Bool, dv: Double, dc: Decimal)");
        decls.AppendLine("  enum Lvl { Low, Mid, High }");
        decls.AppendLine("  msg M1(id: Id, a: Int, s: Str, n: Int64, lv: Lvl, h: Hash)");
        decls.AppendLine("  msg Bridge(id: Id, v: Int, ok: Bool, s: Str, lv: Lvl, h: Hash)");
        decls.AppendLine("  msg Back(id: Id, v: Int, ok: Bool)");
        decls.Append(RoleDecls);
        decls.AppendLine("  msg Out(v: Int, ok: Bool)");
        decls.AppendLine("  readonly tool T0 { get(x: Int) -> Int }");
        decls.AppendLine("  irreversible tool T1 { fire(x: Int) -> Str }");
        decls.AppendLine("  irreversible tool PayA { send(id: Id, x: Int, tag: Str, ok: Bool) -> Str }");
        decls.AppendLine("  irreversible tool PayB { send(id: Id, x: Int, tag: Str, ok: Bool) -> Str }");
        decls.AppendLine($"  extern E0(x: Int) -> Int ensures {Pick(new[] { "result >= x", "result >= 0", "result > x || result == 0", "result <= x + 10", "result != x", "result == x" })}");
        decls.AppendLine("  extern E1(x: Int) -> Int ensures result >= 0 && result <= 100");
        decls.AppendLine($"  extern E2(k: Str, x: Int) -> Hash ensures {(P(0.75) ? "result == effect_hash(\"E2\", k, x) || result == \"\"" : "result == effect_hash(\"E2\", k, x)")}");
        decls.AppendLine("  judge J0(t: Str) { questions { risk: noul(\"r\") kind: choice { A: \"a\", B: \"b\" } grade: score [\"lo\", \"mid\", \"hi\"] } }");
        decls.AppendLine("  decision Route(j: Judgment) -> Str first { j.risk >= tunable(0.5, 0.0..1.0) => \"A\" else => \"B\" }");
        decls.AppendLine("  decision H0(k: Str, v: Int) -> Hash first { v >= 0 => effect_hash(\"PayA.send\", k, v) else => effect_hash(\"PayA.send\", k) }");

        var pq = new Scope { Ints = ["p", "q"] };
        var policy = P(0.8) ? "first" : "unique";
        var d0 = new StringBuilder($"  decision D0(p: Int, q: Int) -> Int {policy} {{\n");
        int rows = _r.Next(1, 4);
        for (int i = 0; i < rows; i++)
        {
            var cond = P(0.3) ? $"p > tunable({Pick(new[] { "50.0", "0.5", "150.0" })}, 0.0..100.0)" : Bool(pq, 1);
            d0.AppendLine($"    {cond} => {Int(pq, 1)}");
        }
        if (P(0.7)) d0.AppendLine($"    {(policy == "first" ? "else" : "true")} => {Int(pq, 1)}");
        decls.AppendLine(d0.Append("  }").ToString());
        decls.AppendLine($"  decision D1(p: Int) -> Str first {{ p > {Pick(IntLits)} => \"A\"{(P(0.6) ? " else => \"B\"" : "")} }}");
        var weight = Pick(new[] { "0.5", "1.0", "1000000000.0", "10000000000000000.0" });
        decls.AppendLine($"  decision U0(p: Int, q: Float) -> Float utility {{ {(P(0.5) ? $"require p > {Pick(IntLits)} " : "")}maximize {weight} * linear(p, 0.0..100.0) + 0.5 * linear(q, 0.0..1.0) }}");

        // `collect` decision returning Set<Str>, with set literals, scalar strings, and optional tunables.
        var c0 = new StringBuilder("  decision C0(p: Int, q: Int) -> Set<Str> collect {\n");
        int crows = _r.Next(2, 5);
        for (int i = 0; i < crows; i++)
        {
            var cond = P(0.25) ? $"p > tunable({Pick(new[] { "10.0", "50.0", "150.0" })}, 0.0..100.0)" : Bool(pq, 1);
            var res = _r.Next(4) switch
            {
                0 => $"{{{Pick(StrLits)}}}",
                1 => $"{{{Pick(StrLits)}, {Pick(StrLits)}}}",
                2 => Pick(StrLits),
                _ => Int(pq, 0)
            };
            c0.AppendLine($"    {cond} => {res}");
        }
        decls.AppendLine(c0.Append("  }").ToString());

        // Delegate to a collect decision with the protocol's full signature.
        var p0Target = P(0.85) ? "C0" : "C1";
        if (p0Target == "C1")
            decls.AppendLine("  decision C1(p: Int, q: Int) -> Set<Str> collect { p > q => {\"A\"} }");
        decls.AppendLine($"  decision P0(p: Int, q: Int) -> Set<Str> protocol({(P(0.5) ? "all_of" : "any_of")}) {{ approvers: {p0Target}(p, q) }}");
        decls.AppendLine($"  decision P1(p: Int) -> Set<Str> protocol({(P(0.5) ? "all_of" : "any_of")}) {{ approvers: {{{(P(0.5) ? "Boss" : "Boss, A")}}} }}");

        // 1 or 2 actors (majority multi-actor so multi-actor & multi-domain A/G are heavily fuzzed).
        int numActors = P(0.35) ? 1 : 2;
        var actorNames = numActors == 1 ? new[] { "A" } : new[] { "A", "B" };

        // Optional agent (~45% of specs).
        var agents = new List<FAgent>();
        string? agentName = null;
        if (P(0.45))
        {
            agentName = "Ag";
            var agEmits = new List<(string, IReadOnlyList<string>)> { ("M1", ["A"]) };
            if (numActors == 2 && P(0.65)) agEmits.Add(("Bridge", ["B"]));
            if (P(0.35)) agEmits.Add(("Out", ["External"]));
            agents.Add(new FAgent(agentName, ["M0"], agEmits));
        }

        var actors = new List<FActor>();
        var ctxByActor = new Dictionary<string, GenCtx>(StringComparer.Ordinal);
        foreach (var name in actorNames)
        {
            bool keyed = P(0.85);
            bool hasTimer = P(0.45);
            bool hasReminder = P(0.35);
            var peers = actorNames.Where(n => n != name).ToList();
            var ctx = new GenCtx
            {
                ActorName = name,
                Keyed = keyed,
                PeerActors = peers,
                AgentName = agentName,
                EffectTool = keyed ? (name == "A" ? "PayA" : "PayB") : null,
                HasTimer = hasTimer,
                HasReminder = hasReminder
            };
            ctxByActor[name] = ctx;

            var ints = new[] { "0", "0", "1", "-1", "100" };
            var xDefault = P(0.05) ? Pick(new[] { "1.5", "2.0" }) : Pick(ints);
            var zDefault = P(0.20) ? Pick(new[] { "0", "1" }) : "0.0";
            var wDefault = P(0.15) ? "0" : "0.0";
            var hsDefault = _r.Next(5) switch
            {
                0 => "effect_hash(\"init\")",
                1 => "effect_hash(\"init\", 1, true)",
                2 => "\"A\"",
                _ => "\"\""
            };
            var state = $"x: Int = {xDefault} y: Int = {Pick(ints)} z: Float = {zDefault} w: Double = {wDefault} b: Bool = {(P(0.5) ? "true" : "false")} " +
                        $"s: Str = {(P(0.5) ? "\"\"" : "\"A\"")} tags: Set<Str> = {(P(0.7) ? "{}" : "{\"A\"}")} " +
                        $"roles: Set<Role> = {(P(0.75) ? "{}" : "{Lead}")} " +
                        $"lv: Lvl = {(P(0.7) ? "Low" : "Mid")} hs: Hash = {hsDefault}";

            var handlers = new List<FHandler>();
            var usedRoutes = new HashSet<(string Msg, string Src)>();

            Scope BaseScope() => new()
            {
                Ints = ["x", "y"],
                Floats = ["z", "w"],
                Bools = ["b"],
                Strs = keyed ? ["s", "id", "hs"] : ["s", "hs"],
                Sets = ["tags", "roles"],
                Lvls = ["lv"]
            };

            // For actor B in a 2-actor spec, always include a handler for Bridge from A (or A | Ext / A | Ag / *).
            if (name == "B")
            {
                var scope = BaseScope();
                scope.Ints.Add("m.v");
                scope.Bools.Add("m.ok");
                scope.Strs.AddRange(["m.s", "m.id", "m.h"]);
                scope.Lvls.Add("m.lv");
                var src = _r.Next(10) switch
                {
                    < 6 => "A",
                    < 8 => agentName is not null ? $"A | {agentName}" : "A | Ext",
                    8 => "A | Ext",
                    _ => agentName is not null ? $"{agentName} | Ext" : "Ext"
                };
                usedRoutes.Add(("Bridge", src));
                handlers.Add(new FHandler("message", "m", "Bridge", src, P(0.15), Body(scope, 0, ctx)));
            }

            int nh = _r.Next(1, 4);
            for (int i = 0; i < nh; i++)
            {
                int kind = _r.Next(i == 0 ? 2 : 5);
                var scope = BaseScope();
                string param, msg, from;
                if (kind == 2)
                {
                    param = "g"; msg = "Approve"; from = P(0.5) ? "Boss" : "Boss | Lead";
                    scope.Strs.AddRange(["g.role", "g.hash", "g.id"]);
                }
                else if (kind == 3 && agentName is not null && name == "A")
                {
                    param = "m"; msg = "M1"; from = P(0.7) ? agentName : $"{agentName} | Ext";
                    scope.Ints.Add("m.a"); scope.Strs.AddRange(["m.s", "m.id", "m.h"]); scope.Long = "m.n"; scope.Lvls.Add("m.lv");
                }
                else if (kind == 4 && name == "A" && numActors == 2)
                {
                    param = "m"; msg = "Back"; from = P(0.8) ? "B" : "B | Ext";
                    scope.Ints.Add("m.v"); scope.Bools.Add("m.ok"); scope.Strs.Add("m.id");
                }
                else if (kind == 0)
                {
                    param = "m"; msg = "M0"; from = "Ext";
                    scope.Ints.AddRange(["m.a", "m.b"]); scope.Floats.AddRange(["m.f", "m.dv", "m.dc"]);
                    scope.Strs.AddRange(["m.s", "m.id"]); scope.Bools.Add("m.flag");
                }
                else
                {
                    param = "m"; msg = "M1"; from = "Ext";
                    scope.Ints.Add("m.a"); scope.Strs.AddRange(["m.s", "m.id", "m.h"]); scope.Long = "m.n"; scope.Lvls.Add("m.lv");
                }
                if (handlers.Any(h => h.Kind == "message" && h.Msg == msg && SourcesOverlap(h.From, from))) continue;
                usedRoutes.Add((msg, from));
                var body = Body(scope, 0, ctx);
                if (msg == "Approve" && P(0.7)) body.Insert(0, new FSimple("roles += g.role"));
                // Ensure timers/reminders are actually scheduled in at least one message handler so the runtime fires them.
                if (i == 0 && hasTimer && P(0.75))
                    body.Add(new FSimple(P(0.5) ? "timer T0 after 1m" : "timer T0 after 1m every 5m"));
                if (i == 0 && hasReminder && P(0.75))
                    body.Add(new FSimple(P(0.5) ? "reminder R0 after 1m" : "reminder R0 after 1m every 5m"));
                handlers.Add(new FHandler("message", param, msg, from, P(0.15), body));
            }

            if (hasTimer)
                handlers.Add(new FHandler("timer", "_tick", "T0", OrgStepKernel.TimerSender, P(0.15), Body(BaseScope(), 0, ctx)));
            if (hasReminder)
                handlers.Add(new FHandler("reminder", "_tick", "R0", OrgStepKernel.ReminderSender, P(0.15), Body(BaseScope(), 0, ctx)));

            actors.Add(new FActor(name, keyed, P(0.2), state, handlers));
        }

        // Invariants across all actors, occasionally split across 2 verify blocks.
        var invs = new List<FInvariant>();
        var effects = new List<FEffect>();
        bool twoVerifies = P(0.15);
        foreach (var actor in actors)
        {
            var qv = actor.Name.ToLowerInvariant();
            var st = new Scope
            {
                Ints = [$"{qv}.x", $"{qv}.y"],
                Floats = [$"{qv}.z", $"{qv}.w"],
                Bools = [$"{qv}.b"],
                Strs = [$"{qv}.s", $"{qv}.hs"],
                Sets = [$"{qv}.tags", $"{qv}.roles"],
                Lvls = [$"{qv}.lv"]
            };
            int ni = _r.Next(2, numActors == 1 ? 6 : 4);
            for (int i = 0; i < ni; i++)
            {
                var e = _r.Next(13) switch
                {
                    11 => $"({qv}.lv {(P(0.5) ? "==" : "!=")} {Pick(LvlLits)}) implies {Bool(st, 1)}",
                    12 => $"({qv}.hs == {Pick(StrLits)}) implies ({qv}.x >= {Pick(IntLits)})",
                    0 => $"{qv}.x >= {Pick(IntLits)}",
                    1 => $"{qv}.x <= {qv}.y",
                    2 => $"{qv}.b implies ({qv}.x > {Pick(IntLits)})",
                    3 => $"(\"A\" in {qv}.tags) implies {qv}.b",
                    4 => $"({qv}.s == \"A\") implies ({qv}.y >= {Pick(IntLits)})",
                    5 => $"{qv}.z >= {Pick(FloatLits)}",
                    6 => $"size({qv}.tags) <= {_r.Next(0, 3)}",
                    7 => $"{qv}.w {Pick(Cmp)} {Pick(FloatLits)}",
                    8 => $"(Boss in {qv}.roles) implies {qv}.b",
                    9 => $"{Pick(Sizes)}({qv}.s) {Pick(Cmp)} {Pick(Sizes)}({qv}.roles)",
                    _ => Bool(st, 2)
                };
                var vName = twoVerifies && P(0.4) ? "V1" : "V";
                invs.Add(new FInvariant(vName, $"I{actor.Name}{i}", actor.Name, qv, e));
            }

            var ctx = ctxByActor[actor.Name];
            if (ctx.EffectTool is { } tool && ctx.CalledEffect && P(0.75))
            {
                var vName = twoVerifies && P(0.4) ? "V1" : "V";
                var effScope = new Scope
                {
                    Ints = ["x", "state.x", "state.y"],
                    Floats = ["state.z", "state.w"],
                    Bools = ["ok", "state.b"],
                    Strs = ["id", "tag", "state.s", "state.hs"],
                    Sets = ["state.tags", "state.roles"],
                    Lvls = ["state.lv"]
                };
                var pred = _r.Next(6) switch
                {
                    0 => "x == state.x",
                    1 => "state.b && x >= 0",
                    2 => "x > 0 implies non_empty(state.hs)",
                    3 => "ok implies state.b",
                    4 => "tag == state.s",
                    _ => Bool(effScope, 1)
                };
                effects.Add(new FEffect(vName, $"E{actor.Name}Inv", tool, "send", actor.Name, pred, null));
                if (P(0.65))
                    effects.Add(new FEffect(vName, $"E{actor.Name}Once", tool, "send", actor.Name, null, "id"));
                if (P(0.25))
                    effects.Add(new FEffect(vName, $"E{actor.Name}Appr", tool, "send", actor.Name, "x > 100 implies approved_by(Boss)", null));
            }
        }

        // Domains and assume/guarantee contracts.
        var domains = new List<FDomain>();
        string MsgPred(string msgVar, bool hasStr)
        {
            var s = new Scope
            {
                Ints = [$"{msgVar}.v"], Bools = [$"{msgVar}.ok"], Strs = hasStr ? [$"{msgVar}.s", $"{msgVar}.h"] : [],
                Lvls = hasStr ? [$"{msgVar}.lv"] : []
            };
            return _r.Next(7) switch
            {
                6 when hasStr => $"({msgVar}.lv != {Pick(LvlLits)}) || {msgVar}.ok",
                0 => $"{msgVar}.v >= {Pick(IntLits)}",
                1 => $"{msgVar}.ok implies ({msgVar}.v > {Pick(IntLits)})",
                2 => $"{msgVar}.v != 2147483647",
                3 => $"({msgVar}.v + 1) > {msgVar}.v",
                4 when hasStr => $"({msgVar}.s == \"A\") implies ({msgVar}.v >= 0)",
                _ => Bool(s, 1)
            };
        }

        if (numActors == 1)
        {
            if (ctxByActor["A"].EmitsOut || (agentName is not null && P(0.3)))
            {
                bool asAgent = P(0.15);
                var dActors = asAgent ? Array.Empty<string>() : new[] { "A" };
                var dAgents = new List<string>();
                if (asAgent) dAgents.Add("A");
                if (agentName is not null && P(0.35)) dAgents.Add(agentName);
                domains.Add(new FDomain("D0", dActors, dAgents, [], ["Out"],
                    [new FContract("guarantee", "G0", "Out", "o", MsgPred("o", false))]));
            }
        }
        else
        {
            // Two-domain assume/guarantee setup.
            var d0Exports = new List<string>();
            var d0Imports = new List<string>();
            var d0Contracts = new List<FContract>();
            var d1Exports = new List<string>();
            var d1Imports = new List<string>();
            var d1Contracts = new List<FContract>();

            if (ctxByActor["A"].EmitsBridge || P(0.5))
            {
                d0Exports.Add("Bridge");
                var gBridge = MsgPred("m", true);
                d0Contracts.Add(new FContract("guarantee", "GBridge", "Bridge", "m", gBridge));

                d1Imports.Add("Bridge");
                var aBridge = P(0.55) ? gBridge : P(0.5) ? $"({gBridge}) || false" : MsgPred("m", true);
                d1Contracts.Add(new FContract("assume", "ABridge", "Bridge", "m", aBridge));
            }

            if (ctxByActor["B"].EmitsBack && P(0.6))
            {
                d1Exports.Add("Back");
                var gBack = MsgPred("m", false);
                d1Contracts.Add(new FContract("guarantee", "GBack", "Back", "m", gBack));

                d0Imports.Add("Back");
                var aBack = P(0.6) ? gBack : MsgPred("m", false);
                d0Contracts.Add(new FContract("assume", "ABack", "Back", "m", aBack));
            }

            if (ctxByActor["B"].EmitsOut)
            {
                d1Exports.Add("Out");
                d1Contracts.Add(new FContract("guarantee", "GOut", "Out", "o", MsgPred("o", false)));
            }
            if (ctxByActor["A"].EmitsOut)
            {
                d0Exports.Add("Out");
                d0Contracts.Add(new FContract("guarantee", "GOutA", "Out", "o", MsgPred("o", false)));
            }

            if (d0Contracts.Count > 0 || d1Contracts.Count > 0)
            {
                bool aAsAgent = P(0.1);
                var d0Actors = aAsAgent ? Array.Empty<string>() : new[] { "A" };
                var d0Agents = new List<string>();
                if (aAsAgent) d0Agents.Add("A");
                if (agentName is not null && P(0.25)) d0Agents.Add(agentName);
                domains.Add(new FDomain("D0", d0Actors, d0Agents, d0Imports, d0Exports, d0Contracts));
                domains.Add(new FDomain("D1", ["B"], [], d1Imports, d1Exports, d1Contracts));
            }
        }

        return new FSpec(seed, decls.ToString(), actors, agents, domains, invs, effects);
    }

    private static bool SourcesOverlap(string a, string b)
    {
        var sa = a.Split('|', StringSplitOptions.TrimEntries);
        var sb = b.Split('|', StringSplitOptions.TrimEntries);
        return sa.Contains("*") || sb.Contains("*") || sa.Intersect(sb, StringComparer.Ordinal).Any();
    }

    private List<FStmt> Body(Scope s, int depth, GenCtx ctx)
    {
        var list = new List<FStmt>();
        int n = _r.Next(1, depth == 0 ? 7 : 3);
        for (int i = 0; i < n; i++)
        {
            int k = _r.Next(118);
            bool top = depth == 0;
            // Int64 payloads are ints in the int range and longs (computed in doubles) beyond it.
            if (s.Long is not null && P(0.03)) { list.Add(new FSimple($"require {s.Long} {Pick(Cmp)} {Pick(IntLits)}")); continue; }
            if (k >= 114 && top)
            {
                var strArg = P(0.5) ? "s" : Pick(StrLits);
                var v = Local("eh");
                if (P(0.5))
                    list.Add(new FSimple($"let {v} = H0({strArg}, {Int(s, 1)})"));
                else
                    list.Add(new FSimple($"let {v} = extern E2({strArg}, {Int(s, 1)})"));
                s.Strs.Add(v);
            }
            else if (k >= 110)
            {
                var op = ctx.EffectTool is { } et ? $"{et}.send" : "T1.fire";
                var h = EffectHashExpr(s, op);
                if (P(0.5)) list.Add(new FSimple($"hs = {h}"));
                else if (P(0.5)) list.Add(new FSimple($"tags += {h}"));
                else list.Add(new FSimple($"require {h} == hs || non_empty({h})"));
            }
            else if (k >= 107) list.Add(new FSimple($"append LogEntries({(P(0.8) ? Str(s) : Int(s, 2))})"));
            else if (k >= 104) list.Add(new FSimple($"curate Notes({(P(0.8) ? Str(s) : Int(s, 2))})"));
            else if (k >= 102) list.Add(new FSimple("escalate Lead reason \"review\""));
            else if (k >= 100) list.Add(new FSimple(P(0.7) ? "roles += Boss" : "roles = {Lead}"));
            else if (k < 13) list.Add(new FSimple($"require {Bool(s, 2)}"));
            else if (k < 20) list.Add(new FSimple($"x = {Int(s, 2)}"));
            else if (k < 27) list.Add(new FSimple($"y = {Int(s, 2)}"));
            else if (k < 29) list.Add(new FSimple($"z = {Float(s, 2)}"));
            else if (k < 31) list.Add(new FSimple($"w = {Float(s, 2)}"));
            else if (k < 36) list.Add(new FSimple($"b = {Bool(s, 2)}"));
            else if (k < 39)
            {
                var pick = _r.Next(4);
                list.Add(new FSimple(pick == 0 ? $"lv = {Lvl(s)}" : pick == 1 ? $"hs = {Str(s)}" : $"s = {Str(s)}"));
            }
            else if (k < 44) list.Add(new FSimple($"tags += {Str(s)}"));
            else if (k < 47 && s.Sets.Count > 1) list.Add(new FSimple($"tags = {Pick(s.Sets.Where(x => x != "tags").ToList())}"));
            else if (k < 56 && depth < 2)
            {
                var cond = Bool(s, 2);
                var t = Body(s.Clone(), depth + 1, ctx);
                var e = P(0.6) ? Body(s.Clone(), depth + 1, ctx) : [];
                list.Add(new FIf(cond, t, e));
            }
            else if (k < 60 && top) { var v = Local("d"); list.Add(new FSimple($"let {v} = D0({Int(s, 1)}, {Int(s, 1)}{(P(0.15) ? $", {Int(s, 1)}" : "")})")); s.Ints.Add(v); }
            else if (k < 62 && top) { var v = Local("c"); list.Add(new FSimple($"let {v} = D1({Int(s, 1)})")); s.Strs.Add(v); }
            else if (k < 64 && top) { var v = Local("u"); list.Add(new FSimple($"let {v} = U0({Int(s, 1)}, {Float(s, 1)})")); s.Floats.Add(v); }
            else if (k < 68 && top) { var v = Local("cs"); list.Add(new FSimple($"let {v} = C0({Int(s, 1)}, {Int(s, 1)})")); s.Sets.Add(v); }
            else if (k < 71 && top) { var v = Local("ps"); list.Add(new FSimple($"let {v} = {(P(0.6) ? $"P0({Int(s, 1)}, {Int(s, 1)})" : $"P1({Int(s, 1)})")}")); s.Sets.Add(v); }
            else if (k < 75 && top)
            {
                var v = Local("j");
                list.Add(new FSimple($"let {v} = judge J0({Str(s)})"));
                s.Floats.AddRange([$"{v}.risk", $"{v}.kind.confidence", $"{v}.grade.score", $"{v}.grade.confidence"]);
                s.Strs.AddRange([$"{v}.kind.value", $"{v}.status"]);
                if (P(0.5))
                {
                    var route = Local("route");
                    list.Add(new FSimple($"let {route} = Route({v})"));
                    s.Strs.Add(route);
                }
            }
            else if (k < 79 && top) { var v = Local("e"); list.Add(new FSimple($"let {v} = extern {(P(0.6) ? "E0" : "E1")}({Int(s, 1)})")); s.Ints.Add(v); }
            else if (k < 81 && top) { var v = Local("t"); list.Add(new FSimple($"let {v} = call T0.get({Int(s, 1)})")); s.Ints.Add(v); }
            else if (k < 85)
            {
                if (ctx.EffectTool is { } et && P(0.75))
                {
                    ctx.CalledEffect = true;
                    var keyArg = P(0.85) ? "id" : "\"k2\"";
                    var tagArg = P(0.6) ? "s" : Pick(StrLits);
                    list.Add(new FSimple($"call {et}.send({keyArg}, {Int(s, 1)}, {tagArg}, {Bool(s, 1)})"));
                }
                else
                {
                    list.Add(new FSimple($"call T1.fire({Int(s, 1)})"));
                }
            }
            else if (k < 91)
            {
                var idExpr = ctx.Keyed ? "id" : "\"k1\"";
                if (ctx.ActorName == "A" && ctx.PeerActors.Contains("B") && P(0.55))
                {
                    ctx.EmitsBridge = true;
                    // Occasionally emit an ill-typed Bridge payload (wrong type or missing arg) to test CollectIllTypedMessages.
                    if (P(0.04)) list.Add(new FSimple($"emit Bridge({idExpr}, {Str(s)}, {Bool(s, 1)}, {Str(s)}, {Lvl(s)}, {Str(s)}) -> B"));
                    else if (P(0.03)) list.Add(new FSimple($"emit Bridge({idExpr}, {Int(s, 1)}) -> B"));
                    else list.Add(new FSimple($"emit Bridge({idExpr}, {Int(s, 2)}, {Bool(s, 1)}, {Str(s)}, {Lvl(s)}, {Str(s)}) -> B"));
                }
                else if (ctx.ActorName == "B" && ctx.PeerActors.Contains("A") && P(0.35))
                {
                    ctx.EmitsBack = true;
                    list.Add(new FSimple($"emit Back({idExpr}, {Int(s, 2)}, {Bool(s, 1)}) -> A"));
                }
                else if (ctx.AgentName is not null && P(0.20))
                {
                    list.Add(new FSimple($"emit M0({idExpr}, {Int(s, 1)}, {Int(s, 1)}, {Float(s, 1)}, {Str(s)}, {Bool(s, 1)}, {Float(s, 1)}, {Float(s, 1)}) -> {ctx.AgentName}"));
                }
                else
                {
                    ctx.EmitsOut = true;
                    list.Add(new FSimple($"emit Out({Int(s, 2)}, {Bool(s, 1)}) -> External"));
                }
            }
            else if (k < 95 && (ctx.HasTimer || ctx.HasReminder))
            {
                if (ctx.HasTimer && (!ctx.HasReminder || P(0.5)))
                    list.Add(new FSimple(P(0.7) ? (P(0.5) ? "timer T0 after 1m" : "timer T0 after 1m every 5m") : "cancel timer T0"));
                else
                    list.Add(new FSimple(P(0.7) ? (P(0.5) ? "reminder R0 after 1m" : "reminder R0 after 1m every 5m") : "cancel reminder R0"));
            }
            else if (k < 97) list.Add(new FSimple($"stash_until {Bool(s, 1)}"));
            else
            {
                var rolesExpr = s.Sets.Count > 1 && P(0.4) ? Pick(s.Sets) : "{Boss}";
                var keyExpr = ctx.Keyed ? "id" : "\"k1\"";
                var tagArg = P(0.6) ? "s" : Pick(StrLits);
                if (ctx.EffectTool is { } et && P(0.6))
                    list.Add(new FSimple($"assign Approve({keyExpr}) -> {rolesExpr} for {et}.send({keyExpr}, {Int(s, 1)}, {tagArg}, {Bool(s, 1)})"));
                else
                    list.Add(new FSimple($"assign Approve({keyExpr}) -> {rolesExpr} on_hash {keyExpr}"));
            }
        }
        return list;
    }

    private string Local(string prefix) => $"{prefix}{_locals++}";
}

// ======================================================================================================
// Concrete executor over the real OrgStepKernel
// ======================================================================================================

/// <summary>
/// A proved claim to check against concrete executions:
/// - `invariant` / `lemma`: checked on <see cref="Owner"/> (actor name) state after initial and every committed/stashed turn.
/// - `guarantee`: checked on <see cref="MsgType"/> emitted by any member of <see cref="Owner"/> (domain name).
/// - `assumption`: checked on <see cref="MsgType"/> emitted by any member of a peer domain exporting <see cref="MsgType"/>.
/// - `contract`: an inferred sender contract, checked on every <see cref="MsgType"/> the actor <see cref="Owner"/> emits.
/// - `effect_invariant`: checked on every committed irreversible <see cref="MsgType"/> (`Tool.op`) emitted by <see cref="Owner"/>.
/// - `effect_once`: checked across the run on every committed irreversible <see cref="MsgType"/> (`Tool.op`) emitted by <see cref="Owner"/>.
/// </summary>
internal sealed record FuzzClaim(
    string Kind,
    string Subject,
    string Owner,
    string? MsgType,
    string QuantVar,
    Expr? Predicate,
    string? KeyArgument = null);

internal sealed record FuzzBreak(FuzzClaim Claim, string Detail, IReadOnlyList<string> Trace);

/// <summary>
/// Executes random multi-actor, timer/reminder, and demonic-agent sequences through <see cref="OrgStepKernel"/> the way
/// OrgFabricEngine does: one turn at a time per (actor, key), except reentrant turns, which release the actor across
/// pre-commit effects and are rebased onto the latest committed state before resuming. Payloads, judge/extern/tool
/// results, agent emissions and tunable overrides are demonic.
/// </summary>
internal sealed class FuzzExecutor
{
    private static readonly int[] IntPool =
    [
        int.MinValue, int.MinValue + 1, -1000000, -1000, -101, -100, -51, -50, -2, -1, 0, 1, 2, 3, 5, 10, 49, 50, 51, 99, 100, 101,
        1000, 1000000, int.MaxValue - 1, int.MaxValue
    ];
    private static readonly double[] FloatPool =
    [
        0.0, -0.0, 0.5, 1.0, -1.0, 1.5, -1.5, 0.65, 0.64, 100.0, 2147483647.0, 2147483648.0, -2147483648.0, 1e16, -1e16, 1e-9, 3.25,
        1e308, -1e308, double.MaxValue, 8.98846567431158e307
    ];
    private static readonly long[] LongPool =
        [0, 1, -1, int.MaxValue, (long)int.MaxValue + 1, int.MinValue, (long)int.MinValue - 1, 1L << 53, (1L << 53) + 1, long.MaxValue, long.MinValue];
    private static readonly string[] StrPool = ["A", "B", "", "k1", "k2", "Boss", "zz", "True", "2.5", "-0", "1e400", "NaN", "abc"];

    private readonly OrgSpec _spec;
    private readonly Dictionary<string, ActorDecl> _actors;
    private readonly Dictionary<string, AgentDecl> _agents;
    private readonly IReadOnlyList<FuzzClaim> _claims;
    private readonly Dictionary<string, MsgDecl> _msgs;
    private readonly Dictionary<string, JudgeDecl> _judges;
    private readonly Dictionary<string, string> _domainOf;
    private readonly Dictionary<string, HashSet<string>> _domainExports;
    private readonly List<(string Key, double Min, double Max)> _tunables = [];
    private readonly HashSet<string> _internalNames;
    private readonly Dictionary<string, IReadOnlyList<string>> _enums;

    public FuzzExecutor(OrgSpec spec, IReadOnlyList<FuzzClaim> claims)
    {
        _enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        _spec = spec with { Verifications = [] }; // no runtime invariant or effect-contract rollback: proofs must not depend on it
        _actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _agents = spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        _internalNames = _actors.Keys.Concat(_agents.Keys).ToHashSet(StringComparer.Ordinal);
        _claims = claims;
        _msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _judges = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        _domainOf = new(StringComparer.Ordinal);
        _domainExports = new(StringComparer.Ordinal);
        foreach (var d in spec.Domains)
        {
            _domainExports[d.Name] = d.ExportsMsgs.ToHashSet(StringComparer.Ordinal);
            foreach (var m in d.Actors.Concat(d.Agents)) _domainOf.TryAdd(m, d.Name);
        }
        foreach (var d in spec.Decisions)
        {
            var exprs = d.Utility is not null
                ? d.Utility.HardConstraints.Concat(d.Utility.Terms.Select(t => t.ValueExpr))
                : d.Rows.SelectMany(r => new[] { r.Condition, r.Result });
            int i = 0;
            foreach (var t in exprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder))
                _tunables.Add(($"{d.Name}#{i++}", t.MinVal, t.MaxVal));
        }
    }

    private sealed record Suspended(string ActorName, string Key, OrgStepKernel.TurnSession Session, NeedPreCommitEffect Need, string Label);

    /// <summary>Runs one random execution; returns the first claim it breaks, if any.</summary>
    public FuzzBreak? Run(int seed, int steps, Action<OrgEnvelope, Committed>? onCommit = null, Action<OrgEnvelope, StepOutcome>? onOutcome = null)
    {
        var r = new Random(seed);
        var trace = new List<string>();
        Dictionary<string, double>? overrides = null;
        if (_tunables.Count > 0 && r.NextDouble() < 0.5)
        {
            overrides = new(StringComparer.Ordinal);
            foreach (var (k, lo, hi) in _tunables)
                overrides[k] = lo <= hi ? lo + (hi - lo) * Pick(r, new[] { 0.0, 1.0, 0.5, r.NextDouble() }) : lo;
            trace.Add("tunables " + string.Join(", ", overrides.Select(kv => $"{kv.Key}={Fmt(kv.Value)}")));
        }
        var kernel = new OrgStepKernel(_spec, overrides);
        var defaultKey = r.NextDouble() < 0.5 ? "k1" : "k2";

        var states = new Dictionary<(string Actor, string Key), ActorInstanceState>();
        ActorInstanceState GetState(ActorDecl actor, string key)
        {
            var k = (actor.Name, key);
            if (!states.TryGetValue(k, out var st))
            {
                st = ActorInstanceState.CreateInitial(actor);
                states[k] = st;
            }
            return st;
        }

        // Check initial state of every actor.
        foreach (var actor in _spec.Actors)
        {
            var initKey = actor.KeyBy is null ? OrgStepKernel.SingletonKey : defaultKey;
            var initState = GetState(actor, initKey);
            var initialBreak = CheckState(actor.Name, initState, $"initial state of {actor.Name}", trace);
            if (initialBreak is not null) return initialBreak;
        }

        var suspended = new List<Suspended>();
        var pending = new Queue<OrgEnvelope>();
        var sent = new List<OrgEnvelope>();
        var activeTimers = new Dictionary<(string Actor, string Key, string Name), bool>();
        var activeReminders = new Dictionary<(string Actor, string Key, string Name), bool>();
        var committedOnce = new HashSet<(string Subject, string KeyValue)>();
        int envSeq = 0;

        FuzzBreak? Drive(ActorDecl actor, string key, OrgStepKernel.TurnSession session, Func<StepOutcome> first, string label, bool reentrant)
        {
            // Evaluation errors that escape the kernel (e.g. an overflowing `ensures`) fail the turn, as in the engine.
            StepOutcome? Step(Func<StepOutcome> f)
            {
                try { return f(); }
                catch (Exception ex) when (ex is OverflowException || (ex is InvalidOperationException && !ex.Message.StartsWith("Continuation", StringComparison.Ordinal) && !ex.Message.StartsWith("Cannot call", StringComparison.Ordinal)))
                {
                    trace.Add($"  {label}: turn failed ({ex.GetType().Name}: {ex.Message})");
                    return null;
                }
            }
            var outcome = Step(first);
            while (outcome is not null)
            {
                switch (outcome)
                {
                    case NeedPreCommitEffect need:
                        if (reentrant && r.NextDouble() < 0.7)
                        {
                            suspended.Add(new Suspended(actor.Name, key, session, need, label));
                            trace.Add($"  {label}: suspended at {Describe(need.Effect)}");
                            return null;
                        }
                        var res = EffectResult(r, need.Effect);
                        trace.Add($"  {label}: {Describe(need.Effect)} -> {Fmt(res)}");
                        if (reentrant) session.RebaseState(GetState(actor, key));
                        outcome = Step(() => session.Resume(need.ContinuationId, res));
                        continue;
                    case Committed c:
                        states[(actor.Name, key)] = c.NewState;
                        onCommit?.Invoke(session.Envelope, c);
                        var emitDescs = c.Outbox.OfType<EmitMessageOutbox>().Select(e => $"{e.MsgType}{Fmt(e.Payload)}->{e.Target}").ToList();
                        var callDescs = c.Outbox.OfType<InvokeIrreversibleToolOutbox>().Select(t => $"{t.ToolName}.{t.OpName}{Fmt(t.NamedArgs)}").ToList();
                        trace.Add($"  {label}: COMMITTED {actor.Name}[{key}]={Fmt(c.NewState.Fields)}" +
                                  $"{(emitDescs.Count > 0 ? " emits " + string.Join("; ", emitDescs) : "")}" +
                                  $"{(callDescs.Count > 0 ? " calls " + string.Join("; ", callDescs) : "")}");
                        foreach (var e in c.UnstashedToReplay) pending.Enqueue(e);
                        foreach (var eff in c.Outbox)
                        {
                            switch (eff)
                            {
                                case EmitMessageOutbox em:
                                    var brEmit = CheckEmit(actor.Name, em.MsgType, em.Payload, label, trace);
                                    if (brEmit is not null) return brEmit;
                                    if (_actors.ContainsKey(em.Target))
                                        pending.Enqueue(new OrgEnvelope($"e{envSeq++}", "c1", actor.Name, em.Target, em.MsgType, new Dictionary<string, object?>(em.Payload, StringComparer.Ordinal)));
                                    break;
                                case InvokeIrreversibleToolOutbox call:
                                    var brEff = CheckEffect(actor.Name, key, call, c.NewState, committedOnce, label, trace);
                                    if (brEff is not null) return brEff;
                                    break;
                                case ScheduleTimerOutbox st:
                                    activeTimers[(actor.Name, key, st.TimerName)] = st.EveryDuration is not null;
                                    break;
                                case CancelTimerOutbox ct:
                                    activeTimers.Remove((actor.Name, key, ct.TimerName));
                                    break;
                                case ScheduleReminderOutbox sr:
                                    activeReminders[(actor.Name, key, sr.ReminderName)] = sr.EveryDuration is not null;
                                    break;
                                case CancelReminderOutbox cr:
                                    activeReminders.Remove((actor.Name, key, cr.ReminderName));
                                    break;
                            }
                        }
                        return CheckState(actor.Name, c.NewState, label, trace);
                    case Stashed s:
                        states[(actor.Name, key)] = s.UpdatedState;
                        trace.Add($"  {label}: stashed");
                        return CheckState(actor.Name, s.UpdatedState, label, trace);
                    default:
                        onOutcome?.Invoke(session.Envelope, outcome);
                        trace.Add($"  {label}: {outcome.GetType().Name}{(outcome is ContractViolation cv ? $" {cv.Code}" : "")}");
                        return null;
                }
            }
            return null;
        }

        // Precompute external/role message sources we can inject (agent emissions go through agentRoutes).
        var externalHandlers = _spec.Actors
            .SelectMany(a => a.Handlers.Where(h => h.HandlerKind == "message").Select(h => (Actor: a, Handler: h)))
            .Where(x => x.Handler.AllowedSources.Any(src => src == "*" || !_internalNames.Contains(src)))
            .ToList();
        var agentRoutes = _spec.Agents
            .SelectMany(ag => ag.Emits.SelectMany(er => er.Targets.Select(t => (Agent: ag, MsgType: er.MsgType, Target: t))))
            .ToList();

        for (int step = 0; step < steps * 4 && (step < steps || suspended.Count > 0); step++)
        {
            FuzzBreak? br = null;
            if (suspended.Count > 0 && (step >= steps || r.NextDouble() < 0.45))
            {
                var f = suspended[r.Next(suspended.Count)];
                suspended.Remove(f);
                var actor = _actors[f.ActorName];
                var res = EffectResult(r, f.Need.Effect);
                var cur = GetState(actor, f.Key);
                trace.Add($"  {f.Label}: resume {Describe(f.Need.Effect)} -> {Fmt(res)} (rebased onto {Fmt(cur.Fields)})");
                f.Session.RebaseState(cur);
                br = Drive(actor, f.Key, f.Session, () => f.Session.Resume(f.Need.ContinuationId, res), f.Label, reentrant: true);
            }
            else if ((activeTimers.Count > 0 || activeReminders.Count > 0) && r.NextDouble() < 0.25)
            {
                bool fireTimer = activeTimers.Count > 0 && (activeReminders.Count == 0 || r.NextDouble() < 0.5);
                var dict = fireTimer ? activeTimers : activeReminders;
                var picked = dict.ElementAt(r.Next(dict.Count));
                var (aname, key, tickName) = picked.Key;
                if (!picked.Value) dict.Remove(picked.Key); // non-repeating
                var actor = _actors[aname];
                var msgType = fireTimer ? OrgStepKernel.TimerMsgType(tickName) : OrgStepKernel.ReminderMsgType(tickName);
                var sender = fireTimer ? OrgStepKernel.TimerSender : OrgStepKernel.ReminderSender;
                var handler = actor.Handlers.FirstOrDefault(h => h.MsgType == msgType && h.AllowedSources.Contains(sender));
                if (handler is null) continue;
                var tickPayload = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (actor.KeyBy is not null) tickPayload[actor.KeyBy.Name] = key;
                var env = new OrgEnvelope($"t{envSeq++}", "c1", sender, actor.Name, msgType, tickPayload);
                var label = $"turn {env.EnvelopeId} {actor.Name}[{key}] on {(fireTimer ? "timer" : "reminder")} {tickName}";
                trace.Add(label);
                var session = kernel.BeginTurn(actor, key, GetState(actor, key), env);
                br = Drive(actor, key, session, session.Advance, label, actor.IsReentrant || handler.IsReentrant);
            }
            else if (pending.Count > 0 && r.NextDouble() < 0.65)
            {
                var env = pending.Dequeue();
                if (!_actors.TryGetValue(env.Target, out var actor)) continue;
                // Like runtime dispatch: restore declared types; a payload they can't hold never reaches the kernel.
                try { env = OrgValueTypes.CoerceEnvelope(env, _msgs); }
                catch (OrgValueTypeException ex)
                {
                    trace.Add($"dispatch rejects {env.Sender}->{env.Target} {env.MsgType}{Fmt(env.Payload)}: {ex.Message}");
                    continue;
                }
                ActorHandler handler;
                try { handler = kernel.AuthorizeInboundRoute(actor, env); }
                catch (OrgAclDeniedException) { trace.Add($"ACL denied {env.Sender}->{env.Target}:{env.MsgType}"); continue; }
                var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
                var label = $"turn {env.EnvelopeId} {env.Sender}->{actor.Name}[{key}] {env.MsgType}{Fmt(env.Payload)}";
                trace.Add(label);
                var session = kernel.BeginTurn(actor, key, GetState(actor, key), env);
                br = Drive(actor, key, session, session.Advance, label, actor.IsReentrant || handler.IsReentrant);
            }
            else if (agentRoutes.Count > 0 && r.NextDouble() < 0.25)
            {
                var (ag, msgType, target) = Pick(r, agentRoutes);
                var targetActor = _actors.GetValueOrDefault(target);
                var payload = PayloadForMsg(r, msgType, defaultKey);
                var env = new OrgEnvelope($"a{envSeq++}", "c1", ag.Name, target, msgType, payload);
                // Agent payloads are coerced to the declared schema by the runtime boundary.
                try { env = OrgValueTypes.CoerceEnvelope(env, _msgs); }
                catch (OrgValueTypeException ex)
                {
                    trace.Add($"agent {ag.Name} emit rejected {env.MsgType}{Fmt(env.Payload)}: {ex.Message}");
                    continue;
                }
                var label = $"agent {ag.Name}->{target} {env.MsgType}{Fmt(env.Payload)}";
                trace.Add(label);
                br = CheckEmit(ag.Name, env.MsgType, env.Payload, label, trace);
                if (br is not null) return br;
                if (targetActor is not null)
                {
                    ActorHandler handler;
                    try { handler = kernel.AuthorizeInboundRoute(targetActor, env); }
                    catch (OrgAclDeniedException) { continue; }
                    var key = OrgStepKernel.ResolveEntityKey(targetActor, env.Payload);
                    var session = kernel.BeginTurn(targetActor, key, GetState(targetActor, key), env);
                    br = Drive(targetActor, key, session, session.Advance, label, targetActor.IsReentrant || handler.IsReentrant);
                }
            }
            else if (sent.Count > 0 && r.NextDouble() < 0.05)
            {
                var env = sent[r.Next(sent.Count)];
                var actor = _actors[env.Target];
                var handler = kernel.AuthorizeInboundRoute(actor, env);
                var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
                var label = $"replay {env.EnvelopeId} {env.Sender}->{actor.Name}[{key}] {env.MsgType}{Fmt(env.Payload)}";
                trace.Add(label);
                var session = kernel.BeginTurn(actor, key, GetState(actor, key), env);
                br = Drive(actor, key, session, session.Advance, label, actor.IsReentrant || handler.IsReentrant);
            }
            else if (externalHandlers.Count > 0)
            {
                var (actor, h) = Pick(r, externalHandlers);
                var extSources = h.AllowedSources.Where(src => !_internalNames.Contains(src)).ToList();
                var sender = Pick(r, extSources);
                if (sender == "*") sender = "Ext";
                var id = $"e{envSeq++}";
                var env = _spec.RoleTaskDecls.Any(t => t.Name == h.MsgType)
                    ? RoleTaskResponseEnvelope(actor, defaultKey, sender, h.MsgType, Pick(r, StrPool), id)
                    : new OrgEnvelope(id, "c1", sender, actor.Name, h.MsgType, PayloadForMsg(r, h.MsgType, defaultKey));
                // Like runtime dispatch: restore declared types; a payload they can't hold never reaches the kernel.
                try { env = OrgValueTypes.CoerceEnvelope(env, _msgs); }
                catch (OrgValueTypeException ex)
                {
                    trace.Add($"ingress rejects {env.MsgType}{Fmt(env.Payload)}: {ex.Message}");
                    continue;
                }
                sent.Add(env);
                var handler = kernel.AuthorizeInboundRoute(actor, env);
                var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
                var label = $"turn {env.EnvelopeId} {sender}->{actor.Name}[{key}] {env.MsgType}{Fmt(env.Payload)}";
                trace.Add(label);
                var session = kernel.BeginTurn(actor, key, GetState(actor, key), env);
                br = Drive(actor, key, session, session.Advance, label, actor.IsReentrant || handler.IsReentrant);
            }
            if (br is not null) return br;
        }
        return null;
    }

    private FuzzBreak? CheckState(string actorName, ActorInstanceState state, string at, List<string> trace)
    {
        foreach (var c in _claims.Where(c => c.Kind is "invariant" or "lemma" && c.Owner == actorName))
            if (!Holds(c, state.Fields, out var why))
                return new FuzzBreak(c, $"{c.Subject} breaks after {at}: {why}", [.. trace]);
        return null;
    }

    private FuzzBreak? CheckEffect(
        string actorName,
        string key,
        InvokeIrreversibleToolOutbox call,
        ActorInstanceState state,
        HashSet<(string Subject, string KeyValue)> committedOnce,
        string at,
        List<string> trace)
    {
        var op = $"{call.ToolName}.{call.OpName}";
        foreach (var c in _claims.Where(c => c.Kind is "effect_invariant" or "effect_once" && c.Owner == actorName && c.MsgType == op))
        {
            if (c.Kind == "effect_once")
            {
                if (call.NamedArgs.GetValueOrDefault(c.KeyArgument!) is not string keyVal)
                    return new FuzzBreak(c, $"{c.Subject} breaks on {op}{Fmt(call.NamedArgs)} in {at}: key argument '{c.KeyArgument}' is not a string", [.. trace]);
                if (keyVal != key)
                    return new FuzzBreak(c, $"{c.Subject} breaks on {op}{Fmt(call.NamedArgs)} in {at}: business key '{keyVal}' differs from actor key '{key}'", [.. trace]);
                if (!committedOnce.Add((c.Subject, keyVal)))
                    return new FuzzBreak(c, $"{c.Subject} breaks on {op}{Fmt(call.NamedArgs)} in {at}: at_most_once violated for key '{keyVal}'", [.. trace]);
            }
            else
            {
                if (!EffectPredicateHolds(c.Predicate!, call.NamedArgs, state.Fields, out var why))
                    return new FuzzBreak(c, $"{c.Subject} breaks on {op}{Fmt(call.NamedArgs)} with state {Fmt(state.Fields)} in {at}: {why}", [.. trace]);
            }
        }
        return null;
    }

    private static bool EffectPredicateHolds(Expr predicate, IReadOnlyDictionary<string, object?> args, IReadOnlyDictionary<string, object?> stateFields, out string why)
    {
        try
        {
            var env = new Dictionary<string, object?>(args, StringComparer.Ordinal) { ["state"] = stateFields };
            var check = predicate;
            if (check is BinaryExpr { Op: "implies" } imp)
            {
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(imp.Left, env)))
                {
                    why = "antecedent false";
                    return true;
                }
                check = imp.Right;
            }
            var v = ExprEvaluator.Evaluate(check, env);
            why = $"evaluates to {Fmt(v)}";
            return v is true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            why = "evaluation throws: " + ex.Message;
            return false;
        }
    }

    private FuzzBreak? CheckEmit(string senderName, string msgType, IReadOnlyDictionary<string, object?> payload, string at, List<string> trace)
    {
        foreach (var c in _claims.Where(c => c.Kind == "contract" && c.Owner == senderName && c.MsgType == msgType))
            if (!Holds(c, payload, out var why))
                return new FuzzBreak(c, $"inferred contract {c.Subject} breaks on emitted {msgType}{Fmt(payload)} in {at}: {why}", [.. trace]);
        if (!_domainOf.TryGetValue(senderName, out var senderDomain)) return null;
        foreach (var c in _claims)
        {
            if (c.Kind == "guarantee" && c.Owner == senderDomain && c.MsgType == msgType)
            {
                if (!Holds(c, payload, out var why))
                    return new FuzzBreak(c, $"{c.Subject} breaks on emitted {msgType}{Fmt(payload)} by {senderName} in {at}: {why}", [.. trace]);
            }
            else if (c.Kind == "assumption" && c.Owner != senderDomain && c.MsgType == msgType
                     && _domainExports.TryGetValue(senderDomain, out var exps) && exps.Contains(msgType))
            {
                if (!Holds(c, payload, out var why))
                    return new FuzzBreak(c, $"{c.Subject} breaks on peer-exported {msgType}{Fmt(payload)} by {senderName} ({senderDomain}) in {at}: {why}", [.. trace]);
            }
        }
        return null;
    }

    private static bool Holds(FuzzClaim c, object value, out string why)
    {
        try
        {
            var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [c.QuantVar] = value };
            var v = ExprEvaluator.Evaluate(c.Predicate!, env);
            why = $"evaluates to {Fmt(v)}";
            return ExprEvaluator.ToBool(v);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            why = "evaluation throws: " + ex.Message;
            return false;
        }
    }

    private OrgEnvelope RoleTaskResponseEnvelope(ActorDecl actor, string key, string role, string taskName, string hash, string id)
    {
        var task = _spec.RoleTaskDecls.First(t => t.Name == taskName);
        var resp = RoleTaskCodec.BuildDefaultResponse(_spec, task, preferAuthorize: true);
        var payload = RoleTaskCodec.MaterializeResponsePayload(actor, key, role, $"role:{role}", hash, resp);
        return new OrgEnvelope(id, "c1", role, actor.Name, taskName, payload);
    }

    private Dictionary<string, object?> PayloadForMsg(Random r, string msgType, string key)
    {
        var p = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var f in _msgs[msgType].Fields)
            p[f.Name] = _enums.TryGetValue(f.TypeName, out var variants) && r.NextDouble() < 0.7
                ? Pick(r, variants)
                : Value(r, f.TypeName, key); // senders outside the org may put any string in an enum field
        return p;
    }

    private static object? Value(Random r, string type, string key)
    {
        switch (type)
        {
            // Sometimes an integer beyond int32: the runtime boundary must reject it (OrgValueTypes.CoercePayload).
            case "Int": return r.NextDouble() < 0.08 ? Pick(r, LongPool) : r.NextDouble() < 0.8 ? Pick(r, IntPool) : r.Next(-300, 300);
            case "Float" or "Double" or "Decimal":
                // The runtime decodes payloads by declared type (OrgValueTypes.CoerceEnvelope before dispatch), so these
                // fields always reach the kernel as doubles, whole-number values included.
                return OrgValueTypes.Coerce(type == "Decimal" && r.NextDouble() < 0.3 ? (object)0.1m : Pick(r, FloatPool), type);
            case "Int64": return OrgValueTypes.Coerce(Pick(r, LongPool), type);
            case "Bool": return r.NextDouble() < 0.5;
            case "Id": return r.NextDouble() < 0.7 ? key : Pick(r, StrPool);
            default: return Pick(r, StrPool);
        }
    }

    private object? EffectResult(Random r, PreCommitEffect effect)
    {
        switch (effect)
        {
            case EvalJudgeEffect je:
                var res = new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = Pick(r, new[] { "Ok", "Uncertain", "zz" }) };
                foreach (var q in _judges[je.JudgeName].Questions)
                {
                    res[q.Name] = q switch
                    {
                        NoulQuestion => Pick(r, new[] { 0.0, 0.3, 0.5, 0.65, 0.9, 1.0, -0.5, 1.5 }),
                        ChoiceQuestion cq => new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["value"] = r.NextDouble() < 0.8 ? Pick(r, cq.Options.Keys.ToList()) : "zz",
                            ["confidence"] = Pick(r, new[] { 0.0, 0.5, 1.0, 2.0 })
                        },
                        ScoreQuestion => new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["score"] = Pick(r, new[] { 0.0, 1.0, 2.0, 3.0, -1.0, 1.5 }),
                            ["confidence"] = Pick(r, new[] { 0.0, 0.5, 1.0 })
                        },
                        _ => null
                    };
                }
                return res;
            case InvokeExternFnEffect ee:
            {
                if (ee.ExternDecl.ReturnType is "Hash" or "Str")
                {
                    var scalarArgs = ee.ExternDecl.Params
                        .Select(p => ee.NamedArgs.GetValueOrDefault(p.Name))
                        .Where(v => v is string or int or bool)
                        .ToList();
                    if (scalarArgs.Count > 0 && r.NextDouble() < 0.65)
                    {
                        var op = ee.ExternDecl.Name == "HashCheck" ? "Bank.pay" : ee.ExternDecl.Name;
                        return EffectContracts.Hash([op, .. scalarArgs]);
                    }
                    return r.NextDouble() < 0.5 ? "" : Pick(r, StrPool);
                }
                var near = ee.NamedArgs.Values.OfType<int>().SelectMany(a => new long[] { a, (long)a + 1, (long)a - 1, (long)a + 10 })
                    .Where(v => v >= int.MinValue && v <= int.MaxValue).Select(v => (int)v).ToList();
                return near.Count > 0 && r.NextDouble() < 0.5 ? Pick(r, near) : Pick(r, IntPool);
            }
            case InvokePreCommitToolEffect:
                return Pick(r, IntPool);
            default:
                return null;
        }
    }

    private static T Pick<T>(Random r, IReadOnlyList<T> l) => l[r.Next(l.Count)];

    private static string Describe(PreCommitEffect e) => e switch
    {
        EvalJudgeEffect j => $"judge {j.JudgeName}",
        InvokeExternFnEffect x => $"extern {x.ExternDecl.Name}{Fmt(x.NamedArgs)}",
        InvokePreCommitToolEffect t => $"call {t.ToolName}.{t.OpName}{Fmt(t.NamedArgs)}",
        _ => e.GetType().Name
    };

    internal static string Fmt(object? v) => v switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture) + "d",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        IReadOnlyDictionary<string, object?> m => "{" + string.Join(", ", m.Select(kv => $"{kv.Key}={Fmt(kv.Value)}")) + "}",
        IDictionary<string, object?> m => "{" + string.Join(", ", m.Select(kv => $"{kv.Key}={Fmt(kv.Value)}")) + "}",
        IEnumerable<string> set => "{" + string.Join(", ", set.OrderBy(x => x, StringComparer.Ordinal).Select(x => "\"" + x + "\"")) + "}",
        _ => v.ToString() ?? ""
    };
}

// ======================================================================================================
// Driver: generate -> prove -> execute -> shrink
// ======================================================================================================

internal sealed record FuzzFailure(int Seed, FuzzBreak Break, string MinimizedSpec);

internal sealed class FuzzStats
{
    public int Specs, HarnessErrors, ParseErrors, ProverErrors, ProvedInvariants, ProvedEffects, ProvedGuarantees, ProvedAssumptions, ProvedLemmas, InferredContracts, Executions;
    public Dictionary<string, int> Statuses { get; } = new(StringComparer.Ordinal);

    public override string ToString()
        => $"specs={Specs} harnessErrors={HarnessErrors} parseErrors={ParseErrors} proverErrors={ProverErrors} provedInvariants={ProvedInvariants} " +
           $"provedEffects={ProvedEffects} provedLemmas={ProvedLemmas} provedGuarantees={ProvedGuarantees} provedAssumptions={ProvedAssumptions} inferredContracts={InferredContracts} executions={Executions} " +
           $"statuses=[{string.Join(", ", Statuses.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:{kv.Value}"))}]";
}

internal static class InductionFuzzer
{
    public static InductionOptions Options(SmtSolverInfo solver) => new()
    {
        Solver = solver,
        BmcDepth = 2,
        MaxCandidates = 150,
        TimeoutMs = 8_000
    };

    /// <summary>What the prover claims for <paramref name="spec"/>: proven invariants, their lemmas, effects, guarantees, and assumptions.</summary>
    public static List<FuzzClaim> Claims(OrgSpec spec, InductionReport report)
    {
        var claims = new List<FuzzClaim>();
        var invByVerify = spec.Verifications
            .SelectMany(v => v.Invariants.Select(i => (Key: $"{v.Name}.{i.Name}", Inv: i)))
            .ToDictionary(x => x.Key, x => x.Inv, StringComparer.Ordinal);
        var effectByVerify = spec.Verifications
            .SelectMany(v => v.EffectList.Select(e => (Key: $"{v.Name}.{e.Name}", Effect: e)))
            .ToDictionary(x => x.Key, x => x.Effect, StringComparer.Ordinal);
        var contractsByKey = spec.Domains
            .SelectMany(d => d.ContractList.Select(c => (Key: $"{d.Name}.{c.Name}", Domain: d.Name, Contract: c)))
            .ToDictionary(x => x.Key, x => (x.Domain, x.Contract), StringComparer.Ordinal);

        foreach (var o in report.Obligations.Where(o => o.Holds))
        {
            if (o.Kind == "invariant" && o.Covers is { Count: > 0 } && invByVerify.TryGetValue(o.Covers[0], out var inv))
            {
                claims.Add(new FuzzClaim("invariant", o.Subject, inv.TargetCollection, null, inv.QuantifierVar, inv.Predicate));
                foreach (var l in o.SuggestedLemmas ?? [])
                {
                    var parts = l.Split(' ', 5); // "forall <v> in <Actor>: <expr>"
                    claims.Add(new FuzzClaim("lemma", $"{o.Subject} lemma `{l}`", parts[3].TrimEnd(':'), null, parts[1], AorgParser.ParseExpression(parts[4])));
                }
            }
            else if (o.Kind == "effect" && effectByVerify.TryGetValue(o.Subject, out var eff))
            {
                var op = $"{eff.ToolName}.{eff.OpName}";
                if (eff.KeyArgument is { } keyArg)
                    claims.Add(new FuzzClaim("effect_once", o.Subject, eff.ActorName, op, "", null, keyArg));
                else
                    claims.Add(new FuzzClaim("effect_invariant", o.Subject, eff.ActorName, op, "", eff.Predicate));
            }
            else if (o.Kind is "guarantee" or "assumption" && contractsByKey.TryGetValue(o.Subject, out var dc))
            {
                claims.Add(new FuzzClaim(o.Kind, o.Subject, dc.Domain, dc.Contract.MsgType, dc.Contract.QuantifierVar, dc.Contract.Predicate));
                foreach (var l in o.SuggestedLemmas ?? [])
                {
                    var parts = l.Split(' ', 5); // "forall <v> in <Actor>: <expr>"
                    claims.Add(new FuzzClaim("lemma", $"{o.Subject} lemma `{l}`", parts[3].TrimEnd(':'), null, parts[1], AorgParser.ParseExpression(parts[4])));
                }
            }
        }
        // Inferred sender contracts: every proven atom, checked on each payload the sender actually emits.
        foreach (var c in report.InferredContracts)
        {
            var predicate = c.Atoms.Count == 0
                ? new LiteralExpr(false)
                : c.Atoms.Select(AorgParser.ParseExpression).Aggregate((a, b) => new BinaryExpr("&&", a, b));
            claims.Add(new FuzzClaim("contract", $"{c.Sender}→{c.MsgType}", c.Sender, c.MsgType, "m", predicate));
        }
        return claims;
    }

    public static FuzzBreak? Search(OrgSpec spec, List<FuzzClaim> claims, int seed, int runs, int steps, ref int executions)
    {
        for (int i = 0; i < runs; i++)
        {
            executions++;
            var b = new FuzzExecutor(spec, claims).Run(unchecked(seed * 1_000_003 + i), steps);
            if (b is not null) return b;
        }
        return null;
    }

    public static (FuzzStats Stats, List<FuzzFailure> Failures) Run(
        SmtSolverInfo solver, int baseSeed, int specs, int runs, int steps, int parallelism, Action<string>? log = null)
    {
        var stats = new FuzzStats();
        var failures = new List<FuzzFailure>();
        var gate = new object();
        Parallel.For(0, specs, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, i =>
        {
            int seed = unchecked(baseSeed * 100_003 + i);
            var fspec = new FuzzGenerator(seed).Generate();
            if (Environment.GetEnvironmentVariable("AORG_FUZZ_DUMP") is { Length: > 0 } dump)
                File.WriteAllText(Path.Combine(dump, $"fuzz_{(uint)seed}.aorg"), fspec.Render());
            OneResult result;
            try { result = CheckOne(solver, fspec, runs, steps); }
            catch (Exception ex)
            {
                lock (gate) { stats.Specs++; stats.HarnessErrors++; log?.Invoke($"seed {seed}: HARNESS ERROR {ex}"); }
                return;
            }
            lock (gate)
            {
                stats.Specs++;
                stats.Executions += result.Executions;
                if (result.ParseError is not null) { stats.ParseErrors++; log?.Invoke($"seed {seed}: parse error {result.ParseError}"); }
                if (result.ProverError is not null) { stats.ProverErrors++; log?.Invoke($"seed {seed}: prover error {result.ProverError}"); }
                foreach (var s in result.Statuses) stats.Statuses[s] = stats.Statuses.GetValueOrDefault(s) + 1;
                if (result.Inconclusive is not null && Environment.GetEnvironmentVariable("AORG_FUZZ_VERBOSE") == "1")
                    log?.Invoke($"seed {seed}: inconclusive {result.Inconclusive}");
                stats.ProvedInvariants += result.Claims.Count(c => c.Kind == "invariant");
                stats.ProvedEffects += result.Claims.Count(c => c.Kind is "effect_invariant" or "effect_once");
                stats.ProvedLemmas += result.Claims.Count(c => c.Kind == "lemma");
                stats.ProvedGuarantees += result.Claims.Count(c => c.Kind == "guarantee");
                stats.ProvedAssumptions += result.Claims.Count(c => c.Kind == "assumption");
                stats.InferredContracts += result.Claims.Count(c => c.Kind == "contract");
            }
            if (result.Break is not null)
            {
                log?.Invoke($"seed {seed}: BREAK {result.Break.Detail} — shrinking");
                var (spec, br) = Shrink(solver, fspec, result.Break.Claim, Math.Max(runs * 3, 300), steps);
                lock (gate) failures.Add(new FuzzFailure(seed, br, spec.Render()));
            }
        });
        return (stats, failures);
    }

    private sealed record OneResult(string? ParseError, string? ProverError, List<string> Statuses, List<FuzzClaim> Claims, FuzzBreak? Break, int Executions, string? Inconclusive = null);

    private static OneResult CheckOne(SmtSolverInfo solver, FSpec fspec, int runs, int steps, string? onlySubject = null)
    {
        OrgSpec spec;
        try { spec = AorgParser.Parse(fspec.Render()); }
        catch (FormatException ex) { return new OneResult(ex.Message, null, [], [], null, 0); }

        InductionReport report;
        try { report = InductiveInvariantProver.Prove(spec, Options(solver)); }
        catch (Exception ex) { return new OneResult(null, ex.GetType().Name + ": " + ex.Message, [], [], null, 0); }
        var statuses = report.Obligations.Select(o => $"{o.Kind}:{o.Status}").ToList();
        var claims = Claims(spec, report);
        if (onlySubject is not null) claims = claims.Where(c => c.Subject == onlySubject).ToList();
        int executions = 0;
        var br = claims.Count == 0 ? null : Search(spec, claims, fspec.Seed, runs, steps, ref executions);
        var inconclusive = report.Obligations.FirstOrDefault(o => o.Status is InductionStatus.Unknown or InductionStatus.Unsupported);
        return new OneResult(null, null, statuses, claims, br, executions, inconclusive is null ? null : $"{inconclusive.Subject} {inconclusive.Status}: {inconclusive.Detail}");
    }

    // ---------------------------------------------------------------- shrinking

    /// <summary>Greedily removes agents, domains, actors, handlers, invariants, effects and statements while the prover still claims and the runtime still breaks.</summary>
    public static (FSpec Spec, FuzzBreak Break) Shrink(SmtSolverInfo solver, FSpec spec, FuzzClaim claim, int runs, int steps, int maxAttempts = 400)
    {
        var current = spec;
        var currentBreak = CheckOne(solver, spec, runs, steps, claim.Subject).Break;
        if (currentBreak is null) return (spec, new FuzzBreak(claim, $"{claim.Subject}: break not reproduced while shrinking", []));
        int attempts = 0;
        bool changed = true;
        while (changed && attempts < maxAttempts)
        {
            changed = false;
            foreach (var cand in Candidates(current, claim))
            {
                if (++attempts > maxAttempts) break;
                var r = CheckOne(solver, cand, runs, steps, claim.Subject);
                if (r.Break is null) continue;
                (current, currentBreak, changed) = (cand, r.Break, true);
                break;
            }
        }
        return (current, currentBreak);
    }

    private static IEnumerable<FSpec> Candidates(FSpec s, FuzzClaim claim)
    {
        for (int a = 0; a < s.Agents.Count; a++)
            yield return s with { Agents = s.Agents.Where((_, i) => i != a).ToList() };

        for (int d = 0; d < s.Domains.Count; d++)
        {
            var dom = s.Domains[d];
            if (claim.Kind is not ("guarantee" or "assumption") || dom.Name != claim.Owner)
                yield return s with { Domains = s.Domains.Where((_, i) => i != d).ToList() };
            for (int c = 0; c < dom.Contracts.Count; c++)
                if ($"{dom.Name}.{dom.Contracts[c].Name}" != claim.Subject)
                    yield return s with { Domains = Replace(s.Domains, d, dom with { Contracts = dom.Contracts.Where((_, j) => j != c).ToList() }) };
        }

        var targetInv = claim.Kind is "invariant" or "lemma" ? claim.Subject.Split(' ')[0] : null;
        for (int i = 0; i < s.Invariants.Count; i++)
        {
            var inv = s.Invariants[i];
            if ($"{inv.Actor}.{inv.Name}" != targetInv && $"{inv.Actor}.{inv.Name}@{inv.VerifyName}" != targetInv)
                yield return s with { Invariants = s.Invariants.Where((_, j) => j != i).ToList() };
        }

        for (int e = 0; e < s.EffectList.Count; e++)
        {
            var ef = s.EffectList[e];
            if (claim.Kind is not ("effect_invariant" or "effect_once") || $"{ef.VerifyName}.{ef.Name}" != claim.Subject)
                yield return s with { Effects = s.EffectList.Where((_, j) => j != e).ToList() };
        }

        for (int a = 0; a < s.Actors.Count; a++)
        {
            var actor = s.Actors[a];
            if (s.Actors.Count > 1 && (claim.Kind is not ("invariant" or "lemma" or "effect_invariant" or "effect_once") || actor.Name != claim.Owner))
                yield return s with
                {
                    Actors = s.Actors.Where((_, i) => i != a).ToList(),
                    Invariants = s.Invariants.Where(inv => inv.Actor != actor.Name).ToList(),
                    Effects = s.EffectList.Where(ef => ef.Actor != actor.Name).ToList()
                };
            if (actor.Reentrant)
                yield return s with { Actors = Replace(s.Actors, a, actor with { Reentrant = false }) };
            for (int h = 0; h < actor.Handlers.Count; h++)
            {
                if (actor.Handlers.Count > 1)
                    yield return s with { Actors = Replace(s.Actors, a, actor with { Handlers = actor.Handlers.Where((_, j) => j != h).ToList() }) };
                var hd = actor.Handlers[h];
                if (hd.Reentrant)
                    yield return s with { Actors = Replace(s.Actors, a, actor with { Handlers = Replace(actor.Handlers, h, hd with { Reentrant = false }) }) };
                foreach (var body in ShrinkList(hd.Body))
                    yield return s with { Actors = Replace(s.Actors, a, actor with { Handlers = Replace(actor.Handlers, h, hd with { Body = body }) }) };
            }
        }
    }

    private static IEnumerable<IReadOnlyList<FStmt>> ShrinkList(IReadOnlyList<FStmt> l)
    {
        for (int i = 0; i < l.Count; i++)
        {
            yield return l.Where((_, j) => j != i).ToList();
            if (l[i] is FIf f)
            {
                yield return Splice(l, i, f.Then);
                yield return Splice(l, i, f.Else);
                foreach (var t in ShrinkList(f.Then)) yield return Replace(l, i, f with { Then = t });
                foreach (var e in ShrinkList(f.Else)) yield return Replace(l, i, f with { Else = e });
            }
        }
    }

    private static List<T> Replace<T>(IReadOnlyList<T> l, int i, T v) { var c = l.ToList(); c[i] = v; return c; }

    private static List<FStmt> Splice(IReadOnlyList<FStmt> l, int i, IReadOnlyList<FStmt> with)
    {
        var c = l.Take(i).ToList();
        c.AddRange(with);
        c.AddRange(l.Skip(i + 1));
        return c;
    }

    public static string Report(FuzzFailure f)
        => $"seed {f.Seed}: {f.Break.Detail}\n--- minimized spec ---\n{f.MinimizedSpec}--- runtime trace ---\n{string.Join("\n", f.Break.Trace)}\n";
}
