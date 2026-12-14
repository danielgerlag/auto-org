using System.Globalization;
using System.Runtime.CompilerServices;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Auto-derives finite, region-complete value domains for every nondeterministic input the verifiers enumerate
/// (message payload fields, judge outputs, extern and tool returns).
/// <para>
/// A dataflow pass over the whole spec (handlers, decisions, invariants, temporals, extern `ensures`) groups values
/// that flow into each other (assignments, emit arguments, decision arguments, judge outputs, comparisons, arithmetic)
/// into equivalence classes and collects every literal and tunable endpoint each class is compared against.
/// Each domain then contains one representative per region between those constants plus the constants themselves,
/// so no comparison in the spec can distinguish a value the checker did not try. Values listed in `verify.bounds`
/// are merged in (they can add representatives but never remove derived ones); `AutoDomains: {false}` restores the
/// legacy "bounds only" behavior for explicitly bounded fields.
/// </para>
/// </summary>
public sealed class ValueDomains
{
    public const string AutoDomainsBound = "AutoDomains";

    private static readonly ConditionalWeakTable<OrgSpec, ConditionalWeakTable<VerifyDecl, ValueDomains>> Cache = new();

    public static ValueDomains For(OrgSpec spec, VerifyDecl verify) =>
        Cache.GetValue(spec, _ => new ConditionalWeakTable<VerifyDecl, ValueDomains>())
            .GetValue(verify, v => new ValueDomains(spec, v));

    private readonly OrgSpec _spec;
    private readonly VerifyDecl _verify;
    private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<double>> _nums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _strs = new(StringComparer.Ordinal);
    // Literals that only flow into a class (assignments, emit args, defaults). They matter only when the class is
    // compared against another class, because then equality between the two can hinge on them.
    private readonly Dictionary<string, SortedSet<double>> _flowNums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _flowStrs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _relational = new(StringComparer.Ordinal);
    private readonly HashSet<double> _tunableValues = [];
    private readonly HashSet<string> _approx = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Decision, string Param), SortedSet<string>> _paramJudges = new();
    private readonly Dictionary<string, DecisionDecl> _decisions;
    private readonly Dictionary<string, string> _derived = new(StringComparer.Ordinal);
    private readonly List<string> _notes = [];
    private readonly object _lock = new();

    /// <summary>True unless the verify block sets `AutoDomains: {false}`.</summary>
    public bool AutoDerive { get; }

    /// <summary>
    /// Whether any expression reads a `.status` member. When nothing does, judge cells with `status = "Uncertain"` are
    /// indistinguishable from the matching `Ok` cells and can be skipped.
    /// </summary>
    public bool JudgeStatusObserved { get; private set; }

    /// <summary>Human-readable approximation notes produced while deriving domains.</summary>
    public IReadOnlyList<string> Notes { get { lock (_lock) return _notes.ToList(); } }

    /// <summary>Every domain handed out so far, keyed by its origin (e.g. `msg:Order.amount`).</summary>
    public IReadOnlyDictionary<string, string> DerivedDomains
    {
        get { lock (_lock) return new Dictionary<string, string>(_derived, StringComparer.Ordinal); }
    }

    private ValueDomains(OrgSpec spec, VerifyDecl verify)
    {
        _spec = spec;
        _verify = verify;
        _decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        AutoDerive = !(verify.Bounds.TryGetValue(AutoDomainsBound, out var ad) && ad.Count > 0 && !ExprEvaluator.ToBool(ad[0]));
        if (!AutoDerive)
            _notes.Add("AutoDomains disabled: explicitly bounded fields use only the listed `bounds` values, so the result only holds for those values.");
        Analyze();
    }

    // ---------------------------------------------------------------- public domain queries

    private readonly Dictionary<string, object> _memo = new(StringComparer.Ordinal);

    private T Memo<T>(string key, Func<T> compute) where T : class
    {
        lock (_lock)
        {
            if (_memo.TryGetValue(key, out var hit)) return (T)hit;
            var v = compute();
            _memo[key] = v;
            return v;
        }
    }

    public IReadOnlyList<object> MessageFieldDomain(MsgDecl msg, FieldDecl f) =>
        Memo($"msg|{msg.Name}|{f.Name}|{f.TypeName}", () => ComputeMessageFieldDomain(msg, f));

    public IReadOnlyList<object> ExternReturnDomain(ExternFnDecl? ext, string fnName) =>
        Memo($"ext|{fnName}", () => ComputeExternReturnDomain(ext, fnName));

    public IReadOnlyList<object> ToolReturnDomain(string toolName, string opName, string returnType) =>
        Memo($"tool|{toolName}|{opName}|{returnType}", () => ComputeToolReturnDomain(toolName, opName, returnType));

    /// <summary>
    /// Representative probabilities for a judge output (`question` or `question.confidence`): every interior threshold
    /// reachable through dataflow (locals, decision params, state fields) plus the midpoint of every region between them.
    /// </summary>
    public IReadOnlyList<double> JudgeProbabilitySamples(string judgeName, string path, string legacyMemberName) =>
        Memo($"judge|{judgeName}|{path}|{legacyMemberName}", () => ComputeJudgeProbabilitySamples(judgeName, path, legacyMemberName));

    private IReadOnlyList<object> ComputeMessageFieldDomain(MsgDecl msg, FieldDecl f)
    {
        var key = $"msg:{msg.Name}.{f.Name}";
        var byName = UserBound(f.Name);
        var byType = UserBound(f.TypeName);
        IReadOnlyList<object> result;
        switch (f.TypeName)
        {
            case "Int":
            case "Float":
                result = Numeric(key, f.TypeName, Concat(byName, byType));
                break;
            case "Str":
                result = Strings(key, Concat(byName, byType), $"{f.Name}_val");
                break;
            default:
                if (byName is not null) result = byName;
                else if (byType is not null) result = byType;
                else if (f.TypeName == "Bool") result = [false, true];
                else if (_spec.Enums.FirstOrDefault(e => e.Name == f.TypeName) is { Values.Count: > 0 } en) result = en.Values.Cast<object>().ToList();
                // Same defaults as the TLA+ emitter's `Ids` / `Hashes` constants.
                else if (f.TypeName == "Id") result = ["K1"];
                else if (f.TypeName == "Hash") result = ["H1", "H2"];
                else result = [$"{f.Name}_val"];
                break;
        }
        Record(key, result);
        return result;
    }

    private IReadOnlyList<object> ComputeExternReturnDomain(ExternFnDecl? ext, string fnName)
    {
        var key = $"extret:{fnName}";
        // Bounds on an extern/tool return state the external system's contract (like `ensures`), so they are used as-is.
        var user = UserBound(fnName);
        var type = ext?.ReturnType ?? "Str";
        IReadOnlyList<object> result = user ?? type switch
        {
            "Int" or "Float" => Numeric(key, type, []),
            "Bool" => [false, true],
            "Str" => Strings(key, [], "extern_ok"),
            _ => ["extern_ok"]
        };
        Record(key, result);
        return result;
    }

    private IReadOnlyList<object> ComputeToolReturnDomain(string toolName, string opName, string returnType)
    {
        var key = $"toolret:{toolName}.{opName}";
        var user = UserBound(opName);
        IReadOnlyList<object> result = user ?? returnType switch
        {
            "Int" or "Float" => Numeric(key, returnType, []),
            "Bool" => [false, true],
            "Str" => Strings(key, ["Passed", "Failed"], $"{opName}_other"),
            _ => ["Passed", "Failed"]
        };
        Record(key, result);
        return result;
    }

    private IReadOnlyList<double> ComputeJudgeProbabilitySamples(string judgeName, string path, string legacyMemberName)
    {
        var consts = new SortedSet<double>();
        foreach (var c in OrgModelChecker.CollectProbabilityCuts(legacyMemberName, _spec)) consts.Add(c);
        if (_nums.TryGetValue(Find($"judge:{judgeName}.{path}"), out var flowed))
            foreach (var c in flowed)
                if (c is >= 0.0 and <= 1.0) consts.Add(c);

        var cuts = new SortedSet<double>(consts) { 0.0, 1.0 };
        var sorted = cuts.ToList();
        var samples = new SortedSet<double>();
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            var mid = Math.Round((sorted[i] + sorted[i + 1]) / 2.0, 4);
            if (mid > sorted[i] && mid < sorted[i + 1]) samples.Add(mid);
        }
        // Exact threshold values are their own region for `>=` vs `>`; tunable thresholds are already swept at
        // min/default/max by the decision envelope, so only literal thresholds add an exact sample.
        foreach (var c in consts)
            if (!_tunableValues.Contains(c)) samples.Add(c);
        var result = samples.Count >= 2 ? samples.ToList() : [0.02, 0.50, 0.98];
        Record($"judge:{judgeName}.{path}", result.Cast<object>().ToList());
        return result;
    }

    // ---------------------------------------------------------------- domain construction

    private IReadOnlyList<object>? UserBound(string name) =>
        _verify.Bounds.TryGetValue(name, out var vals) && vals.Count > 0 ? vals : null;

    private static List<object> Concat(IReadOnlyList<object>? a, IReadOnlyList<object>? b) =>
        (a ?? []).Concat(b ?? []).ToList();

    /// <summary>Constants that split a class's value space (compared literals, plus flowed literals when relational).</summary>
    private (SortedSet<double> Nums, SortedSet<string> Strs) ConstsOf(string key)
    {
        var root = Find(key);
        var nums = new SortedSet<double>(_nums.GetValueOrDefault(root) ?? []);
        var strs = new SortedSet<string>(_strs.GetValueOrDefault(root) ?? [], StringComparer.Ordinal);
        if (_relational.Contains(root))
        {
            nums.UnionWith(_flowNums.GetValueOrDefault(root) ?? []);
            strs.UnionWith(_flowStrs.GetValueOrDefault(root) ?? []);
        }
        return (nums, strs);
    }

    private IReadOnlyList<object> Numeric(string key, string type, IReadOnlyList<object> user)
    {
        if (!AutoDerive && user.Count > 0) return user;
        var root = Find(key);
        var consts = ConstsOf(key).Nums;
        if (_approx.Contains(root))
            AddNote($"Domain for '{key}' flows through arithmetic; its boundary representatives are approximate. Add `bounds` values for critical sums/differences if they matter.");

        var vals = new List<object>();
        if (type == "Int")
        {
            var pts = new SortedSet<long>();
            foreach (var c in consts)
            {
                pts.Add(ClampToInt(Math.Floor(c)));
                pts.Add(ClampToInt(Math.Ceiling(c)));
            }
            var reps = new SortedSet<long>();
            if (pts.Count == 0) { reps.Add(0); reps.Add(1); }
            else
            {
                var p = pts.ToList();
                reps.Add(p[0] - 1);
                for (int i = 0; i < p.Count; i++)
                {
                    reps.Add(p[i]);
                    if (i + 1 < p.Count && p[i] + 1 < p[i + 1]) reps.Add(p[i] + 1);
                }
                reps.Add(p[^1] + 1);
            }
            foreach (var u in user)
                if (ExprEvaluator.IsNumeric(u)) reps.Add(ClampToInt(ExprEvaluator.ToDouble(u)));
            vals.AddRange(reps.Where(r => r is >= int.MinValue and <= int.MaxValue).Select(r => (object)(int)r));
        }
        else
        {
            var reps = new SortedSet<double>();
            if (consts.Count == 0) { reps.Add(0.0); reps.Add(1.0); }
            else
            {
                var p = consts.ToList();
                reps.Add(Math.Round(p[0] - 0.01, 6));
                for (int i = 0; i < p.Count; i++)
                {
                    reps.Add(p[i]);
                    if (i + 1 < p.Count) reps.Add(Math.Round((p[i] + p[i + 1]) / 2.0, 6));
                }
                reps.Add(Math.Round(p[^1] + 0.01, 6));
            }
            foreach (var u in user)
                if (ExprEvaluator.IsNumeric(u)) reps.Add(ExprEvaluator.ToDouble(u));
            vals.AddRange(reps.Select(r => (object)r));
        }
        return vals;
    }

    private IReadOnlyList<object> Strings(string key, IReadOnlyList<object> user, string otherValue)
    {
        if (!AutoDerive && user.Count > 0) return user;
        var consts = ConstsOf(key).Strs;
        var set = new SortedSet<string>(consts, StringComparer.Ordinal);
        foreach (var u in user) set.Add(u.ToString() ?? "");
        if (_relational.Contains(Find(key)))
        {
            // Values compared with each other need shared "other" values so both equal and unequal pairs exist.
            set.Add(SharedOtherA);
            set.Add(SharedOtherB);
        }
        else if (set.All(consts.Contains))
        {
            // Always keep one value that no comparison in the spec singles out ("any other string").
            set.Add(otherValue);
        }
        return set.Cast<object>().ToList();
    }

    private const string SharedOtherA = "str_a";
    private const string SharedOtherB = "str_b";

    private static long ClampToInt(double d) => (long)Math.Clamp(d, int.MinValue + 1.0, int.MaxValue - 1.0);

    private void Record(string key, IReadOnlyList<object> values)
    {
        var rendered = "{" + string.Join(", ", values.Select(v => v switch
        {
            string str => $"\"{str}\"",
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            _ => v?.ToString() ?? "null"
        })) + "}";
        lock (_lock) _derived[key] = rendered;
    }

    private void AddNote(string note)
    {
        lock (_lock)
            if (!_notes.Contains(note)) _notes.Add(note);
    }

    // ---------------------------------------------------------------- union-find

    private string Find(string k)
    {
        if (!_parent.TryGetValue(k, out var p)) { _parent[k] = k; return k; }
        if (p == k) return k;
        var r = Find(p);
        _parent[k] = r;
        return r;
    }

    private void Union(string a, string b)
    {
        var ra = Find(a);
        var rb = Find(b);
        if (ra == rb) return;
        // Deterministic root choice keeps derived domains stable across runs.
        if (string.CompareOrdinal(ra, rb) > 0) (ra, rb) = (rb, ra);
        _parent[rb] = ra;
        if (_nums.Remove(rb, out var nb)) { if (!_nums.TryGetValue(ra, out var na)) _nums[ra] = nb; else na.UnionWith(nb); }
        if (_strs.Remove(rb, out var sb)) { if (!_strs.TryGetValue(ra, out var sa)) _strs[ra] = sb; else sa.UnionWith(sb); }
        if (_flowNums.Remove(rb, out var fnb)) { if (!_flowNums.TryGetValue(ra, out var fna)) _flowNums[ra] = fnb; else fna.UnionWith(fnb); }
        if (_flowStrs.Remove(rb, out var fsb)) { if (!_flowStrs.TryGetValue(ra, out var fsa)) _flowStrs[ra] = fsb; else fsa.UnionWith(fsb); }
        if (_approx.Remove(rb)) _approx.Add(ra);
        if (_relational.Remove(rb)) _relational.Add(ra);
    }

    private void UnionAll(IEnumerable<string> classes)
    {
        string? first = null;
        foreach (var c in classes)
        {
            if (first is null) { first = c; Find(c); }
            else Union(first, c);
        }
    }

    /// <summary>Records the class value at which `info` (a signed, offset view of the class) equals the constant `k`.</summary>
    private void AddSolved(string cls, object k, Info info, double offset)
    {
        if (ExprEvaluator.IsNumeric(k)) AddConst(cls, info.Solve(ExprEvaluator.ToDouble(k), offset));
        else AddConst(cls, k);
    }

    private void AddConst(string cls, object? value, double offset = 0.0, bool flow = false)
    {
        var root = Find(cls);
        var strs = flow ? _flowStrs : _strs;
        var nums = flow ? _flowNums : _nums;
        switch (value)
        {
            case bool:
            case null:
                break;
            case string s:
                if (!strs.TryGetValue(root, out var ss)) strs[root] = ss = new SortedSet<string>(StringComparer.Ordinal);
                ss.Add(s);
                break;
            default:
                if (!ExprEvaluator.IsNumeric(value)) break;
                if (!nums.TryGetValue(root, out var ns)) nums[root] = ns = [];
                ns.Add(Math.Round(ExprEvaluator.ToDouble(value) - offset, 9));
                break;
        }
    }

    // ---------------------------------------------------------------- dataflow analysis

    private sealed class Ctx
    {
        public string? Actor;
        public string? HandlerKey;
        public string? MsgParam;
        public string? MsgType;
        public string? KeyField;
        public HashSet<string> StateFields = new(StringComparer.Ordinal);
        public Dictionary<string, string> Locals = new(StringComparer.Ordinal);
        public Dictionary<string, string> JudgeLocals = new(StringComparer.Ordinal);
        public string? Decision;
        public HashSet<string> DecisionParams = new(StringComparer.Ordinal);
        public string? QuantVar;
        public string? QuantActor;
        public string? Extern;
        public HashSet<string> ExternParams = new(StringComparer.Ordinal);
    }

    private sealed class Info
    {
        public List<string> Classes { get; } = [];
        public List<object> Consts { get; } = [];
        // The expression's value is `(Negated ? -c : c) + offset` for a class value `c`.
        public List<double> Offsets { get; set; } = [0.0];
        public bool Negated { get; set; }
        public bool Approx { get; set; }

        /// <summary>Class value at which this expression equals <paramref name="k"/>.</summary>
        public double Solve(double k, double offset) => Negated ? offset - k : k - offset;
    }

    private void Analyze()
    {
        foreach (var actor in _spec.Actors)
        {
            foreach (var sf in actor.StateFields)
                foreach (var k in Collect(sf.DefaultValue, new Ctx()).Consts)
                    AddConst($"state:{actor.Name}.{sf.Name}", k, flow: true);

            for (int hi = 0; hi < actor.Handlers.Count; hi++)
            {
                var h = actor.Handlers[hi];
                var ctx = new Ctx
                {
                    Actor = actor.Name,
                    HandlerKey = $"{actor.Name}#{hi}",
                    MsgParam = h.ParamName,
                    MsgType = h.MsgType,
                    KeyField = actor.KeyBy?.Name,
                    StateFields = actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal)
                };
                AnalyzeStmts(h.Body, ctx);
            }
        }

        foreach (var dec in _spec.Decisions)
        {
            var ctx = new Ctx { Decision = dec.Name, DecisionParams = dec.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal) };
            foreach (var row in dec.Rows)
            {
                Walk(row.Condition, ctx);
                foreach (var c in Collect(row.Result, ctx).Consts) AddConst($"dres:{dec.Name}", c, flow: true);
            }
            if (dec.Utility is not null)
            {
                foreach (var hc in dec.Utility.HardConstraints) Walk(hc, ctx);
                foreach (var term in dec.Utility.Terms)
                {
                    var info = Collect(term.ValueExpr, ctx);
                    foreach (var cls in info.Classes)
                    {
                        AddConst(cls, term.MinVal);
                        AddConst(cls, term.MaxVal);
                    }
                }
            }
        }

        var actorNames = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var a in _verify.Invariants.Concat(_verify.Temporals))
        {
            var ctx = new Ctx { QuantVar = a.QuantifierVar, QuantActor = actorNames.ContainsKey(a.TargetCollection) ? a.TargetCollection : null };
            Walk(a.Predicate, ctx);
        }

        foreach (var ext in _spec.ExternFunctions)
        {
            if (ext.Ensures is null) continue;
            var ctx = new Ctx { Extern = ext.Name, ExternParams = ext.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal) };
            Walk(ext.Ensures, ctx);
        }
    }

    private void AnalyzeStmts(IReadOnlyList<ActorStmt> stmts, Ctx c)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt r: Walk(r.Condition, c); break;
                case StashUntilStmt su: Walk(su.Condition, c); break;
                case AssignStmt a:
                {
                    string target;
                    if (c.StateFields.Contains(a.TargetField)) target = $"state:{c.Actor}.{a.TargetField}";
                    else
                    {
                        c.JudgeLocals.Remove(a.TargetField);
                        if (!c.Locals.TryGetValue(a.TargetField, out target!))
                            c.Locals[a.TargetField] = target = $"local:{c.HandlerKey}.{a.TargetField}";
                    }
                    Walk(a.Value, c);
                    Flow(target, Collect(a.Value, c));
                    break;
                }
                case LetJudgeStmt lj:
                    foreach (var arg in lj.Args) Walk(arg, c);
                    c.Locals.Remove(lj.VarName);
                    c.JudgeLocals[lj.VarName] = lj.JudgeName;
                    break;
                case LetDecideStmt ld:
                {
                    if (_decisions.TryGetValue(ld.DecisionName, out var dec))
                    {
                        for (int i = 0; i < dec.Params.Count && i < ld.Args.Count; i++)
                        {
                            var arg = ld.Args[i];
                            var pname = dec.Params[i].Name;
                            if (arg is IdentExpr id && c.JudgeLocals.TryGetValue(id.Name, out var jn))
                            {
                                if (!_paramJudges.TryGetValue((dec.Name, pname), out var set))
                                    _paramJudges[(dec.Name, pname)] = set = new SortedSet<string>(StringComparer.Ordinal);
                                set.Add(jn);
                            }
                            else
                            {
                                Walk(arg, c);
                                Flow($"dparam:{dec.Name}.{pname}", Collect(arg, c));
                            }
                        }
                    }
                    c.JudgeLocals.Remove(ld.VarName);
                    c.Locals[ld.VarName] = $"dres:{ld.DecisionName}";
                    break;
                }
                case LetExternStmt le:
                {
                    var ext = _spec.ExternFunctions.FirstOrDefault(f => f.Name == le.ExternName);
                    for (int i = 0; i < le.Args.Count; i++)
                    {
                        Walk(le.Args[i], c);
                        if (ext is not null && i < ext.Params.Count)
                            Flow($"extparam:{ext.Name}.{ext.Params[i].Name}", Collect(le.Args[i], c));
                    }
                    c.JudgeLocals.Remove(le.VarName);
                    c.Locals[le.VarName] = $"extret:{le.ExternName}";
                    break;
                }
                case LetCallStmt lc:
                    foreach (var arg in lc.Args) Walk(arg, c);
                    if (lc.VarName is not null)
                    {
                        c.JudgeLocals.Remove(lc.VarName);
                        c.Locals[lc.VarName] = $"toolret:{lc.ToolName}.{lc.OpName}";
                    }
                    break;
                case EmitStmt em:
                {
                    var mdecl = _spec.Messages.FirstOrDefault(m => m.Name == em.MsgType);
                    for (int i = 0; i < em.Args.Count; i++)
                    {
                        Walk(em.Args[i], c);
                        if (mdecl is not null && i < mdecl.Fields.Count)
                            Flow($"msg:{mdecl.Name}.{mdecl.Fields[i].Name}", Collect(em.Args[i], c));
                    }
                    break;
                }
                case RequestApprovalStmt ra:
                    Walk(ra.RolesExpr, c);
                    Walk(ra.PayloadHashExpr, c);
                    break;
                case AppendMemoryStmt am: Walk(am.EntryExpr, c); break;
                case CurateMemoryStmt cm: Walk(cm.EntryExpr, c); break;
                case IfStmt ifs:
                    Walk(ifs.Condition, c);
                    AnalyzeStmts(ifs.ThenBranch, c);
                    AnalyzeStmts(ifs.ElseBranch, c);
                    break;
            }
        }
    }

    /// <summary>`target = value`: the target's class joins the value's classes and inherits literal constants.</summary>
    private void Flow(string target, Info value)
    {
        Find(target);
        foreach (var cls in value.Classes) Union(target, cls);
        if (value.Classes.Count == 0)
            foreach (var k in value.Consts) AddConst(target, k, flow: true);
        if (value.Approx || value.Negated || value.Offsets.Any(o => o != 0.0)) _approx.Add(Find(target));
    }

    private List<string> Resolve(Expr e, Ctx c)
    {
        var members = new List<string>();
        var cur = e;
        while (cur is MemberExpr m)
        {
            members.Insert(0, m.Member);
            cur = m.Target;
        }
        if (cur is not IdentExpr id) return [];
        var root = id.Name;
        string Suffix(int skip) => string.Concat(members.Skip(skip).Select(x => "." + x));

        if (c.MsgParam is not null && root == c.MsgParam)
            return members.Count == 0 ? [] : [$"msg:{c.MsgType}.{members[0]}{Suffix(1)}"];
        if (c.JudgeLocals.TryGetValue(root, out var judge))
            return members.Count == 0 ? [] : [$"judge:{judge}.{members[0]}{Suffix(1)}"];
        if (c.Locals.TryGetValue(root, out var local))
            return [local + Suffix(0)];
        if (c.QuantVar is not null && root == c.QuantVar)
            return members.Count == 0 || c.QuantActor is null ? [] : [$"state:{c.QuantActor}.{members[0]}{Suffix(1)}"];
        if (c.Actor is not null && c.StateFields.Contains(root))
            return [$"state:{c.Actor}.{root}{Suffix(0)}"];
        if (c.Decision is not null && c.DecisionParams.Contains(root))
        {
            if (members.Count > 0 && _paramJudges.TryGetValue((c.Decision, root), out var judges))
                return judges.Select(j => $"judge:{j}.{members[0]}{Suffix(1)}").ToList();
            return [$"dparam:{c.Decision}.{root}{Suffix(0)}"];
        }
        if (c.Extern is not null)
        {
            if (root == "result") return [$"extret:{c.Extern}{Suffix(0)}"];
            if (c.ExternParams.Contains(root)) return [$"extparam:{c.Extern}.{root}{Suffix(0)}"];
        }
        return [];
    }

    private static bool IsComparison(string op) => op is "<" or "<=" or ">" or ">=" or "==" or "!=";

    /// <summary>Value-flow summary of an expression: which classes it carries and which literal constants it contains.</summary>
    private Info Collect(Expr e, Ctx c)
    {
        var info = new Info();
        switch (e)
        {
            case LiteralExpr lit:
                if (lit.Value is not null) info.Consts.Add(lit.Value);
                break;
            case TunableExpr t:
                info.Consts.Add(t.MinVal);
                info.Consts.Add(t.DefaultVal);
                info.Consts.Add(t.MaxVal);
                _tunableValues.Add(Math.Clamp(t.MinVal, 0, 1));
                _tunableValues.Add(Math.Clamp(t.DefaultVal, 0, 1));
                _tunableValues.Add(Math.Clamp(t.MaxVal, 0, 1));
                break;
            case IdentExpr or MemberExpr:
            {
                if (e is MemberExpr { Member: "status" }) JudgeStatusObserved = true;
                var classes = Resolve(e, c);
                if (classes.Count > 0) info.Classes.AddRange(classes);
                else if (e is IdentExpr id && id.Name != c.KeyField && !c.JudgeLocals.ContainsKey(id.Name))
                    info.Consts.Add(id.Name); // bare enum/role symbol
                break;
            }
            case UnaryExpr { Op: "-" } neg:
            {
                var inner = Collect(neg.Operand, c);
                info.Classes.AddRange(inner.Classes);
                info.Consts.AddRange(inner.Consts.Select(k => ExprEvaluator.IsNumeric(k) ? -ExprEvaluator.ToDouble(k) : k));
                info.Negated = !inner.Negated;
                info.Offsets = inner.Offsets.Select(o => -o).ToList();
                info.Approx = inner.Approx;
                break;
            }
            case UnaryExpr u:
                Walk(u.Operand, c);
                break;
            case BinaryExpr { Op: "+" or "-" } b:
            {
                var l = Collect(b.Left, c);
                var r = Collect(b.Right, c);
                UnionAll(l.Classes.Concat(r.Classes));
                info.Classes.AddRange(l.Classes);
                info.Classes.AddRange(r.Classes);
                var lNums = l.Consts.Where(ExprEvaluator.IsNumeric).Select(ExprEvaluator.ToDouble).ToList();
                var rNums = r.Consts.Where(ExprEvaluator.IsNumeric).Select(ExprEvaluator.ToDouble).ToList();
                double sign = b.Op == "+" ? 1.0 : -1.0;
                if (l.Classes.Count > 0 && r.Classes.Count == 0 && rNums.Count > 0)
                {
                    // (±x + o) ± k
                    info.Negated = l.Negated;
                    info.Offsets = l.Offsets.SelectMany(o => rNums.Select(k => o + sign * k)).Distinct().ToList();
                }
                else if (r.Classes.Count > 0 && l.Classes.Count == 0 && lNums.Count > 0)
                {
                    // k + (±x + o)  or  k - (±x + o)
                    info.Negated = b.Op == "+" ? r.Negated : !r.Negated;
                    info.Offsets = r.Offsets.SelectMany(o => lNums.Select(k => k + sign * o)).Distinct().ToList();
                }
                else if (l.Classes.Count == 0 && r.Classes.Count == 0)
                    info.Consts.AddRange(lNums.SelectMany(x => rNums.Select(y => (object)(x + sign * y))));
                else
                    info.Approx = true;
                info.Approx |= l.Approx || r.Approx;
                break;
            }
            case BinaryExpr b:
                Walk(b, c);
                break;
            case CallExpr call:
            {
                var args = call.Args.Select(a => Collect(a, c)).ToList();
                foreach (var a in call.Args) Walk(a, c);
                switch (call.FuncName)
                {
                    case "min" or "max" or "abs":
                    {
                        var classes = args.SelectMany(a => a.Classes).ToList();
                        UnionAll(classes);
                        foreach (var cls in classes)
                            foreach (var k in args.SelectMany(a => a.Consts)) AddConst(cls, k);
                        info.Classes.AddRange(classes);
                        if (classes.Count == 0) info.Consts.AddRange(args.SelectMany(a => a.Consts));
                        info.Approx = call.FuncName == "abs" || args.Any(a => a.Approx);
                        break;
                    }
                    case "is_empty" or "non_empty" or "not_empty":
                        foreach (var cls in args.SelectMany(a => a.Classes)) AddConst(cls, "");
                        break;
                }
                break;
            }
            case SetLiteralExpr set:
                foreach (var el in set.Elements)
                {
                    var ei = Collect(el, c);
                    info.Classes.AddRange(ei.Classes);
                    info.Consts.AddRange(ei.Consts);
                }
                break;
        }
        return info;
    }

    /// <summary>Visits every comparison inside a boolean/value expression and records its constants per class.</summary>
    private void Walk(Expr e, Ctx c)
    {
        switch (e)
        {
            case BinaryExpr b when IsComparison(b.Op):
            {
                var l = Collect(b.Left, c);
                var r = Collect(b.Right, c);
                UnionAll(l.Classes.Concat(r.Classes));
                if (l.Classes.Count > 0 && r.Classes.Count > 0) _relational.Add(Find(l.Classes[0]));
                foreach (var cls in l.Classes)
                    foreach (var k in r.Consts)
                        foreach (var o in l.Offsets) AddSolved(cls, k, l, o);
                foreach (var cls in r.Classes)
                    foreach (var k in l.Consts)
                        foreach (var o in r.Offsets) AddSolved(cls, k, r, o);
                if ((l.Approx || r.Approx) && l.Classes.Concat(r.Classes).FirstOrDefault() is { } any)
                    _approx.Add(Find(any));
                break;
            }
            case BinaryExpr { Op: "in" or "subset_of" } b:
            {
                var l = Collect(b.Left, c);
                var r = Collect(b.Right, c);
                // Element and collection values share a domain: literals added to the set must be tried as elements.
                UnionAll(l.Classes.Concat(r.Classes));
                if (l.Classes.Count > 0 && r.Classes.Count > 0) _relational.Add(Find(l.Classes[0]));
                foreach (var cls in l.Classes)
                    foreach (var k in r.Consts) AddConst(cls, k);
                foreach (var cls in r.Classes)
                    foreach (var k in l.Consts) AddConst(cls, k);
                break;
            }
            case BinaryExpr { Op: "+" or "-" }:
                Collect(e, c);
                break;
            case BinaryExpr b:
                Walk(b.Left, c);
                Walk(b.Right, c);
                break;
            case UnaryExpr u:
                Walk(u.Operand, c);
                break;
            case CallExpr:
                Collect(e, c);
                break;
            case SetLiteralExpr set:
                foreach (var el in set.Elements) Walk(el, c);
                break;
            case MemberExpr { Member: "status" }:
                JudgeStatusObserved = true;
                break;
        }
    }
}
