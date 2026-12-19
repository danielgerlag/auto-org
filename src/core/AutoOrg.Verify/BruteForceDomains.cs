using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>The finite value sets the TLA+ emitter enumerates for nondeterministic inputs.</summary>
public interface ITlaValueDomains
{
    IReadOnlyList<object> MessageFieldDomain(MsgDecl msg, FieldDecl f, string? targetActor = null);
    IReadOnlyList<object> RoleTaskFieldDomain(RoleTaskDecl task, RoleTaskResponseFieldDecl f);
    IReadOnlyList<object> ExternReturnDomain(ExternFnDecl? ext, string fnName);
    IReadOnlyList<object> ToolReturnDomain(string toolName, string opName, string returnType);
    IReadOnlyList<double> JudgeProbabilitySamples(string judgeName, string path, string legacyMemberName);
    IReadOnlyList<double> TunableDomain(string decisionName, int index, TunableExpr tunable);
}

/// <summary>
/// Wide value domains for the TLA+ emitter that don't depend on <see cref="ValueDomains"/>' dataflow derivation, so
/// model checking with them is an independent oracle for the derived domains: a violation found with these domains in
/// a spec the derived-domain check passed is a false pass. Per declared type (<see cref="Level"/> 0 is the widest):
/// <list type="bullet">
/// <item>`Int`: -3..3 (level 1: -2..2, level 2: -1..1, level 3: 0), every numeric literal of the spec rounded down and up
/// with its ±1 neighbours, and at level 0 (unless left out) the int32 edges min+1, min+2, max-1 and max.</item>
/// <item>`Float`: multiples of 0.25 in -2..2 (level 1: of 0.5; level 2: of 0.5 in -1..1; level 3: 0), and every numeric
/// literal with its ±0.001 neighbours (only values TLA+'s milli-units hold exactly).</item>
/// <item>`Str`: "", "a", "b", "ab", "ba", "abc", "aaaa" (fewer at higher levels), every string literal, and a string of
/// each length a non-negative integer literal ±1 names (up to <see cref="MaxStringLength"/>).</item>
/// <item>`Bool`: both; enums: every value; `Hash`: H1, H2, H3; judge probabilities: multiples of 0.1 (level 1: 0.25,
/// level 2+: 0.5) plus every literal in [0, 1] and its ±0.001 neighbours.</item>
/// </list>
/// The domains stay inside the verified scope, like the random-execution oracle's draws: `Id` fields range over the
/// verified key universe, a field an actor is keyed by keeps the checker's key universe (each key has its own
/// world-input budget and cost accrues across keys), `bounds` values are added to every field type except under
/// `AutoDomains: {false}`, where explicitly bounded fields take only their bounds, and bounded extern/tool results
/// take only their bounds.
/// </summary>
public sealed class BruteForceDomains : ITlaValueDomains
{
    public const int MaxLevel = 3;
    public const int MaxStringLength = 2048;
    private const int FloatScale = 1000;

    private readonly OrgSpec _spec;
    private readonly VerifyDecl _verify;
    private readonly bool _boundsOnly;
    private readonly SortedSet<double> _numLits = [];
    private readonly SortedSet<string> _strLits = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keyFields = new(StringComparer.Ordinal);

    /// <summary>0 is the widest; each level drops values so larger specs still fit (see <see cref="Fitting"/>).</summary>
    public int Level { get; }

    /// <summary>Whether `Int` domains include the int32 edges (TLC stops with an error when arithmetic on them overflows).</summary>
    public bool Int32Edges { get; }

    public BruteForceDomains(OrgSpec spec, VerifyDecl verify, int level = 0, bool int32Edges = true)
    {
        if (level is < 0 or > MaxLevel) throw new ArgumentOutOfRangeException(nameof(level));
        _spec = spec;
        _verify = verify;
        Level = level;
        Int32Edges = int32Edges;
        _boundsOnly = verify.Bounds.TryGetValue(ValueDomains.AutoDomainsBound, out var ad) && ad.Count > 0 && !ExprEvaluator.ToBool(ad[0]);
        foreach (var a in spec.Actors)
        {
            if (a.KeyBy is { } k && k.TypeName != "Id") _keyFields.Add(k.Name);
            foreach (var sf in a.StateFields) Scan(sf.DefaultValue);
            foreach (var h in a.Handlers) ScanStmts(h.Body);
        }
        foreach (var d in spec.Decisions)
        {
            foreach (var r in d.Rows) { Scan(r.Condition); Scan(r.Result); }
            if (d.Utility is null) continue;
            foreach (var c in d.Utility.HardConstraints) Scan(c);
            foreach (var t in d.Utility.Terms) { Scan(t.ValueExpr); _numLits.Add(t.MinVal); _numLits.Add(t.MaxVal); }
        }
        foreach (var e in spec.ExternFunctions) Scan(e.Ensures);
        foreach (var rt in spec.RoleTaskDecls)
        {
            foreach (var rf in rt.ResponseFields) Scan(rf.DefaultValue);
            Scan(rt.AuthorizesWhen);
        }
        foreach (var p in verify.Invariants.Concat(verify.Temporals)) Scan(p.Predicate);
        foreach (var effect in verify.EffectList) Scan(effect.Predicate);
    }

    /// <summary>
    /// The widest level at which every enumerated set (world payloads, agent emit payloads, judge cells) has at most
    /// <paramref name="maxProduct"/> elements, at <paramref name="minLevel"/> or above; null if none does.
    /// </summary>
    public static BruteForceDomains? Fitting(OrgSpec spec, VerifyDecl verify, int maxProduct, int minLevel = 0, bool int32Edges = true)
    {
        for (int level = minLevel; level <= MaxLevel; level++)
        {
            var d = new BruteForceDomains(spec, verify, level, int32Edges);
            if (d.LargestProduct() <= maxProduct) return d;
        }
        return null;
    }

    /// <summary>The size of the largest set of payloads or judge cells the emitter enumerates with these domains.</summary>
    public long LargestProduct()
    {
        static long Times(long a, long b) => b > 0 && a > long.MaxValue / b ? long.MaxValue : a * b;
        var msgs = _spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        long largest = 1;
        long Product(MsgDecl m, string? targetActor) => m.Fields.Aggregate(1L, (acc, f) => Times(acc, Math.Max(1, MessageFieldDomain(m, f, targetActor).Count)));
        foreach (var w in _verify.ExternalEmits)
            if (msgs.TryGetValue(w.MsgType, out var m)) largest = Math.Max(largest, Product(m, w.TargetActor));
        foreach (var ag in _spec.Agents)
            foreach (var route in ag.Emits)
                if (msgs.TryGetValue(route.MsgType, out var m))
                    foreach (var tgt in route.Targets)
                        largest = Math.Max(largest, Product(m, tgt));
        foreach (var rt in _spec.RoleTaskDecls)
            largest = Math.Max(largest, rt.ResponseFields.Aggregate(1L, (acc, f) => Times(acc, Math.Max(1, RoleTaskFieldDomain(rt, f).Count))));
        foreach (var j in _spec.Judges)
        {
            long cells = 2;
            foreach (var q in j.Questions)
            {
                cells = Times(cells, q switch
                {
                    NoulQuestion nq => JudgeProbabilitySamples(j.Name, nq.Name, nq.Name).Count,
                    ChoiceQuestion cq => Times(cq.Options.Count, JudgeProbabilitySamples(j.Name, $"{cq.Name}.confidence", "confidence").Count),
                    ScoreQuestion sq => Times(Math.Max(1, sq.Levels.Count), JudgeProbabilitySamples(j.Name, $"{sq.Name}.confidence", "confidence").Count),
                    _ => 2
                });
            }
            largest = Math.Max(largest, cells);
        }
        return largest;
    }

    public IReadOnlyList<object> MessageFieldDomain(MsgDecl msg, FieldDecl f, string? targetActor = null)
    {
        var user = UserBound(f.Name).Concat(UserBound(f.TypeName)).Concat(UserBound(ValueDomains.QualifiedBound(msg.Name, f.Name))).ToList();
        if (f.TypeName == "Id")
            return UserBound(f.Name) is { Count: > 0 } byName ? byName : UserBound("Id") is { Count: > 0 } ids ? ids : ["K1"];
        bool isTargetKey = targetActor is not null
            ? _spec.Actors.Any(a => a.Name == targetActor && a.KeyBy is { } k && k.TypeName != "Id" && k.Name == f.Name && k.TypeName == f.TypeName)
            : _keyFields.Contains(f.Name);
        if (isTargetKey)
            return ValueDomains.For(_spec, _verify).MessageFieldDomain(msg, f, targetActor);
        if (_boundsOnly && user.Count > 0) return Representable(user, f.TypeName);
        var wide = Values(f.TypeName) ?? [$"{f.Name}_val"];
        return Merge(wide, Representable(user, f.TypeName));
    }

    public IReadOnlyList<object> RoleTaskFieldDomain(RoleTaskDecl task, RoleTaskResponseFieldDecl f)
    {
        var user = UserBound($"{task.Name}.{f.Name}").Concat(UserBound(f.Name)).Concat(UserBound(f.TypeName)).ToList();
        if (_boundsOnly && user.Count > 0) return Representable(user, f.TypeName);
        var wide = Values(f.TypeName) ?? [$"{f.Name}_val"];
        return Merge(wide, Representable(user, f.TypeName));
    }

    public IReadOnlyList<double> TunableDomain(string decisionName, int index, TunableExpr tunable)
    {
        var pts = new SortedSet<double> { tunable.MinVal, tunable.MaxVal };
        if (tunable.DefaultVal >= tunable.MinVal && tunable.DefaultVal <= tunable.MaxVal)
            pts.Add(tunable.DefaultVal);
        foreach (var c in _numLits)
            if (c > tunable.MinVal && c < tunable.MaxVal) pts.Add(c);
        var p = pts.ToList();
        var reps = new SortedSet<double>(pts);
        for (int i = 0; i + 1 < p.Count; i++)
        {
            var mid = p[i] + (p[i + 1] - p[i]) / 2.0;
            if (mid > p[i] && mid < p[i + 1]) reps.Add(mid);
        }
        if (tunable.DefaultVal < tunable.MinVal || tunable.DefaultVal > tunable.MaxVal)
            reps.Add(tunable.DefaultVal);
        return reps.ToList();
    }

    public IReadOnlyList<object> ExternReturnDomain(ExternFnDecl? ext, string fnName)
    {
        if (UserBound(fnName) is { Count: > 0 } pinned) return pinned;
        return Values(ext?.ReturnType ?? "Str") ?? ["extern_ok"];
    }

    public IReadOnlyList<object> ToolReturnDomain(string toolName, string opName, string returnType)
    {
        if (UserBound(opName) is { Count: > 0 } pinned) return pinned;
        if (returnType == "Str") return Merge(["Passed", "Failed"], Values("Str")!);
        return Values(returnType) ?? ["Passed", "Failed"];
    }

    public IReadOnlyList<double> JudgeProbabilitySamples(string judgeName, string path, string legacyMemberName)
    {
        double step = Level switch { 0 => 0.1, 1 => 0.25, _ => 0.5 };
        var set = new SortedSet<double>();
        for (int i = 0; i * step <= 1.0 + 1e-9; i++) set.Add(Math.Round(i * step, 3));
        foreach (var c in _numLits.Where(c => c is >= 0.0 and <= 1.0))
            foreach (var v in new[] { c - 0.001, c, c + 0.001 })
                if (v is >= 0.0 and <= 1.0 && ExactMilli(Math.Round(v, 9)) is double x) set.Add(x);
        return set.ToList();
    }

    /// <summary>The wide values of a declared type, or null for types the bounded engines treat as opaque.</summary>
    private List<object>? Values(string type)
    {
        switch (type)
        {
            case "Int":
            case "Int64":
            {
                int r = MaxLevel - Level;
                var set = new SortedSet<long>();
                for (long i = -r; i <= r; i++) set.Add(i);
                foreach (var c in _numLits)
                    foreach (var b in new[] { Math.Floor(c), Math.Ceiling(c) })
                        for (long d = -1; d <= 1; d++)
                            if (b + d is >= int.MinValue and <= int.MaxValue ||
                                type == "Int64" && b + d >= long.MinValue && b + d < (double)long.MaxValue)
                                set.Add((long)(b + d));
                // TLC can't parse the literal -2147483648, so the lower edge stops one above int.MinValue.
                if (Level == 0 && Int32Edges) set.UnionWith([int.MinValue + 1L, int.MinValue + 2L, int.MaxValue - 1L, int.MaxValue]);
                return set.Select(v => v is >= int.MinValue and <= int.MaxValue ? (object)(int)v : v).ToList();
            }
            case "Float":
            case "Double":
            case "Decimal":
            {
                var (step, max) = Level switch { 0 => (0.25, 2.0), 1 => (0.5, 2.0), 2 => (0.5, 1.0), _ => (1.0, 0.0) };
                var set = new SortedSet<double>();
                for (double v = -max; v <= max + 1e-9; v += step) set.Add(Math.Round(v, 3));
                foreach (var c in _numLits)
                    foreach (var v in new[] { c - 0.001, c, c + 0.001 })
                        if (ExactMilli(v) is double x) set.Add(x);
                return set.Select(v => (object)v).ToList();
            }
            case "Str":
            {
                string[] baseline = Level switch
                {
                    0 => ["", "a", "b", "ab", "ba", "abc", "aaaa"],
                    1 => ["", "a", "b", "ab", "abc"],
                    2 => ["", "a", "ab"],
                    _ => [""]
                };
                var set = new SortedSet<string>(baseline, StringComparer.Ordinal);
                set.UnionWith(_strLits);
                foreach (var c in _numLits.Where(c => c >= 0 && c == Math.Floor(c)))
                    for (var n = (long)c - 1; n <= (long)c + 1; n++)
                        if (n is >= 0 and <= MaxStringLength && !set.Any(s => s.Length == n)) set.Add(new string('x', (int)n));
                return set.Cast<object>().ToList();
            }
            case "Bool":
                return [false, true];
            case "Hash":
                return Merge(["H1", "H2", "H3"], UserBound("Hash"));
            case "Id":
                return UserBound("Id") is { Count: > 0 } ids ? ids.ToList() : ["K1"];
            default:
                if (OrgFile.IsFileType(type))
                    return [OrgFile.Synthetic(1), OrgFile.Synthetic(2)];
                if (OrgFile.IsFileListType(type))
                    return [new List<object?>(), new List<object?> { OrgFile.Synthetic(1) }];
                return _spec.Enums.FirstOrDefault(e => e.Name == type) is { Values.Count: > 0 } en ? en.Values.Cast<object>().ToList() : null;
        }
    }

    /// <summary>The value in milli-units' exact precision, or null when TLA+ can't hold it exactly.</summary>
    private static double? ExactMilli(double v)
    {
        if (!double.IsFinite(v)) return null;
        var rounded = Math.Round(v, 3);
        if (Math.Abs(rounded - v) > 1e-9 * Math.Max(1, Math.Abs(v))) return null;
        return Math.Abs(rounded * FloatScale) <= int.MaxValue ? rounded : null;
    }

    /// <summary>Listed values TLA+ can hold exactly (others are left out: a subset of the verified scope stays sound).</summary>
    private static List<object> Representable(IEnumerable<object> values, string type) => values.Where(v => type switch
    {
        "Int" or "Int64" => ExprEvaluator.IsNumeric(v) && ExprEvaluator.ToDouble(v) is var d && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue,
        "Float" or "Double" or "Decimal" => ExprEvaluator.IsNumeric(v) && ExactMilli(ExprEvaluator.ToDouble(v)) is not null,
        _ => true
    }).ToList();

    private static List<object> Merge(IEnumerable<object> a, IEnumerable<object>? b)
    {
        var result = a.ToList();
        foreach (var v in b ?? [])
            if (!result.Any(x => Equals(x, v) || string.Equals(Convert.ToString(x, CultureInfo.InvariantCulture), Convert.ToString(v, CultureInfo.InvariantCulture), StringComparison.Ordinal)))
                result.Add(v);
        return result;
    }

    private IReadOnlyList<object> UserBound(string name) =>
        _verify.Bounds.TryGetValue(name, out var vals) ? vals : [];

    private void ScanStmts(IEnumerable<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt r: Scan(r.Condition); break;
                case StashUntilStmt su: Scan(su.Condition); break;
                case AssignStmt a: Scan(a.Value); break;
                case LetJudgeStmt lj: foreach (var x in lj.Args) Scan(x); break;
                case LetDecideStmt ld: foreach (var x in ld.Args) Scan(x); break;
                case LetExternStmt le: foreach (var x in le.Args) Scan(x); break;
                case LetCallStmt lc: foreach (var x in lc.Args) Scan(x); break;
                case EmitStmt em: foreach (var x in em.Args) Scan(x); break;
                case AssignRoleTaskStmt rt:
                    foreach (var x in rt.Args) Scan(x);
                    Scan(rt.RolesExpr);
                    Scan(rt.PayloadHashExpr);
                    break;
                case IfStmt i: Scan(i.Condition); ScanStmts(i.ThenBranch); ScanStmts(i.ElseBranch); break;
            }
        }
    }

    private void Scan(Expr? e)
    {
        switch (e)
        {
            case LiteralExpr { Value: string s }: _strLits.Add(s); break;
            case LiteralExpr { Value: { } v } when v is not bool && ExprEvaluator.IsNumeric(v): _numLits.Add(ExprEvaluator.ToDouble(v)); break;
            case TunableExpr t: _numLits.Add(t.MinVal); _numLits.Add(t.DefaultVal); _numLits.Add(t.MaxVal); break;
            // The parser reads `-40` as a negation of the literal 40.
            case UnaryExpr { Op: "-", Operand: LiteralExpr { Value: { } nv } } when nv is not bool && ExprEvaluator.IsNumeric(nv):
                _numLits.Add(-ExprEvaluator.ToDouble(nv));
                _numLits.Add(ExprEvaluator.ToDouble(nv));
                break;
            case UnaryExpr u: Scan(u.Operand); break;
            case BinaryExpr b: Scan(b.Left); Scan(b.Right); break;
            case CallExpr c: foreach (var a in c.Args) Scan(a); break;
            case MemberExpr m: Scan(m.Target); break;
            case SetLiteralExpr set: foreach (var x in set.Elements) Scan(x); break;
        }
    }
}
