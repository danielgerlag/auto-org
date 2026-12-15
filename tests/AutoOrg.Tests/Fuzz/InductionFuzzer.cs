using System.Globalization;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Tests.Fuzz;

// ======================================================================================================
// Spec model (structural, so failures can be shrunk)
// ======================================================================================================

internal abstract record FStmt;
internal sealed record FSimple(string Text) : FStmt;
internal sealed record FIf(string Cond, IReadOnlyList<FStmt> Then, IReadOnlyList<FStmt> Else) : FStmt;

internal sealed record FHandler(string Param, string Msg, string From, bool Reentrant, IReadOnlyList<FStmt> Body);

internal sealed record FSpec(
    int Seed,
    string Decls,
    bool ActorReentrant,
    string StateBlock,
    IReadOnlyList<FHandler> Handlers,
    IReadOnlyList<(string Name, string Expr)> Invariants,
    string? Guarantee,
    bool ActorListedAsAgent = false)
{
    public string Render()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"org Fuzz{(uint)Seed} version \"1.0.0\" {{");
        sb.Append(Decls);
        sb.AppendLine($"  {(ActorReentrant ? "reentrant " : "")}actor A keyed_by(id: Id) {{");
        sb.AppendLine($"    state {{ {StateBlock} }}");
        foreach (var h in Handlers)
        {
            sb.AppendLine($"    {(h.Reentrant ? "reentrant " : "")}on {h.Param}: {h.Msg} from {h.From} {{");
            RenderBody(sb, h.Body, 6);
            sb.AppendLine("    }");
        }
        sb.AppendLine("  }");
        // The actor is sometimes (wrongly) listed under `agents:`: membership is by name, so its emits must still be checked.
        if (Guarantee is not null)
            sb.AppendLine($"  domain D {{ {(ActorListedAsAgent ? "agents" : "actors")}: [A] exports: [Out] guarantee G: forall o in Out: {Guarantee} }}");
        if (Invariants.Count > 0)
        {
            sb.AppendLine("  verify V {");
            foreach (var (n, e) in Invariants) sb.AppendLine($"    invariant {n}: always forall a in A: {e}");
            sb.AppendLine("  }");
        }
        sb.AppendLine("}");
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

    private sealed class Scope
    {
        public List<string> Ints = [], Floats = [], Bools = [], Strs = [];
        public string? Tags, Long;
        public Scope Clone() => new() { Ints = [.. Ints], Floats = [.. Floats], Bools = [.. Bools], Strs = [.. Strs], Tags = Tags, Long = Long };
    }

    private bool P(double p) => _r.NextDouble() < p;
    private T Pick<T>(IReadOnlyList<T> l) => l[_r.Next(l.Count)];

    private string Int(Scope s, int d)
    {
        if (d <= 0 || P(0.35))
        {
            if (s.Tags is not null && P(0.08)) return $"size({s.Tags})";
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

    private string Bool(Scope s, int d)
    {
        if (d <= 0 || P(0.3))
        {
            switch (_r.Next(8))
            {
                case 0 when s.Bools.Count > 0: return Pick(s.Bools);
                case 1: return $"({Int(s, 1)} {Pick(Cmp)} {Int(s, 1)})";
                case 2: return $"({(P(0.15) ? Str(s) : Float(s, 1))} {Pick(Cmp)} {Float(s, 1)})";
                case 3: return $"({Str(s)} {(P(0.5) ? "==" : "!=")} {Str(s)})";
                case 4 when s.Tags is not null: return $"({Str(s)} in {s.Tags})";
                case 5 when s.Tags is not null: return P(0.5) ? $"is_empty({s.Tags})" : P(0.5) ? $"({s.Tags} subset_of {{{Str(s)}, {Str(s)}}})" : $"({{{Str(s)}}} subset_of {s.Tags})";
                case 6: return P(0.5) ? "true" : "false";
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

    public FSpec Generate()
    {
        var decls = new StringBuilder();
        decls.AppendLine("  msg M0(id: Id, a: Int, b: Int, f: Float, s: Str, flag: Bool, dv: Double, dc: Decimal)");
        decls.AppendLine("  msg M1(id: Id, a: Int, s: Str, n: Int64)");
        decls.AppendLine("  msg ApprovalGranted(id: Id, role: Str, payload_hash: Hash)");
        decls.AppendLine("  msg Out(v: Int, ok: Bool)");
        decls.AppendLine("  role Boss { sla: 4h on_timeout -> default_reject }");
        decls.AppendLine("  tool T0 { effect: read_only op get(x: Int) -> Int }");
        decls.AppendLine("  tool T1 { effect: external_irreversible op fire(x: Int) -> Str }");
        decls.AppendLine($"  extern fn E0(x: Int) -> Int ensures {Pick(new[] { "result >= x", "result >= 0", "result > x || result == 0", "result <= x + 10", "result != x", "result == x" })}");
        decls.AppendLine("  extern fn E1(x: Int) -> Int ensures result >= 0 && result <= 100");
        decls.AppendLine("  judge J0(t: Str) { questions { risk: noul(\"r\") kind: choice { A: \"a\", B: \"b\" } grade: score [\"lo\", \"mid\", \"hi\"] } }");

        var pq = new Scope { Ints = ["p", "q"] };
        var d0 = new StringBuilder($"  decision D0(p: Int, q: Int) -> Int by table({(P(0.8) ? "first" : "unique")}) {{");
        int rows = _r.Next(1, 4);
        for (int i = 0; i < rows; i++)
        {
            var cond = P(0.3) ? $"p > tunable({Pick(new[] { "50.0", "0.5", "150.0" })}, 0.0..100.0)" : Bool(pq, 1);
            d0.Append($" when {cond} => {Int(pq, 1)}");
        }
        if (P(0.7)) d0.Append($" when true => {Int(pq, 1)}");
        decls.AppendLine(d0.Append(" }").ToString());
        decls.AppendLine($"  decision D1(p: Int) -> Str by table(first) {{ when p > {Pick(IntLits)} => \"A\"{(P(0.6) ? " when true => \"B\"" : "")} }}");
        var weight = Pick(new[] { "0.5", "1.0", "1000000000.0", "10000000000000000.0" });
        decls.AppendLine($"  decision U0(p: Int, q: Float) -> Float by utility {{ {(P(0.5) ? $"require p > {Pick(IntLits)} " : "")}maximize {weight} * linear(p, 0.0..100.0) + 0.5 * linear(q, 0.0..1.0) }}");

        var ints = new[] { "0", "0", "1", "-1", "100" };
        // Defaults are not coerced to the declared type: a whole-number Float/Double default stays an int, and an
        // Int field with a fractional default starts as a double.
        var xDefault = P(0.06) ? Pick(new[] { "1.5", "2.0" }) : Pick(ints);
        var zDefault = P(0.25) ? Pick(new[] { "0", "1" }) : "0.0";
        var wDefault = P(0.2) ? "0" : "0.0";
        var state = $"x: Int = {xDefault} y: Int = {Pick(ints)} z: Float = {zDefault} w: Double = {wDefault} b: Bool = {(P(0.5) ? "true" : "false")} " +
                    $"s: Str = {(P(0.5) ? "\"\"" : "\"A\"")} tags: Set<Str> = {(P(0.7) ? "{}" : "{\"A\"}")}";

        var handlers = new List<FHandler>();
        bool emits = false;
        var used = new HashSet<string>(StringComparer.Ordinal);
        int nh = _r.Next(1, 4);
        for (int i = 0; i < nh; i++)
        {
            var kind = _r.Next(i == 0 ? 2 : 3);
            var scope = new Scope { Ints = ["x", "y"], Floats = ["z", "w"], Bools = ["b"], Strs = ["s", "id"], Tags = "tags" };
            string param, msg, from;
            if (kind == 2) { param = "g"; msg = "ApprovalGranted"; from = "Boss"; scope.Strs.AddRange(["g.role", "g.payload_hash", "g.id"]); }
            else if (kind == 0) { param = "m"; msg = "M0"; from = "Ext"; scope.Ints.AddRange(["m.a", "m.b"]); scope.Floats.AddRange(["m.f", "m.dv", "m.dc"]); scope.Strs.AddRange(["m.s", "m.id"]); scope.Bools.Add("m.flag"); }
            else { param = "m"; msg = "M1"; from = "Ext"; scope.Ints.Add("m.a"); scope.Strs.AddRange(["m.s", "m.id"]); scope.Long = "m.n"; }
            if (!used.Add(msg)) continue; // one handler per message type (the kernel routes to the first match)
            var body = Body(scope, 0, ref emits);
            handlers.Add(new FHandler(param, msg, from, P(0.15), body));
        }

        var st = new Scope { Ints = ["a.x", "a.y"], Floats = ["a.z", "a.w"], Bools = ["a.b"], Strs = ["a.s"], Tags = "a.tags" };
        var invs = new List<(string, string)>();
        int ni = _r.Next(2, 6);
        for (int i = 0; i < ni; i++)
        {
            var e = _r.Next(9) switch
            {
                0 => $"a.x >= {Pick(IntLits)}",
                1 => "a.x <= a.y",
                2 => $"a.b implies (a.x > {Pick(IntLits)})",
                3 => "(\"A\" in a.tags) implies a.b",
                4 => $"(a.s == \"A\") implies (a.y >= {Pick(IntLits)})",
                5 => $"a.z >= {Pick(FloatLits)}",
                6 => $"size(a.tags) <= {_r.Next(0, 3)}",
                7 => $"a.w {Pick(Cmp)} {Pick(FloatLits)}",
                _ => Bool(st, 2)
            };
            invs.Add(($"I{i}", e));
        }

        string? guarantee = null;
        if (emits)
        {
            var o = new Scope { Ints = ["o.v"], Bools = ["o.ok"] };
            guarantee = _r.Next(5) switch
            {
                0 => $"o.v >= {Pick(IntLits)}",
                1 => $"o.ok implies (o.v > {Pick(IntLits)})",
                2 => "o.v != 2147483647",
                3 => "(o.v + 1) > o.v",
                _ => Bool(o, 1)
            };
        }
        return new FSpec(seed, decls.ToString(), P(0.2), state, handlers, invs, guarantee, guarantee is not null && P(0.2));
    }

    private List<FStmt> Body(Scope s, int depth, ref bool emits)
    {
        var list = new List<FStmt>();
        int n = _r.Next(1, depth == 0 ? 7 : 3);
        for (int i = 0; i < n; i++)
        {
            int k = _r.Next(100);
            bool top = depth == 0;
            // Int64 payloads are ints in the int range and longs (computed in doubles) beyond it.
            if (s.Long is not null && P(0.03)) { list.Add(new FSimple($"require {s.Long} {Pick(Cmp)} {Pick(IntLits)}")); continue; }
            if (k < 14) list.Add(new FSimple($"require {Bool(s, 2)}"));
            else if (k < 22) list.Add(new FSimple($"x = {Int(s, 2)}"));
            else if (k < 30) list.Add(new FSimple($"y = {Int(s, 2)}"));
            else if (k < 32) list.Add(new FSimple($"z = {Float(s, 2)}"));
            else if (k < 34) list.Add(new FSimple($"w = {Float(s, 2)}"));
            else if (k < 40) list.Add(new FSimple($"b = {Bool(s, 2)}"));
            else if (k < 43) list.Add(new FSimple($"s = {Str(s)}"));
            else if (k < 49) list.Add(new FSimple($"tags += {Str(s)}"));
            else if (k < 60 && depth < 2)
            {
                var cond = Bool(s, 2);
                var t = Body(s.Clone(), depth + 1, ref emits);
                var e = P(0.6) ? Body(s.Clone(), depth + 1, ref emits) : [];
                list.Add(new FIf(cond, t, e));
            }
            else if (k < 65 && top) { var v = Local("d"); list.Add(new FSimple($"let {v} = decide D0({Int(s, 1)}, {Int(s, 1)}{(P(0.15) ? $", {Int(s, 1)}" : "")})")); s.Ints.Add(v); }
            else if (k < 68 && top) { var v = Local("c"); list.Add(new FSimple($"let {v} = decide D1({Int(s, 1)})")); s.Strs.Add(v); }
            else if (k < 70 && top) { var v = Local("u"); list.Add(new FSimple($"let {v} = decide U0({Int(s, 1)}, {Float(s, 1)})")); s.Floats.Add(v); }
            else if (k < 75 && top)
            {
                var v = Local("j");
                list.Add(new FSimple($"let {v} = judge J0({Str(s)})"));
                s.Floats.AddRange([$"{v}.risk", $"{v}.kind.confidence", $"{v}.grade.score", $"{v}.grade.confidence"]);
                s.Strs.AddRange([$"{v}.kind.value", $"{v}.status"]);
            }
            else if (k < 81 && top) { var v = Local("e"); list.Add(new FSimple($"let {v} = extern {(P(0.6) ? "E0" : "E1")}({Int(s, 1)})")); s.Ints.Add(v); }
            else if (k < 84 && top) { var v = Local("t"); list.Add(new FSimple($"let {v} = call T0.get({Int(s, 1)})")); s.Ints.Add(v); }
            else if (k < 86) list.Add(new FSimple($"call T1.fire({Int(s, 1)})"));
            else if (k < 93) { emits = true; list.Add(new FSimple($"emit Out({Int(s, 2)}, {Bool(s, 1)}) -> External")); }
            else if (k < 96) list.Add(new FSimple($"stash_until {Bool(s, 1)}"));
            else list.Add(new FSimple("request_approval {Boss} on_hash id"));
        }
        return list;
    }

    private string Local(string prefix) => $"{prefix}{_locals++}";
}

// ======================================================================================================
// Concrete executor over the real OrgStepKernel
// ======================================================================================================

internal sealed record FuzzClaim(string Kind, string Subject, string QuantVar, Expr Predicate);

internal sealed record FuzzBreak(FuzzClaim Claim, string Detail, IReadOnlyList<string> Trace);

/// <summary>
/// Executes random message sequences through <see cref="OrgStepKernel"/> the way OrgFabricEngine does: one turn at a
/// time per key, except reentrant turns, which release the actor across pre-commit effects and are rebased onto the
/// latest committed state before resuming. Payloads, judge/extern/tool results and tunable overrides are demonic.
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
    private readonly ActorDecl _actor;
    private readonly IReadOnlyList<FuzzClaim> _claims;
    private readonly Dictionary<string, MsgDecl> _msgs;
    private readonly Dictionary<string, JudgeDecl> _judges;
    private readonly List<(string Key, double Min, double Max)> _tunables = [];

    public FuzzExecutor(OrgSpec spec, IReadOnlyList<FuzzClaim> claims)
    {
        _spec = spec with { Verifications = [] }; // no runtime invariant rollback: proofs must not depend on it
        _actor = spec.Actors.Single();
        _claims = claims;
        _msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _judges = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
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

    private sealed record Suspended(OrgStepKernel.TurnSession Session, NeedPreCommitEffect Need, string Label);

    /// <summary>Runs one random execution; returns the first claim it breaks, if any.</summary>
    public FuzzBreak? Run(int seed, int steps)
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
        var key = r.NextDouble() < 0.5 ? "k1" : "k2";
        var state = ActorInstanceState.CreateInitial(_actor);
        var initialBreak = CheckState(state, "initial state", trace);
        if (initialBreak is not null) return initialBreak;

        var suspended = new List<Suspended>();
        var pending = new Queue<OrgEnvelope>();
        var sent = new List<OrgEnvelope>();
        int envSeq = 0;

        FuzzBreak? Drive(OrgStepKernel.TurnSession session, Func<StepOutcome> first, string label, bool reentrant)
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
                            suspended.Add(new Suspended(session, need, label));
                            trace.Add($"  {label}: suspended at {Describe(need.Effect)}");
                            return null;
                        }
                        var res = EffectResult(r, need.Effect);
                        trace.Add($"  {label}: {Describe(need.Effect)} -> {Fmt(res)}");
                        if (reentrant) session.RebaseState(state);
                        outcome = Step(() => session.Resume(need.ContinuationId, res));
                        continue;
                    case Committed c:
                        state = c.NewState;
                        trace.Add($"  {label}: COMMITTED {Fmt(state.Fields)}{(c.Outbox.OfType<EmitMessageOutbox>().Any() ? " emits " + string.Join("; ", c.Outbox.OfType<EmitMessageOutbox>().Select(e => Fmt(e.Payload))) : "")}");
                        foreach (var e in c.UnstashedToReplay) pending.Enqueue(e);
                        return CheckState(state, label, trace) ?? CheckEmits(c.Outbox, label, trace);
                    case Stashed s:
                        state = s.UpdatedState;
                        trace.Add($"  {label}: stashed");
                        return CheckState(state, label, trace);
                    default:
                        trace.Add($"  {label}: {outcome.GetType().Name}{(outcome is ContractViolation cv ? $" {cv.Code}" : "")}");
                        return null;
                }
            }
            return null;
        }

        for (int step = 0; step < steps * 4 && (step < steps || suspended.Count > 0); step++)
        {
            FuzzBreak? br;
            if (suspended.Count > 0 && (step >= steps || r.NextDouble() < 0.45))
            {
                var f = suspended[r.Next(suspended.Count)];
                suspended.Remove(f);
                var res = EffectResult(r, f.Need.Effect);
                trace.Add($"  {f.Label}: resume {Describe(f.Need.Effect)} -> {Fmt(res)} (rebased onto {Fmt(state.Fields)})");
                f.Session.RebaseState(state);
                br = Drive(f.Session, () => f.Session.Resume(f.Need.ContinuationId, res), f.Label, reentrant: true);
            }
            else
            {
                OrgEnvelope env;
                if (pending.Count > 0 && r.NextDouble() < 0.6) env = pending.Dequeue();
                else if (sent.Count > 0 && r.NextDouble() < 0.05) env = sent[r.Next(sent.Count)];
                else
                {
                    var h = _actor.Handlers[r.Next(_actor.Handlers.Count)];
                    env = new OrgEnvelope($"e{envSeq++}", "c1", h.AllowedSources[0], _actor.Name, h.MsgType, Payload(r, h, key));
                    // Like runtime dispatch: restore declared types; a payload they can't hold never reaches the kernel.
                    try { env = OrgValueTypes.CoerceEnvelope(env, _msgs); }
                    catch (OrgValueTypeException ex)
                    {
                        trace.Add($"ingress rejects {env.MsgType}{Fmt(env.Payload)}: {ex.Message}");
                        continue;
                    }
                    sent.Add(env);
                }
                var handler = _actor.Handlers.First(h => h.MsgType == env.MsgType && h.AllowedSources.Contains(env.Sender));
                var label = $"turn {env.EnvelopeId} {env.MsgType}{Fmt(env.Payload)}";
                trace.Add(label);
                var session = kernel.BeginTurn(_actor, key, state, env);
                br = Drive(session, session.Advance, label, _actor.IsReentrant || handler.IsReentrant);
            }
            if (br is not null) return br;
        }
        return null;
    }

    private FuzzBreak? CheckState(ActorInstanceState state, string at, List<string> trace)
    {
        foreach (var c in _claims.Where(c => c.Kind != "guarantee"))
            if (!Holds(c, state.Fields, out var why))
                return new FuzzBreak(c, $"{c.Subject} breaks after {at}: {why}", [.. trace]);
        return null;
    }

    private FuzzBreak? CheckEmits(IReadOnlyList<OutboxEffect> outbox, string at, List<string> trace)
    {
        foreach (var c in _claims.Where(c => c.Kind == "guarantee"))
            foreach (var e in outbox.OfType<EmitMessageOutbox>().Where(e => e.MsgType == "Out"))
                if (!Holds(c, e.Payload, out var why))
                    return new FuzzBreak(c, $"{c.Subject} breaks on emitted Out{Fmt(e.Payload)} in {at}: {why}", [.. trace]);
        return null;
    }

    private static bool Holds(FuzzClaim c, object value, out string why)
    {
        try
        {
            var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [c.QuantVar] = value };
            var v = ExprEvaluator.Evaluate(c.Predicate, env);
            why = $"evaluates to {Fmt(v)}";
            return ExprEvaluator.ToBool(v);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            why = "evaluation throws: " + ex.Message;
            return false;
        }
    }

    private Dictionary<string, object?> Payload(Random r, ActorHandler h, string key)
    {
        var p = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (h.MsgType == ExternalIngressGuard.ApprovalGrantedMsgType)
        {
            // Exactly what ActorStateCodec.Materialize delivers for a role approval.
            p[_actor.KeyBy?.Name ?? "task_id"] = key;
            p["role"] = h.AllowedSources[0];
            p["payload_hash"] = Pick(r, StrPool);
            return p;
        }
        foreach (var f in _msgs[h.MsgType].Fields)
            p[f.Name] = Value(r, f.TypeName, key);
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
    public int Specs, HarnessErrors, ParseErrors, ProverErrors, ProvedInvariants, ProvedGuarantees, ProvedLemmas, Executions;
    public Dictionary<string, int> Statuses { get; } = new(StringComparer.Ordinal);

    public override string ToString()
        => $"specs={Specs} harnessErrors={HarnessErrors} parseErrors={ParseErrors} proverErrors={ProverErrors} provedInvariants={ProvedInvariants} " +
           $"provedLemmas={ProvedLemmas} provedGuarantees={ProvedGuarantees} executions={Executions} " +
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

    /// <summary>What the prover claims for <paramref name="spec"/>: proven invariants, their lemmas, and guarantees.</summary>
    public static List<FuzzClaim> Claims(OrgSpec spec, InductionReport report)
    {
        var claims = new List<FuzzClaim>();
        var invs = spec.Verifications.SelectMany(v => v.Invariants).ToDictionary(i => $"A.{i.Name}", StringComparer.Ordinal);
        foreach (var o in report.Obligations.Where(o => o.Holds))
        {
            if (o.Kind == "invariant" && invs.TryGetValue(o.Subject, out var inv))
            {
                claims.Add(new FuzzClaim("invariant", o.Subject, inv.QuantifierVar, inv.Predicate));
                foreach (var l in o.SuggestedLemmas ?? [])
                {
                    var parts = l.Split(' ', 5); // "forall <v> in A: <expr>"
                    claims.Add(new FuzzClaim("lemma", $"{o.Subject} lemma `{l}`", parts[1], AorgParser.ParseExpression(parts[4])));
                }
            }
            else if (o.Kind == "guarantee")
            {
                var g = spec.Domains.SelectMany(d => d.ContractList).First(c => c.Kind == DomainContract.GuaranteeKind);
                claims.Add(new FuzzClaim("guarantee", o.Subject, g.QuantifierVar, g.Predicate));
            }
        }
        return claims;
    }

    public static FuzzBreak? Search(OrgSpec spec, List<FuzzClaim> claims, int seed, int runs, int steps, ref int executions)
    {
        for (int i = 0; i < runs; i++)
        {
            executions++;
            var b = new FuzzExecutor(spec, claims).Run(HashCode.Combine(seed, i), steps);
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
                stats.ProvedLemmas += result.Claims.Count(c => c.Kind == "lemma");
                stats.ProvedGuarantees += result.Claims.Count(c => c.Kind == "guarantee");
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

    /// <summary>Greedily removes handlers, invariants and statements while the prover still claims and the runtime still breaks.</summary>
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
        for (int h = 0; h < s.Handlers.Count && s.Handlers.Count > 1; h++)
            yield return s with { Handlers = s.Handlers.Where((_, i) => i != h).ToList() };
        var target = claim.Kind == "guarantee" ? null : claim.Subject[2..].Split(' ')[0];
        for (int i = 0; i < s.Invariants.Count; i++)
            if (s.Invariants[i].Name != target)
                yield return s with { Invariants = s.Invariants.Where((_, j) => j != i).ToList() };
        if (s.Guarantee is not null && claim.Kind != "guarantee")
            yield return s with { Guarantee = null };
        if (s.ActorReentrant) yield return s with { ActorReentrant = false };
        for (int h = 0; h < s.Handlers.Count; h++)
        {
            var hd = s.Handlers[h];
            if (hd.Reentrant) yield return s with { Handlers = Replace(s.Handlers, h, hd with { Reentrant = false }) };
            foreach (var body in ShrinkList(hd.Body))
                yield return s with { Handlers = Replace(s.Handlers, h, hd with { Body = body }) };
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
