using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

/// <summary>`Real` is an IEEE-754 double (runtime `double`); `Int` a 32-bit runtime `int`.</summary>
/// <remarks>`Int` values are 32-bit two's-complement bit-vectors; `Real` values are IEEE-754 doubles.</remarks>
internal enum SSort { Bool, Int, Real, Str, Set, Record, Unsupported }

/// <summary>
/// The mathematical value of an `Int` expression, as a DAG over 32-bit leaves. It equals the signed value of the
/// bit-vector term on every execution that does not abort (checked `+`/`-` overflow aborts the turn), so linear
/// claims over mathematical integers can avoid relating bit-vector arithmetic to integer arithmetic. Building it adds
/// nothing to the script; <see cref="CorrelationKeyProver"/> materializes it on demand.
/// </summary>
internal abstract class IntShadow
{
    public sealed class Leaf(string bv) : IntShadow { public string Bv { get; } = bv; }
    public sealed class Const(long value) : IntShadow { public long Value { get; } = value; }
    public sealed class Op(string op, IntShadow left, IntShadow right) : IntShadow
    {
        public string Operator { get; } = op;
        public IntShadow Left { get; } = left;
        public IntShadow Right { get; } = right;
    }
    /// <summary>Unchecked negation: <c>-int.MinValue == int.MinValue</c>.</summary>
    public sealed class Neg(string bv, IntShadow operand) : IntShadow
    {
        public string Bv { get; } = bv;
        public IntShadow Operand { get; } = operand;
    }
    public sealed class Ite(string condition, IntShadow then, IntShadow @else) : IntShadow
    {
        public string Condition { get; } = condition;
        public IntShadow Then { get; } = then;
        public IntShadow Else { get; } = @else;
    }

    public static IntShadow Of(SVal v) => v.Shadow ?? new Leaf(v.Term);
}

/// <summary>A symbolic `.aorg` runtime value: an SMT term plus its sort (sets carry a cardinality term).</summary>
internal sealed class SVal
{
    public SSort Sort { get; }
    public string Term { get; }
    public string? Card { get; }
    public IReadOnlyDictionary<string, SVal>? Fields { get; }
    // A floating-point term can also stand for a boxed Int32 when the kernel has not coerced it.
    public bool MayBeInt { get; private init; }
    /// <summary>For `Int` values: the mathematical value (see <see cref="IntShadow"/>); null for a 32-bit leaf.</summary>
    public IntShadow? Shadow { get; private init; }

    private SVal(SSort sort, string term, string? card, IReadOnlyDictionary<string, SVal>? fields)
    {
        Sort = sort;
        Term = term;
        Card = card;
        Fields = fields;
    }

    public static SVal Bool(string term) => new(SSort.Bool, term, null, null);
    public static SVal Int(string term, IntShadow? shadow = null) => new SVal(SSort.Int, term, null, null) { MayBeInt = true, Shadow = shadow };
    public static SVal Real(string term, bool mayBeInt = false) => new SVal(SSort.Real, term, null, null) { MayBeInt = mayBeInt };
    public static SVal Str(string term) => new(SSort.Str, term, null, null);
    public static SVal Set(string arr, string card) => new(SSort.Set, arr, card, null);
    public static SVal Record(IReadOnlyDictionary<string, SVal> fields) => new(SSort.Record, "<record>", null, fields);
    /// <summary>A value the encoding cannot represent faithfully; reading it makes the obligation unsupported.</summary>
    public static SVal Unsupported(string reason) => new(SSort.Unsupported, reason, null, null);
}

/// <summary>Raised when a construct cannot be encoded soundly; the affected obligation is reported as unsupported, never as proved.</summary>
public sealed class EncodingUnsupportedException(string message) : Exception(message);

internal static class Smt
{
    /// <summary>
    /// Strings are an uninterpreted sort: the encoding only needs equality (and set membership). Each literal is a
    /// distinct constant; values produced by unmodelled string functions are fresh. This avoids the (incomplete)
    /// string theory entirely and keeps queries decidable.
    /// </summary>
    public const string StrSort = "AStr";
    public const string EmptySet = "((as const (Array AStr Bool)) false)";

    public static string SortName(SSort s) => s switch
    {
        SSort.Bool => "Bool",
        SSort.Int => Bv,
        SSort.Real => Fp,
        SSort.Str => StrSort,
        SSort.Set => "(Array AStr Bool)",
        SSort.Record => throw new EncodingUnsupportedException("records have no SMT sort"),
        _ => throw new EncodingUnsupportedException("value of a type the encoding does not model")
    };

    /// <summary>
    /// `double.TryParse` of a string (as ExprEvaluator.ToDouble does): whether it yields a finite double, and which.
    /// String literals are axiomatised exactly (<see cref="SmtScript.Lit"/>); other strings parse arbitrarily.
    /// </summary>
    public const string Parses = "num!parses";
    public const string Parsed = "num!parsed";
    public const string Length = "str!length";

    /// <summary>Runtime numbers are IEEE-754 doubles (int32 arithmetic is exact in them; overflow aborts the turn).</summary>
    public const string Fp = "(_ FloatingPoint 11 53)";
    public const string PosInf = "(_ +oo 11 53)";

    /// <summary>True iff <paramref name="d"/> is neither NaN nor ±∞ (equivalent to <c>!(isNaN || isInfinite)</c>).</summary>
    public static string IsFinite(string d) => $"(fp.lt (fp.abs {d}) {PosInf})";

    /// <summary>The exact double <paramref name="d"/> as an SMT-LIB floating-point literal (bit pattern).</summary>
    public static string Num(double d)
    {
        long bits = BitConverter.DoubleToInt64Bits(d);
        var sign = (bits >> 63) & 1;
        var exp = Convert.ToString((bits >> 52) & 0x7FF, 2).PadLeft(11, '0');
        var sig = Convert.ToString(bits & 0xFFFFFFFFFFFFFL, 2).PadLeft(52, '0');
        return $"(fp #b{sign} #b{exp} #b{sig})";
    }

    public static string Int(long v) => $"(_ bv{(uint)(int)v} 32)";

    /// <summary>An int converted to double (exact for 32-bit ints).</summary>
    /// <summary>An int converted to double: exact, since a signed 32-bit value always fits in a double.</summary>
    public static string IntToFp(string intTerm) => $"((_ to_fp 11 53) RNE {intTerm})";

    public const string Bv = "(_ BitVec 32)";
    public static readonly string Zero = Int(0);
    public static string Sign(string t) => $"((_ extract 31 31) {t})";

    public static string And(params string[] xs)
    {
        var parts = xs.Where(x => x != "true").ToList();
        if (parts.Any(p => p == "false")) return "false";
        return parts.Count switch { 0 => "true", 1 => parts[0], _ => "(and " + string.Join(" ", parts) + ")" };
    }

    public static string Or(IEnumerable<string> xs)
    {
        var parts = xs.Where(x => x != "false").ToList();
        if (parts.Any(p => p == "true")) return "true";
        return parts.Count switch { 0 => "false", 1 => parts[0], _ => "(or " + string.Join(" ", parts) + ")" };
    }

    public static string Or(params string[] xs) => Or((IEnumerable<string>)xs);
    public static string Not(string x) => x switch { "true" => "false", "false" => "true", _ => $"(not {x})" };
    public static string Implies(string a, string b) => a == "true" ? b : a == "false" ? "true" : $"(=> {a} {b})";
    public static string Ite(string c, string a, string b) => c == "true" ? a : c == "false" ? b : a == b ? a : $"(ite {c} {a} {b})";

    /// <summary>Exact SMT-LIB real for a double (the shortest round-trip decimal, or the exact binary rational).</summary>
    public static string Real(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) throw new EncodingUnsupportedException($"non-finite numeric literal {d}");
        var abs = Math.Abs(d);
        string text;
        var r = abs.ToString("R", CultureInfo.InvariantCulture);
        if (!r.Contains('E', StringComparison.OrdinalIgnoreCase))
        {
            text = r.Contains('.') ? r : r + ".0";
        }
        else
        {
            // abs = mantissa * 2^exp exactly.
            long bits = BitConverter.DoubleToInt64Bits(abs);
            int rawExp = (int)((bits >> 52) & 0x7FF);
            long mantissa = bits & 0xFFFFFFFFFFFFFL;
            if (rawExp == 0) rawExp++; else mantissa |= 1L << 52;
            int exp = rawExp - 1075;
            var m = new System.Numerics.BigInteger(mantissa);
            text = exp >= 0
                ? (m << exp).ToString(CultureInfo.InvariantCulture) + ".0"
                : $"(/ {m.ToString(CultureInfo.InvariantCulture)}.0 {(System.Numerics.BigInteger.One << -exp).ToString(CultureInfo.InvariantCulture)}.0)";
        }
        return d < 0 ? $"(- {text})" : text;
    }

}

/// <summary>Accumulates SMT-LIB declarations and assertions for one solver block.</summary>
internal sealed class SmtScript
{
    private readonly StringBuilder _pending = new($"(declare-sort {Smt.StrSort} 0)\n");
    private readonly StringBuilder _history = new();
    private readonly HashSet<string> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _literals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _numericStrings = new(StringComparer.Ordinal);
    private bool _lengthDeclared;
    private int _counter;

    /// <summary>True once the script references IEEE-754 floating-point values or operations.</summary>
    public bool UsesFp { get; private set; }

    public void MarkUsesFp() => UsesFp = true;

    /// <summary>String literals and their (pairwise distinct) constants.</summary>
    public IReadOnlyDictionary<string, string> Literals => _literals;
    public bool UsesStringLength => _lengthDeclared;
    public IReadOnlySet<string> NumericStrings => _numericStrings;

    /// <summary>Lazily declares string-to-double parsing UFs and emits axioms for all string literals seen so far.</summary>
    public void EnsureStrNum(string term)
    {
        if (!_numericStrings.Add(term) || _numericStrings.Count != 1) return;
        UsesFp = true;
        _pending.Append($"(declare-fun {Smt.Parses} ({Smt.StrSort}) Bool)\n(declare-fun {Smt.Parsed} ({Smt.StrSort}) {Smt.Fp})\n");
        foreach (var (value, name) in _literals)
            AppendStrNumAxiom(value, name);
    }

    private void AppendStrNumAxiom(string value, string name)
    {
        _pending.Append(double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? $"(assert ({Smt.Parses} {name}))\n(assert (= ({Smt.Parsed} {name}) {Smt.Num(parsed)}))\n"
            : $"(assert (not ({Smt.Parses} {name})))\n");
    }

    public string StringLength(string term)
    {
        if (!_lengthDeclared)
        {
            _lengthDeclared = true;
            _pending.AppendLine($"(declare-fun {Smt.Length} ({Smt.StrSort}) {Smt.Bv})");
            foreach (var (value, name) in _literals)
                Assert($"(= ({Smt.Length} {name}) {Smt.Int(value.Length)})");
        }
        var length = $"({Smt.Length} {term})";
        Assert($"(bvsge {length} {Smt.Zero})");
        Assert($"(= (= {length} {Smt.Zero}) (= {term} {Lit("")}))");
        return length;
    }

    public string Lit(string value)
    {
        if (_literals.TryGetValue(value, out var name)) return name;
        name = $"str!{_literals.Count}";
        _pending.Append($"(declare-const {name} {Smt.StrSort})\n");
        foreach (var other in _literals.Values)
            _pending.Append($"(assert (not (= {name} {other})))\n");
        if (_numericStrings.Count > 0)
            AppendStrNumAxiom(value, name);
        if (_lengthDeclared)
            Assert($"(= ({Smt.Length} {name}) {Smt.Int(value.Length)})");
        _literals[value] = name;
        return name;
    }

    public string Fresh(string hint, string sort)
    {
        if (sort == Smt.Fp) UsesFp = true;
        var name = $"{Sanitize(hint)}!{_counter++}";
        _pending.Append("(declare-const ").Append(name).Append(' ').Append(sort).AppendLine(")");
        return name;
    }

    public bool DeclareGlobal(string name, string sort)
    {
        if (!_globals.Add(name)) return false;
        if (sort == Smt.Fp) UsesFp = true;
        _pending.Append("(declare-const ").Append(name).Append(' ').Append(sort).AppendLine(")");
        return true;
    }

    // Hashes are deterministic for each typed tuple, but need not be injective.
    public SVal EffectHash(IReadOnlyList<SVal> args)
    {
        if (args.FirstOrDefault()?.Sort != SSort.Str || args.Any(a => a.Sort is not (SSort.Str or SSort.Int or SSort.Bool)))
            throw new EncodingUnsupportedException("effect_hash requires an operation name and scalar arguments");
        var name = "effect_hash!" + string.Join("_", args.Select(a => a.Sort));
        if (_globals.Add(name))
            _pending.AppendLine($"(declare-fun {name} ({string.Join(" ", args.Select(a => Smt.SortName(a.Sort)))}) {Smt.StrSort})");
        return SVal.Str($"({name} {string.Join(" ", args.Select(a => a.Term))})");
    }

    public void Assert(string term)
    {
        if (term == "true") return;
        _pending.Append("(assert ").Append(term).AppendLine(")");
    }

    /// <summary>Binds <paramref name="term"/> to a fresh named constant to keep terms small.</summary>
    public string Define(string hint, string sort, string term)
    {
        if (IsSimple(term)) return term;
        var name = Fresh(hint, sort);
        Assert($"(= {name} {term})");
        return name;
    }

    public string Flush()
    {
        var s = _pending.ToString();
        _history.Append(s);
        _pending.Clear();
        return s;
    }

    /// <summary>Returns the complete SMT-LIB2 script accumulated so far (both flushed and pending).</summary>
    public string Snapshot() => _pending.Length == 0 ? _history.ToString() : _history.ToString() + _pending;

    private static bool IsSimple(string term) => !term.Contains(' ', StringComparison.Ordinal);

    private static string Sanitize(string hint)
    {
        var sb = new StringBuilder();
        foreach (var c in hint)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' ? c : '_');
        if (sb.Length == 0 || char.IsAsciiDigit(sb[0])) sb.Insert(0, 'v');
        return sb.ToString();
    }
}

/// <summary>One `emit` reached during symbolic execution, guarded by its path condition.</summary>
/// <param name="IllTyped">Why the emitted payload does not match the declared message fields (null when it does).</param>
internal sealed record EmitSite(string MsgType, IReadOnlyDictionary<string, SVal> Payload, string PathCondition, IReadOnlyList<string> Targets, int Ordinal, string? IllTyped = null);
internal sealed record EffectSite(LetCallStmt Call, ToolOpDecl Op, IReadOnlyList<SVal> Arguments, string PathCondition);
/// <param name="Arguments">The request's evaluated arguments (judge evidence, extern or tool arguments), in order.</param>
internal sealed record ReplayInput(string Path, ActorStmt Statement, SVal? Result, IReadOnlyList<SVal>? Arguments = null);
/// <summary>An `if`, `require` or `stash_until` condition: when it is reached and holds (<paramref name="Holds"/>) or fails.</summary>
internal sealed record BranchSite(ActorStmt Statement, string Holds, string Fails);

/// <summary>
/// A numeric comparison met during encoding: its `.aorg` expression, the two operand terms (32-bit bit-vectors when
/// <paramref name="IsInt"/>, IEEE doubles otherwise) and the condition under which it is evaluated.
/// </summary>
internal sealed record ComparisonSite(BinaryExpr Expr, string Left, string Right, bool IsInt, string Evaluated);

internal sealed class SymState
{
    public Dictionary<string, SVal> Fields { get; init; } = new(StringComparer.Ordinal);
    // null value = local defined on only some paths (unusable after the merge)
    public Dictionary<string, SVal?> Locals { get; init; } = new(StringComparer.Ordinal);
    // Reentrancy bookkeeping mirroring OrgStepKernel's _preSuspendFieldWrites / _preSuspendSetAdds.
    public Dictionary<string, string> Written { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, SVal> WrittenValue { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<SetAdd>> Adds { get; init; } = new(StringComparer.Ordinal);

    public SymState Clone() => new()
    {
        Fields = new(Fields, StringComparer.Ordinal),
        Locals = new(Locals, StringComparer.Ordinal),
        Written = new(Written, StringComparer.Ordinal),
        WrittenValue = new(WrittenValue, StringComparer.Ordinal),
        Adds = Adds.ToDictionary(kv => kv.Key, kv => new List<SetAdd>(kv.Value), StringComparer.Ordinal)
    };
}

internal sealed record SetAdd(string Element, string Condition);

internal sealed class HandlerRun
{
    public required SymState Final { get; init; }
    public required List<EmitSite> Emits { get; init; }
    public required List<EffectSite> Effects { get; init; }
    public required List<(string Label, SVal Value)> Observables { get; init; }
    public required List<ReplayInput> ReplayInputs { get; init; }
    public List<BranchSite> Branches { get; init; } = [];
    /// <summary>True for executions the encoding does not model faithfully; no property is claimed for them.</summary>
    public required string Untrusted { get; init; }
    public required string Aborts { get; init; }
}

/// <summary>
/// Encodes `.aorg` expressions and handler bodies into SMT-LIB2, mirroring <see cref="OrgStepKernel"/> /
/// <see cref="ExprEvaluator"/> semantics. Every approximation is an over-approximation of runtime behaviour:
/// values the runtime would reject (evaluation errors, failed `require`/`ensures`, which roll the turn back and
/// therefore trivially preserve state predicates) are either pruned or replaced by unconstrained fresh values.
/// </summary>
internal sealed class SymbolicEncoder
{
    private const double EqEpsilon = 1e-9;
    private readonly OrgSpec _spec;
    private readonly SmtScript _s;
    private readonly Dictionary<string, DecisionDecl> _decisions;
    private readonly Dictionary<string, JudgeDecl> _judges;
    private readonly Dictionary<string, ExternFnDecl> _externs;
    private readonly Dictionary<string, ToolDecl> _tools;
    private readonly Dictionary<string, MsgDecl> _messages;

    /// <summary>Use z3's `(_ map and)` array extension instead of a quantifier for `subset_of`.</summary>
    private readonly bool _arrayMaps;

    /// <summary>
    /// Encode utility scores as the unrounded weighted sum of their clamped terms instead of an arbitrary double.
    /// Only for searches whose models are hints (domain boundary probes), never for proofs.
    /// </summary>
    public bool ExactUtilityScores { get; init; }

    public SymbolicEncoder(OrgSpec spec, SmtScript script, bool arrayMaps = true)
    {
        _arrayMaps = arrayMaps;
        _spec = spec;
        _s = script;
        _decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        _judges = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        _externs = spec.ExternFunctions.ToDictionary(f => f.Name, StringComparer.Ordinal);
        _tools = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _messages = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
    }

    public SmtScript Script => _s;

    /// <summary>When set, every numeric comparison of a binary expression is appended (domain boundary probing).</summary>
    public List<ComparisonSite>? ComparisonLog { get; set; }
    private BinaryExpr? _comparison;

    private void LogComparison(string left, string right, bool isInt)
    {
        if (ComparisonLog is not null && _comparison is not null)
            ComparisonLog.Add(new(_comparison, left, right, isInt, Smt.And(_reach, _evalGuard)));
    }

    private List<(string Cond, string Label)>? _untrusted;
    private string _reach = "true";
    private List<string>? _aborts;
    private string _evalGuard = "true";

    // ---------------------------------------------------------------- sorts & fresh values

    /// <summary>
    /// Runtime value types: `Int` values are 32-bit ints (int + int is `checked`; overflow aborts the turn), `Float`
    /// (and `Double`/`Decimal`) state stores finite doubles. Track possible boxed Int32 values in non-state
    /// expressions separately because <see cref="ExprEvaluator"/> dispatches on runtime representation.
    /// Messages are assumed to carry values of their declared field types. Types whose runtime values the encoding
    /// cannot represent (<see cref="UnsupportedTypeReason"/>) are <see cref="SSort.Unsupported"/>, never strings.
    /// </summary>
    public static SSort SortOfType(string typeName) => typeName switch
    {
        "Bool" => SSort.Bool,
        "Int" => SSort.Int,
        "Float" or "Double" or "Decimal" => SSort.Real,
        _ when UnsupportedTypeReason(typeName) is not null => SSort.Unsupported,
        _ when typeName.StartsWith("Set<", StringComparison.Ordinal) => SSort.Set,
        _ => SSort.Str
    };

    /// <summary>Why values of <paramref name="typeName"/> cannot be encoded faithfully (null when they can).</summary>
    public static string? UnsupportedTypeReason(string typeName)
    {
        var t = typeName.Trim();
        if (t == RoleTaskRoutingKeyType) return "role-task payload key may be a typed value or an opaque routing string (not modelled)";
        if (t.EndsWith('?')) return $"nullable type {t} (null values are not modelled)";
        if (t.StartsWith("Option<", StringComparison.Ordinal)) return $"optional type {t} (null values are not modelled)";
        if (t == "Int64") return "type Int64 (the runtime keeps int-range values as checked ints and computes larger ones in doubles; not modelled)";
        if (t == "File") return "file descriptor type File (not modelled)";
        if (t.StartsWith("List<", StringComparison.Ordinal)) return $"list type {t} (not modelled)";
        if (t.StartsWith("Set<", StringComparison.Ordinal) && t is not ("Set<Str>" or "Set<Id>" or "Set<Role>" or "Set<Hash>"))
            return $"typed set {t} (only string elements are modelled)";
        return null;
    }

    internal const string RoleTaskRoutingKeyType = "@role-task-key";

    public SVal Fresh(SSort sort, string hint)
    {
        switch (sort)
        {
            case SSort.Set:
                var arr = _s.Fresh(hint, Smt.SortName(SSort.Set));
                var card = _s.Fresh(hint + ".card", Smt.Bv);
                _s.Assert($"(bvsge {card} {Smt.Zero})");
                _s.Assert($"(=> (= {arr} {Smt.EmptySet}) (= {card} {Smt.Zero}))");
                return SVal.Set(arr, card);
            case SSort.Record:
                throw new EncodingUnsupportedException($"cannot create an unconstrained record for '{hint}'");
            case SSort.Int:
                return SVal.Int(_s.Fresh(hint, Smt.Bv));
            default:
                var name = _s.Fresh(hint, Smt.SortName(sort));
                return sort switch { SSort.Bool => SVal.Bool(name), SSort.Real => SVal.Real(name), _ => SVal.Str(name) };
        }
    }

    public SVal FreshOfType(string typeName, string hint)
    {
        if (typeName == "Judgment") throw new EncodingUnsupportedException($"untyped Judgment value '{hint}'");
        if (UnsupportedTypeReason(typeName) is { } why) return SVal.Unsupported($"'{hint}' has {why}");
        return Fresh(SortOfType(typeName), hint);
    }

    /// <summary>A tool or extern result, limited to what the kernel accepts for its declared type.</summary>
    private SVal FreshResult(string typeName, string hint)
    {
        // The kernel lets any value through for a type it does not know, so such a result cannot be modelled as text.
        if (typeName != "Judgment" && SortOfType(typeName) == SSort.Str && typeName is not ("Str" or "Id" or "Hash" or "Role")
            && !_spec.Enums.Any(e => e.Name == typeName))
            return SVal.Unsupported($"'{hint}' has type {typeName} (the runtime does not check results of this type)");
        var value = FreshOfType(typeName, hint);
        if (value.Sort == SSort.Real) _s.Assert(Smt.IsFinite(value.Term));
        else if (value.Sort == SSort.Str && _spec.Enums.FirstOrDefault(e => e.Name == typeName) is { Values.Count: > 0 } decl)
            _s.Assert(Smt.Or(decl.Values.Select(v => $"(= {value.Term} {_s.Lit(v)})")));
        return value;
    }

    public SVal FreshPayload(MsgDecl? msg, string hint, IReadOnlySet<(string Message, string Field)>? boxedEmits = null)
    {
        var fields = new Dictionary<string, SVal>(StringComparer.Ordinal);
        if (msg is not null)
            foreach (var f in msg.Fields)
                fields[f.Name] = SortOfType(f.TypeName) switch
                {
                    SSort.Set => SVal.Unsupported($"set-typed message field '{msg.Name}.{f.Name}' (delivered as a JSON list, not a set)"),
                    SSort.Real when boxedEmits?.Contains((msg.Name, f.Name)) == true =>
                        SVal.Real(_s.Fresh($"{hint}.{f.Name}", Smt.Fp), mayBeInt: true),
                    _ => FreshOfType(f.TypeName, $"{hint}.{f.Name}")
                };
        return SVal.Record(fields);
    }

    public Dictionary<string, SVal> FreshState(ActorDecl actor, string hint)
    {
        var st = new Dictionary<string, SVal>(StringComparer.Ordinal);
        foreach (var f in actor.StateFields)
        {
            if (UnsupportedTypeReason(f.TypeName) is { } why)
                throw new EncodingUnsupportedException($"state field {actor.Name}.{f.Name} has {why}");
            var value = FreshOfType(f.TypeName, $"{hint}.{f.Name}");
            if (value.Sort == SSort.Real) _s.Assert(Smt.IsFinite(value.Term));
            st[f.Name] = value;
        }
        return st;
    }

    /// <summary>
    /// The kernel's coerced initial state as constants. Reject invalid or unrepresentable defaults.
    /// </summary>
    public Dictionary<string, SVal> InitialState(ActorDecl actor)
    {
        ActorInstanceState initial;
        try { initial = ActorInstanceState.CreateInitial(actor); }
        catch (Exception ex) when (ex is OrgValueTypeException or InvalidOperationException or OverflowException)
        {
            throw new EncodingUnsupportedException($"default of {actor.Name} fails to evaluate ({ex.Message})");
        }
        var st = new Dictionary<string, SVal>(StringComparer.Ordinal);
        foreach (var f in actor.StateFields)
            st[f.Name] = Constant(initial.Fields[f.Name], f.TypeName, $"{actor.Name}.{f.Name} default");
        return st;
    }

    private SVal Constant(object? v, string typeName, string what)
    {
        if (UnsupportedTypeReason(typeName) is { } why) throw new EncodingUnsupportedException($"{what}: {why}");
        var sort = SortOfType(typeName);
        switch (sort)
        {
            case SSort.Bool when v is bool b: return SVal.Bool(b ? "true" : "false");
            case SSort.Int when v is int i: return SVal.Int(Smt.Int(i), new IntShadow.Const(i));
            case SSort.Real when v is double d && double.IsFinite(d): return SVal.Real(Smt.Num(d));
            case SSort.Str when v is string s: return SVal.Str(_s.Lit(s));
            case SSort.Set when v is IEnumerable<string> items:
                var distinct = items.Distinct(StringComparer.Ordinal).ToList();
                if (distinct.Any(x => x is null)) throw new EncodingUnsupportedException($"{what}: null set element");
                var arr = distinct.Aggregate(Smt.EmptySet, (acc, e) => $"(store {acc} {_s.Lit(e)} true)");
                return SVal.Set(arr, Smt.Int(distinct.Count));
            default:
                throw new EncodingUnsupportedException(
                    $"{what} = '{v ?? "null"}' ({v?.GetType().Name ?? "null"}) does not match declared type {typeName}");
        }
    }

    // ---------------------------------------------------------------- coercions (ExprEvaluator semantics)

    public string ToBool(SVal v) => v.Sort switch
    {
        SSort.Bool => v.Term,
        SSort.Str => Fresh(SSort.Bool, "tobool").Term, // bool.TryParse(str): arbitrary
        _ => "true" // non-null objects are truthy
    };

    private static bool IsNumber(SVal v) => v.Sort is SSort.Int or SSort.Real;

    /// <summary>
    /// ExprEvaluator.ToDouble: ints convert exactly and finite doubles pass through; NaN/±∞ throw, strings parse
    /// (or throw), and every other value (bools, sets, records) throws. Throwing aborts the turn / falsifies the predicate.
    /// </summary>
    public string ToDouble(SVal v)
    {
        switch (v.Sort)
        {
            case SSort.Int:
                _s.MarkUsesFp();
                return Smt.IntToFp(v.Term);
            case SSort.Real:
            {
                _s.MarkUsesFp();
                var d = _s.Define("num", Smt.Fp, v.Term);
                AbortsWhen(Smt.Not(Smt.IsFinite(d)));
                return d;
            }
            case SSort.Str:
            {
                _s.EnsureStrNum(v.Term);
                var parsed = $"({Smt.Parsed} {v.Term})";
                _s.Assert(Smt.IsFinite(parsed));
                AbortsWhen($"(not ({Smt.Parses} {v.Term}))");
                return parsed;
            }
            case SSort.Unsupported:
                throw new EncodingUnsupportedException(v.Term);
            default:
                AbortsWhen("true");
                _s.MarkUsesFp();
                return Smt.Num(0);
        }
    }

    public string ToStr(SVal v) => v.Sort switch
    {
        SSort.Str => v.Term,
        SSort.Bool => $"(ite {v.Term} {_s.Lit("True")} {_s.Lit("False")})",
        _ => Fresh(SSort.Str, "tostr").Term
    };

    // ExprEvaluator.ValuesEqual: numbers compare as Math.Abs(ToDouble(a) - ToDouble(b)) < 1e-9.
    private string NumEq(SVal a, SVal b)
    {
        if (a.Sort == SSort.Int && b.Sort == SSort.Int)
        {
            LogComparison(a.Term, b.Term, true);
            return $"(= {a.Term} {b.Term})";
        }
        var da = ToDouble(a);
        var db = ToDouble(b);
        LogComparison(da, db, false);
        if (da == db) return "true";
        // Under RNE, |a - b| == |b - a| for all IEEE-754 doubles; canonicalising order shares the fp.sub term.
        if (string.CompareOrdinal(da, db) > 0) (da, db) = (db, da);
        return $"(fp.lt (fp.abs (fp.sub RNE {da} {db})) {Smt.Num(EqEpsilon)})";
    }

    private string ValuesEqual(SVal a, SVal b)
    {
        if (IsNumber(a) && IsNumber(b)) return NumEq(a, b);
        return (a.Sort, b.Sort) switch
        {
            (SSort.Str, SSort.Str) or (SSort.Bool, SSort.Bool) => $"(= {a.Term} {b.Term})",
            (SSort.Bool, SSort.Str) or (SSort.Str, SSort.Bool) => $"(= {ToStr(a)} {ToStr(b)})",
            (SSort.Set, SSort.Set) => $"(= {a.Term} {b.Term})",
            (SSort.Int or SSort.Real, SSort.Bool) or (SSort.Bool, SSort.Int or SSort.Real) => "false",
            _ => Fresh(SSort.Bool, "eq").Term
        };
    }

    /// <summary>
    /// Records a condition under which the runtime throws (e.g. checked int overflow). Inside a handler the turn rolls
    /// back, so such executions are pruned; in predicates the predicate counts as false. The condition only applies
    /// where the subexpression is actually evaluated (short-circuit operators, decision rows, utility terms).
    /// </summary>
    private void AbortsWhen(string cond)
    {
        if (cond == "false") return;
        if (_aborts is null) throw new EncodingUnsupportedException("expression that can fail to evaluate, outside a turn or predicate");
        var full = Smt.And(_reach, _evalGuard, cond);
        if (!_aborts.Contains(full)) _aborts.Add(full);
    }

    /// <summary>Encodes <paramref name="f"/> as evaluated only when <paramref name="cond"/> holds (lazy evaluation).</summary>
    private T Under<T>(string cond, Func<T> f)
    {
        var saved = _evalGuard;
        _evalGuard = Smt.And(saved, cond);
        try { return f(); }
        finally { _evalGuard = saved; }
    }

    private SVal Arith(string op, SVal l, SVal r)
    {
        if (l.Sort == SSort.Int && r.Sort == SSort.Int)
        {
            // `checked` int arithmetic: overflow throws and rolls the turn back.
            var t = _s.Define("int" + (op == "+" ? "add" : "sub"), Smt.Bv, $"({(op == "+" ? "bvadd" : "bvsub")} {l.Term} {r.Term})");
            var (sa, sb, st) = (Smt.Sign(l.Term), Smt.Sign(r.Term), Smt.Sign(t));
            AbortsWhen(op == "+"
                ? $"(and (= {sa} {sb}) (not (= {sa} {st})))"
                : $"(and (not (= {sa} {sb})) (not (= {sa} {st})))");
            return SVal.Int(t, new IntShadow.Op(op, IntShadow.Of(l), IntShadow.Of(r)));
        }
        if (l.MayBeInt && r.MayBeInt)
            throw new EncodingUnsupportedException($"'{op}' may use checked Int32 arithmetic on a floating-point field; use a double literal to force promotion");
        return SVal.Real($"({(op == "+" ? "fp.add" : "fp.sub")} RNE {ToDouble(l)} {ToDouble(r)})");
    }

    private SVal Compare(string op, SVal l, SVal r)
    {
        if (l.Sort == SSort.Int && r.Sort == SSort.Int)
        {
            var bop = op switch { "<" => "bvslt", "<=" => "bvsle", ">" => "bvsgt", _ => "bvsge" };
            LogComparison(l.Term, r.Term, true);
            return SVal.Bool($"({bop} {l.Term} {r.Term})");
        }
        var fop = op switch { "<" => "fp.lt", "<=" => "fp.leq", ">" => "fp.gt", _ => "fp.geq" };
        var (dl, dr) = (ToDouble(l), ToDouble(r));
        LogComparison(dl, dr, false);
        return SVal.Bool($"({fop} {dl} {dr})");
    }

    // ---------------------------------------------------------------- expressions

    /// <summary>Resolves an identifier; null means "unbound" which the runtime renders as the symbol's own name.</summary>
    public delegate SVal? Lookup(string name);

    public SVal Encode(Expr expr, Lookup lookup, TunableBinding? tunables = null)
    {
        switch (expr)
        {
            case LiteralExpr lit:
                return lit.Value switch
                {
                    bool b => SVal.Bool(b ? "true" : "false"),
                    string s => SVal.Str(_s.Lit(s)),
                    null => throw new EncodingUnsupportedException("null literal"),
                    int i => SVal.Int(Smt.Int(i), new IntShadow.Const(i)),
                    // A non-finite literal (e.g. `1e999`) is a value like any other; using it numerically aborts.
                    var n when ExprEvaluator.IsNumeric(n) => SVal.Real(Smt.Num(Convert.ToDouble(n, CultureInfo.InvariantCulture))),
                    var o => throw new EncodingUnsupportedException($"literal '{o}'")
                };

            case TunableExpr tun:
                if (tunables is not null && tunables.TryResolve(tun, out var tv)) return SVal.Real(tv);
                return SVal.Real(Smt.Num(tun.DefaultVal));

            case IdentExpr id:
                return lookup(id.Name) switch
                {
                    null => SVal.Str(_s.Lit(id.Name)),
                    { Sort: SSort.Unsupported } u => throw new EncodingUnsupportedException(u.Term),
                    var v => v
                };

            case MemberExpr mem:
            {
                var target = Encode(mem.Target, lookup, tunables);
                if (target.Sort == SSort.Record && target.Fields!.TryGetValue(mem.Member, out var fv))
                    return fv.Sort == SSort.Unsupported ? throw new EncodingUnsupportedException(fv.Term) : fv;
                throw new EncodingUnsupportedException($"member access '.{mem.Member}' on a value without that field");
            }

            case SetLiteralExpr set:
            {
                var elems = set.Elements.Select(e => Encode(e, lookup, tunables)).ToList();
                if (elems.Any(x => x.Sort is not (SSort.Str or SSort.Int or SSort.Bool)) ||
                    elems.Select(x => x.Sort).Distinct().Skip(1).Any())
                    throw new EncodingUnsupportedException("set literal with non-string or mixed element representations");
                return SetOf(elems.Select(ToStr).ToList());
            }

            case UnaryExpr { Op: "!" } un:
                return SVal.Bool(Smt.Not(ToBool(Encode(un.Operand, lookup, tunables))));

            case UnaryExpr { Op: "-" } un:
            {
                var v = Encode(un.Operand, lookup, tunables);
                // `-oi` is unchecked in C#: -int.MinValue == int.MinValue.
                if (v.Sort == SSort.Int)
                    return SVal.Int($"(bvneg {v.Term})", new IntShadow.Neg(v.Term, IntShadow.Of(v)));
                var d = ToDouble(v);
                if (!v.MayBeInt) return SVal.Real($"(fp.neg {d})");
                // A raw outbox term can stand for either representation at int.MinValue.
                var wrap = Smt.And($"(fp.eq {d} {Smt.Num(int.MinValue)})", _s.Fresh("wrap", "Bool"));
                return SVal.Real(Smt.Ite(wrap, d, $"(fp.neg {d})"), v.MayBeInt);
            }

            case BinaryExpr bin:
                return EncodeBinary(bin, lookup, tunables);

            case CallExpr call:
                return EncodeCall(call, lookup, tunables);

            default:
                throw new EncodingUnsupportedException($"expression {expr.GetType().Name}");
        }
    }

    public SVal SetOf(IReadOnlyList<string> elems)
    {
        var arr = elems.Aggregate(Smt.EmptySet, (acc, e) => $"(store {acc} {e} true)");
        var cardTerms = new List<string>();
        for (int i = 0; i < elems.Count; i++)
        {
            var distinctFromPrev = Smt.And(Enumerable.Range(0, i).Select(j => $"(not (= {elems[i]} {elems[j]}))").ToArray());
            cardTerms.Add(Smt.Ite(distinctFromPrev, Smt.Int(1), Smt.Zero));
        }
        var card = cardTerms.Count == 0 ? Smt.Zero : cardTerms.Aggregate((a, b) => $"(bvadd {a} {b})");
        return SVal.Set(arr, card);
    }

    private SVal EncodeBinary(BinaryExpr bin, Lookup lookup, TunableBinding? tunables)
    {
        if (bin.Op is "&&" or "||" or "implies")
        {
            var l = ToBool(Encode(bin.Left, lookup, tunables));
            // The right operand is only evaluated when the left one does not decide the result.
            var r = Under(bin.Op == "||" ? Smt.Not(l) : l, () => ToBool(Encode(bin.Right, lookup, tunables)));
            return SVal.Bool(bin.Op switch
            {
                "&&" => Smt.And(l, r),
                "||" => Smt.Or(l, r),
                _ => Smt.Implies(l, r)
            });
        }

        var lv = Encode(bin.Left, lookup, tunables);
        var rv = Encode(bin.Right, lookup, tunables);
        if (bin.Op is "==" or "!=" or "<" or "<=" or ">" or ">=")
        {
            _comparison = bin;
            try
            {
                return bin.Op switch
                {
                    "==" => SVal.Bool(ValuesEqual(lv, rv)),
                    "!=" => SVal.Bool(Smt.Not(ValuesEqual(lv, rv))),
                    _ => Compare(bin.Op, lv, rv)
                };
            }
            finally { _comparison = null; }
        }
        switch (bin.Op)
        {
            case "+" or "-": return Arith(bin.Op, lv, rv);
            case "in":
                return SVal.Bool(rv.Sort == SSort.Set ? $"(select {rv.Term} {ToStr(lv)})" : "false");
            case "subset_of":
                if (lv.Sort != SSort.Set || rv.Sort != SSort.Set) return SVal.Bool("false");
                // Quantifier-free where the solver allows it: quantifiers alongside FP make z3 give up.
                return SVal.Bool(_arrayMaps
                    ? $"(= ((_ map and) {lv.Term} {rv.Term}) {lv.Term})"
                    : $"(forall ((x!s AStr)) (=> (select {lv.Term} x!s) (select {rv.Term} x!s)))");
            default:
                throw new EncodingUnsupportedException($"binary operator '{bin.Op}'");
        }
    }

    private SVal EncodeCall(CallExpr call, Lookup lookup, TunableBinding? tunables)
    {
        var args = call.Args.Select(a => Encode(a, lookup, tunables)).ToList();
        switch (call.FuncName)
        {
            case "effect_hash":
                return _s.EffectHash(args);
            case "approved_by":
                throw new EncodingUnsupportedException("approved_by requires the committed approval ledger; use bounded model checking.");
            case "is_empty" when args.Count == 1:
                return SVal.Bool(args[0].Sort switch
                {
                    SSort.Set => $"(= {args[0].Term} {Smt.EmptySet})",
                    SSort.Str => $"(= {args[0].Term} {_s.Lit("")})",
                    _ => "false"
                });
            case "non_empty" or "not_empty" when args.Count == 1:
                return SVal.Bool(args[0].Sort switch
                {
                    SSort.Set => $"(not (= {args[0].Term} {Smt.EmptySet}))",
                    SSort.Str => $"(not (= {args[0].Term} {_s.Lit("")}))",
                    _ => "true"
                });
            case "size" or "len" or "count" when args.Count == 1:
                switch (args[0].Sort)
                {
                    case SSort.Set: return SVal.Int(args[0].Card!);
                    case SSort.Str: return SVal.Int(_s.StringLength(args[0].Term));
                    default: return SVal.Int(Smt.Zero);
                }
            case "min" or "max" when args.Count == 2:
            {
                var (a, b) = (args[0], args[1]);
                if (a.Sort == SSort.Int && b.Sort == SSort.Int)
                {
                    var pick = $"({(call.FuncName == "min" ? "bvsle" : "bvsge")} {a.Term} {b.Term})";
                    return SVal.Int($"(ite {pick} {a.Term} {b.Term})", new IntShadow.Ite(pick, IntShadow.Of(a), IntShadow.Of(b)));
                }
                var (da, db) = (ToDouble(a), ToDouble(b));
                return SVal.Real($"(ite ({(call.FuncName == "min" ? "fp.leq" : "fp.geq")} {da} {db}) {da} {db})",
                    a.MayBeInt && b.MayBeInt);
            }
            case "abs" when args.Count == 1:
            {
                var a = args[0];
                if (a.Sort == SSort.Int)
                {
                    AbortsWhen($"(= {a.Term} {Smt.Int(int.MinValue)})"); // Math.Abs(int.MinValue) throws
                    return SVal.Int($"(ite (bvslt {a.Term} {Smt.Zero}) (bvneg {a.Term}) {a.Term})",
                        new IntShadow.Ite($"(bvslt {a.Term} {Smt.Zero})", new IntShadow.Op("-", new IntShadow.Const(0), IntShadow.Of(a)), IntShadow.Of(a)));
                }
                if (a.MayBeInt)
                    throw new EncodingUnsupportedException("abs may overflow on a boxed Int32 in a floating-point field");
                return SVal.Real($"(fp.abs {ToDouble(a)})");
            }
            case "hash":
                return Fresh(SSort.Str, "call_" + call.FuncName);
            default:
                throw new EncodingUnsupportedException($"Unknown function or invalid arity: '{call.FuncName}' ({args.Count} arguments).");
        }
    }

    /// <summary>`state predicate` over one actor instance (`forall x in Actor: P`), as the runtime evaluates it.</summary>
    public string EncodeStatePredicate(Expr predicate, string quantVar, IReadOnlyDictionary<string, SVal> fields)
    {
        var rec = SVal.Record(fields);
        return EncodePredicate(() => ToBool(Encode(predicate, n => n == quantVar ? rec : null)));
    }

    /// <summary>A message predicate (`forall m in Msg: P`).</summary>
    public string EncodeMessagePredicate(Expr predicate, string quantVar, SVal payload)
        => EncodePredicate(() => ToBool(Encode(predicate, n => n == quantVar ? payload : null)));

    public string EncodeEffectPredicate(Expr predicate, IReadOnlyDictionary<string, SVal> arguments, SymState final)
    {
        var state = SVal.Record(final.Fields);
        SVal? LookupValue(string name) => name == "state" ? state : arguments.GetValueOrDefault(name);
        string Holds(Expr expr) => Encode(expr, LookupValue) is { Sort: SSort.Bool } b
            ? b.Term : throw new EncodingUnsupportedException("An effect predicate must evaluate to a Boolean.");

        // The kernel tests the consequent for literal true, not general truthiness.
        return EncodePredicate(() =>
        {
            if (predicate is not BinaryExpr { Op: "implies" } implication) return Holds(predicate);
            var triggered = ToBool(Encode(implication.Left, LookupValue));
            return Smt.Implies(triggered, Under(triggered, () => Holds(implication.Right)));
        });
    }

    /// <summary>A predicate whose evaluation throws (e.g. int overflow) does not hold.</summary>
    private string EncodePredicate(Func<string> encode)
    {
        var (savedAborts, savedReach, savedGuard) = (_aborts, _reach, _evalGuard);
        _aborts = [];
        _reach = "true";
        _evalGuard = "true";
        try
        {
            var holds = encode();
            return Smt.And(holds, Smt.Not(Smt.Or(_aborts)));
        }
        finally
        {
            (_aborts, _reach, _evalGuard) = (savedAborts, savedReach, savedGuard);
        }
    }

    // ---------------------------------------------------------------- decisions & judges

    internal sealed class TunableBinding
    {
        private readonly Dictionary<TunableExpr, string> _map = new(ReferenceEqualityComparer.Instance);
        public void Add(TunableExpr t, string term) => _map[t] = term;
        public bool TryResolve(TunableExpr t, out string term) => _map.TryGetValue(t, out term!);
    }

    private readonly Dictionary<string, SVal> _decisionTunables = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, SVal> DecisionTunables => _decisionTunables;

    private TunableBinding BindDecisionTunables(DecisionDecl dec)
    {
        var exprs = dec.Utility is not null
            ? dec.Utility.HardConstraints.Concat(dec.Utility.Terms.Select(t => t.ValueExpr))
            : dec.Rows.SelectMany(r => new[] { r.Condition, r.Result });
        var binding = new TunableBinding();
        int idx = 0;
        foreach (var t in exprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder))
        {
            var name = $"tunable!{DecisionId(dec.Name)}!{idx}";
            // Without an override the runtime uses the default (even if outside the range); overrides stay in [min, max].
            if (_s.DeclareGlobal(name, Smt.Fp))
            {
                _s.Assert($"(or (fp.eq {name} {Smt.Num(t.DefaultVal)}) (and (fp.geq {name} {Smt.Num(t.MinVal)}) (fp.leq {name} {Smt.Num(t.MaxVal)})))");
                _decisionTunables.Add($"{dec.Name}#{idx}", SVal.Real(name));
            }
            binding.Add(t, name);
            idx++;
        }
        return binding;
    }

    // Distinct decisions must never share tunable constants, so ids are assigned, not derived from (sanitized) names.
    private readonly Dictionary<string, int> _decisionIds = new(StringComparer.Ordinal);
    private int DecisionId(string name)
        => _decisionIds.TryGetValue(name, out var id) ? id : _decisionIds[name] = _decisionIds.Count;

    public SVal EncodeDecision(DecisionDecl dec, IReadOnlyList<SVal> args)
    {
        var env = new Dictionary<string, SVal>(StringComparer.Ordinal);
        for (int i = 0; i < dec.Params.Count && i < args.Count; i++) env[dec.Params[i].Name] = args[i];
        return EncodeDecisionWithEnv(dec, env, 0);
    }

    private SVal EncodeDecisionWithEnv(DecisionDecl dec, IReadOnlyDictionary<string, SVal> env, int depth)
    {
        if (depth > 8) throw new EncodingUnsupportedException($"decision nesting too deep at '{dec.Name}'");
        var tun = BindDecisionTunables(dec);
        SVal? Lookup(string n) => env.TryGetValue(n, out var v) ? v : null;

        if (dec.HitPolicy == "utility" && dec.Utility is not null)
        {
            // Hard constraints are checked in order and the first failing one returns -1 (later ones are not evaluated).
            var hard = "true";
            foreach (var h in dec.Utility.HardConstraints)
            {
                var ok = Under(hard, () => ToBool(Encode(h, Lookup, tun)));
                hard = _s.Define($"{dec.Name}.hard", "Bool", Smt.And(hard, ok));
            }
            // score = Math.Round(Σ w * clamp((raw - min) / span, 0, 1), 6). Exact IEEE multiplication/division would make
            // queries intractable, so the score is over-approximated as an arbitrary double; the terms are still encoded
            // because evaluating them can abort the turn (e.g. int overflow). Boundary probes, which only harvest
            // candidate inputs, can ask for the unrounded score so comparisons on it reach the term inputs.
            var score = Smt.Num(0.0);
            foreach (var term in dec.Utility.Terms)
            {
                var raw = Under(hard, () => ToDouble(Encode(term.ValueExpr, Lookup, tun)));
                var span = term.MaxVal - term.MinVal;
                if (!ExactUtilityScores || span <= 0) continue;
                var ratio = $"(fp.div RNE (fp.sub RNE {raw} {Smt.Num(term.MinVal)}) {Smt.Num(span)})";
                var clamped = $"(fp.min (fp.max {ratio} {Smt.Num(0.0)}) {Smt.Num(1.0)})";
                score = $"(fp.add RNE {score} (fp.mul RNE {Smt.Num(term.Weight)} {clamped}))";
            }
            var rounded = ExactUtilityScores ? _s.Define($"{dec.Name}.score", Smt.SortName(SSort.Real), score) : Fresh(SSort.Real, $"{dec.Name}.score").Term;
            return SVal.Real(Smt.Ite(hard, rounded, Smt.Num(-1.0)));
        }

        if (dec.HitPolicy == "protocol" && dec.Protocol is not null)
        {
            if (dec.Protocol.ApproversDecisionName is not null && _decisions.TryGetValue(dec.Protocol.ApproversDecisionName, out var inner))
                return EncodeDecisionWithEnv(inner, env, depth + 1);
            return SetOf(dec.Protocol.StaticApprovers.Select(_s.Lit).ToList());
        }

        if (dec.HitPolicy == "collect")
        {
            var arr = Smt.EmptySet;
            foreach (var row in dec.Rows)
            {
                var c = ToBool(Encode(row.Condition, Lookup, tun));
                IEnumerable<string> elems = Under(c, () => row.Result is SetLiteralExpr sl
                    ? sl.Elements.Select(e => ToStr(Encode(e, Lookup, tun))).ToList()
                    : Encode(row.Result, Lookup, tun) is { Sort: not SSort.Set } scalar
                        ? [ToStr(scalar)]
                        : throw new EncodingUnsupportedException($"collect decision '{dec.Name}' with a non-literal set result"));
                foreach (var e in elems)
                    arr = $"(store {arr} {e} (or (select {arr} {e}) {c}))";
            }
            var named = _s.Define($"{dec.Name}.collect", Smt.SortName(SSort.Set), arr);
            var card = _s.Fresh($"{dec.Name}.card", Smt.Bv);
            _s.Assert($"(bvsge {card} {Smt.Zero})");
            return SVal.Set(named, card);
        }

        // first / unique (and any other row policy): first matching row. `first` stops evaluating at the first match;
        // other policies evaluate every condition. A row's result is only evaluated when its condition holds.
        var rows = new List<(string Cond, SVal Res)>();
        var noEarlierMatch = "true";
        foreach (var r in dec.Rows)
        {
            var reached = dec.HitPolicy == "first" ? noEarlierMatch : "true";
            var cond = _s.Define($"{dec.Name}.row", "Bool", Under(reached, () => ToBool(Encode(r.Condition, Lookup, tun))));
            var res = Under(Smt.And(reached, cond), () => Encode(r.Result, Lookup, tun));
            rows.Add((cond, res));
            noEarlierMatch = Smt.And(noEarlierMatch, Smt.Not(cond));
        }
        if (rows.Count == 0) throw new EncodingUnsupportedException($"decision '{dec.Name}' has no rows");
        var sort = rows[0].Res.Sort;
        if (rows.Any(r => r.Res.Sort != sort) || sort == SSort.Record)
            throw new EncodingUnsupportedException($"decision '{dec.Name}' rows return values of different types");
        // `unique` with zero/several matches throws and rolls the turn back, so any value is a sound stand-in.
        // Other policies return null when no row matches; null is not modelled, so such executions are untrusted.
        if (dec.HitPolicy != "unique" && !dec.Rows.Any(r => r.Condition is LiteralExpr { Value: true }))
        {
            if (_untrusted is null)
                throw new EncodingUnsupportedException($"decision '{dec.Name}' may match no row (null result)");
            var noMatch = _s.Define($"{dec.Name}.nomatch", "Bool", Smt.Not(Smt.Or(rows.Select(r => r.Cond))));
            _untrusted.Add((Smt.And(_reach, noMatch), $"decision {dec.Name} matched no row (null result; not modelled)"));
        }
        var result = Fresh(sort, $"{dec.Name}.nomatch");
        for (int i = rows.Count - 1; i >= 0; i--)
            result = MergeVal(rows[i].Cond, rows[i].Res, result, $"{dec.Name}.result");
        return result;
    }

    /// <summary>
    /// Judge drivers return `{status, <noul>: double, <choice>: {value, confidence}, <score>: {score, confidence}}`
    /// without validating the model's numbers or labels, so every value is unconstrained (the judge is demonic too).
    /// </summary>
    public SVal FreshJudgment(JudgeDecl judge, string hint)
    {
        var fields = new Dictionary<string, SVal>(StringComparer.Ordinal)
        {
            ["status"] = Fresh(SSort.Str, $"{hint}.status")
        };
        foreach (var q in judge.Questions)
        {
            fields[q.Name] = q switch
            {
                NoulQuestion => Fresh(SSort.Real, $"{hint}.{q.Name}"),
                ChoiceQuestion => SVal.Record(new Dictionary<string, SVal>(StringComparer.Ordinal)
                {
                    ["value"] = Fresh(SSort.Str, $"{hint}.{q.Name}.value"),
                    ["confidence"] = Fresh(SSort.Real, $"{hint}.{q.Name}.confidence")
                }),
                ScoreQuestion => SVal.Record(new Dictionary<string, SVal>(StringComparer.Ordinal)
                {
                    ["score"] = Fresh(SSort.Real, $"{hint}.{q.Name}.score"),
                    ["confidence"] = Fresh(SSort.Real, $"{hint}.{q.Name}.confidence")
                }),
                _ => throw new EncodingUnsupportedException($"judge question kind {q.GetType().Name}")
            };
        }
        return SVal.Record(fields);
    }
    // ---------------------------------------------------------------- merging

    public SVal MergeVal(string c, SVal a, SVal b, string hint)
    {
        if (ReferenceEquals(a, b)) return a;
        if (a.Sort != b.Sort) throw new EncodingUnsupportedException($"'{hint}' has different types on different paths");
        switch (a.Sort)
        {
            case SSort.Set:
                return SVal.Set(
                    _s.Define(hint, Smt.SortName(SSort.Set), Smt.Ite(c, a.Term, b.Term)),
                    _s.Define(hint + ".card", Smt.Bv, Smt.Ite(c, a.Card!, b.Card!)));
            case SSort.Record:
                if (!a.Fields!.Keys.OrderBy(k => k).SequenceEqual(b.Fields!.Keys.OrderBy(k => k)))
                    throw new EncodingUnsupportedException($"'{hint}' holds differently-shaped records on different paths");
                return SVal.Record(a.Fields.ToDictionary(kv => kv.Key, kv => MergeVal(c, kv.Value, b.Fields[kv.Key], hint + "." + kv.Key), StringComparer.Ordinal));
            default:
                var term = _s.Define(hint, Smt.SortName(a.Sort), Smt.Ite(c, a.Term, b.Term));
                return a.Sort switch
                {
                    SSort.Bool => SVal.Bool(term),
                    SSort.Int => SVal.Int(term, a.Shadow is null && b.Shadow is null ? null : new IntShadow.Ite(c, IntShadow.Of(a), IntShadow.Of(b))),
                    SSort.Real => SVal.Real(term, a.MayBeInt || b.MayBeInt),
                    _ => SVal.Str(term)
                };
        }
    }

    private SVal? TryMergeVal(string c, SVal? a, SVal? b, string hint)
    {
        if (a is null || b is null) return null;
        try { return MergeVal(c, a, b, hint); }
        catch (EncodingUnsupportedException) { return null; }
    }

    private SymState Merge(string c, SymState t, SymState e)
    {
        var m = new SymState();
        foreach (var (f, tv) in t.Fields) m.Fields[f] = MergeVal(c, tv, e.Fields[f], f);
        foreach (var name in t.Locals.Keys.Union(e.Locals.Keys))
        {
            t.Locals.TryGetValue(name, out var a);
            e.Locals.TryGetValue(name, out var b);
            m.Locals[name] = TryMergeVal(c, a, b, name);
        }
        foreach (var f in t.Written.Keys.Union(e.Written.Keys))
        {
            var wa = t.Written.GetValueOrDefault(f, "false");
            var wb = e.Written.GetValueOrDefault(f, "false");
            m.Written[f] = Smt.Ite(c, wa, wb);
            var va = t.WrittenValue.GetValueOrDefault(f) ?? e.WrittenValue.GetValueOrDefault(f);
            var vb = e.WrittenValue.GetValueOrDefault(f) ?? va;
            if (va is not null && vb is not null) m.WrittenValue[f] = MergeVal(c, va, vb, f + ".w");
        }
        foreach (var f in t.Adds.Keys.Union(e.Adds.Keys))
        {
            var la = t.Adds.GetValueOrDefault(f) ?? [];
            var lb = e.Adds.GetValueOrDefault(f) ?? [];
            int common = 0;
            while (common < la.Count && common < lb.Count && ReferenceEquals(la[common], lb[common])) common++;
            var merged = la.Take(common).ToList();
            merged.AddRange(la.Skip(common).Select(x => new SetAdd(x.Element, Smt.And(c, x.Condition))));
            merged.AddRange(lb.Skip(common).Select(x => new SetAdd(x.Element, Smt.And(Smt.Not(c), x.Condition))));
            m.Adds[f] = merged;
        }
        return m;
    }

    // ---------------------------------------------------------------- handlers

    /// <summary>
    /// Symbolically executes <paramref name="handler"/> from <paramref name="pre"/>. Rolled-back turns (failed
    /// `require`/`stash_until`/`ensures`, ExternalIrreversible calls binding a result) leave state unchanged, so the
    /// encoding asserts their negation under <paramref name="guard"/> and only committed executions remain.
    /// With <paramref name="pruneAborts"/> false, failed requires and evaluation errors remain explicit
    /// for progress and conservation checks (neither fragment permits stash or pre-commit effects).
    /// For reentrant handlers, <paramref name="yieldState"/> supplies the arbitrary committed state the turn is
    /// rebased onto at each suspension point (judge / extern / pre-commit tool call).
    /// </summary>
    public HandlerRun RunHandler(
        ActorDecl actor,
        ActorHandler handler,
        IReadOnlyDictionary<string, SVal> pre,
        SVal key,
        SVal payload,
        string guard,
        string prefix,
        Func<int, Dictionary<string, SVal>>? yieldState,
        bool untrustedInput = false,
        bool pruneAborts = true)
    {
        bool reentrant = actor.IsReentrant || handler.IsReentrant;
        var ctx = new RunCtx(actor, handler, key, payload, guard, prefix, reentrant ? yieldState : null);
        _untrusted = [];
        _aborts = [];
        _evalGuard = "true";
        if (untrustedInput) _untrusted.Add((guard, "incoming message may be ill-typed (a producer emits mismatched fields)"));
        var st = new SymState { Fields = new Dictionary<string, SVal>(pre, StringComparer.Ordinal) };
        if (reentrant)
        {
            foreach (var f in actor.StateFields)
            {
                st.Written[f.Name] = "false";
                st.WrittenValue[f.Name] = pre[f.Name];
                st.Adds[f.Name] = [];
            }
        }
        st = ExecBlock(handler.Body, st, "true", ctx);
        var untrusted = _untrusted;
        _untrusted = null;
        // Rollback preserves local state, but can consume a pending message or block progress.
        var aborts = Smt.Or(_aborts);
        if (pruneAborts)
            foreach (var a in _aborts) _s.Assert(Smt.Not(a));
        _aborts = null;
        _reach = "true";
        foreach (var (cond, label) in untrusted)
            ctx.Observables.Add((label, SVal.Bool(cond)));
        return new HandlerRun
        {
            Final = st,
            Aborts = aborts,
            Emits = ctx.Emits,
            Effects = ctx.Effects,
            Observables = ctx.Observables,
            ReplayInputs = ctx.ReplayInputs,
            Branches = ctx.Branches,
            Untrusted = _s.Define($"{prefix}.untrusted", "Bool", Smt.Or(untrusted.Select(u => u.Cond)))
        };
    }

    private sealed class RunCtx(ActorDecl actor, ActorHandler handler, SVal key, SVal payload, string guard, string prefix, Func<int, Dictionary<string, SVal>>? yieldState)
    {
        public ActorDecl Actor { get; } = actor;
        public ActorHandler Handler { get; } = handler;
        public SVal Key { get; } = key;
        public SVal Payload { get; } = payload;
        public string Guard { get; } = guard;
        public string Prefix { get; } = prefix;
        public Func<int, Dictionary<string, SVal>>? YieldState { get; } = yieldState;
        public int Yields { get; set; }
        public List<EmitSite> Emits { get; } = [];
        public List<EffectSite> Effects { get; } = [];
        public List<(string, SVal)> Observables { get; } = [];
        public List<ReplayInput> ReplayInputs { get; } = [];
        public List<BranchSite> Branches { get; } = [];
        public int Counter { get; set; }
    }

    private Lookup EnvOf(SymState st, RunCtx ctx) => name =>
    {
        if (st.Locals.TryGetValue(name, out var local))
            return local ?? throw new EncodingUnsupportedException($"local '{name}' is only defined on some paths");
        if (ctx.Actor.KeyBy is not null && name == ctx.Actor.KeyBy.Name) return ctx.Key;
        if (name == ctx.Handler.ParamName) return ctx.Payload;
        return st.Fields.TryGetValue(name, out var fv) ? fv : null;
    };

    private void Assume(RunCtx ctx, string pc, string cond) => _s.Assert(Smt.Implies(Smt.And(ctx.Guard, pc), cond));

    private SymState ExecBlock(IReadOnlyList<ActorStmt> stmts, SymState st, string pc, RunCtx ctx)
    {
        foreach (var stmt in stmts)
            st = Exec(stmt, st, pc, ctx);
        return st;
    }

    private SVal ConvertDeclared(SVal v, string type, SSort target, string name)
    {
        if (target == SSort.Real && IsNumber(v))
        {
            var d = ToDouble(v);
            return SVal.Real(Smt.Ite($"(fp.isZero {d})", Smt.Num(0), d));
        }
        if (target == SSort.Int && v.Sort == SSort.Real)
        {
            var d = ToDouble(v);
            var i = _s.Define(name, Smt.Bv, $"((_ fp.to_sbv 32) RTZ {d})");
            // Out-of-range fp.to_sbv is unspecified; no signed int can round-trip to that double.
            AbortsWhen($"(not (fp.eq {Smt.IntToFp(i)} {d}))");
            return SVal.Int(i);
        }
        if (type is "Str" or "Id" or "Hash" && (IsNumber(v) || v.Sort == SSort.Bool))
        {
            if (v.Sort == SSort.Real) ToDouble(v);
            return SVal.Str(ToStr(v));
        }
        if (v.Sort != target || target == SSort.Unsupported)
            throw new EncodingUnsupportedException($"assignment of a {v.Sort} value to '{name}' ({type})");
        return v;
    }

    private SymState Exec(ActorStmt stmt, SymState st, string pc, RunCtx ctx)
    {
        var env = EnvOf(st, ctx);
        _reach = Smt.And(ctx.Guard, pc);
        switch (stmt)
        {
            case RequireStmt req:
            {
                var held = ToBool(Encode(req.Condition, env));
                ctx.Branches.Add(new(req, Smt.And(pc, held), Smt.And(pc, Smt.Not(held))));
                AbortsWhen(Smt.Not(held));
                return st;
            }

            case StashUntilStmt su:
            {
                // Unsatisfied => the envelope is stashed with the committed state untouched.
                var ready = ToBool(Encode(su.Condition, env));
                ctx.Branches.Add(new(su, Smt.And(pc, ready), Smt.And(pc, Smt.Not(ready))));
                Assume(ctx, pc, ready);
                return st;
            }

            case AssignStmt asg:
            {
                var v = Encode(asg.Value, env);
                var next = st.Clone();
                if (st.Fields.TryGetValue(asg.TargetField, out var current))
                {
                    var type = ctx.Actor.StateFields.First(f => f.Name == asg.TargetField).TypeName;
                    if (asg.SetAdd && current.Sort != SSort.Set)
                        throw new EncodingUnsupportedException($"set addition to non-set field '{asg.TargetField}'");
                    if (asg.SetAdd)
                    {
                        if (v.Sort == SSort.Real) ToDouble(v);
                        var elem = _s.Define($"{ctx.Prefix}.{asg.TargetField}.elem", Smt.StrSort, ToStr(v));
                        var arr = _s.Define($"{ctx.Prefix}.{asg.TargetField}", Smt.SortName(SSort.Set), $"(store {current.Term} {elem} true)");
                        var present = $"(select {current.Term} {elem})";
                        // A concrete set cannot grow beyond an Int32 Count.
                        AbortsWhen(Smt.And(Smt.Not(present), $"(= {current.Card} {Smt.Int(int.MaxValue)})"));
                        var card = _s.Define($"{ctx.Prefix}.{asg.TargetField}.card", Smt.Bv, $"(bvadd {current.Card} (ite {present} {Smt.Zero} {Smt.Int(1)}))");
                        next.Fields[asg.TargetField] = SVal.Set(arr, card);
                        if (next.Adds.TryGetValue(asg.TargetField, out var adds)) adds.Add(new SetAdd(elem, "true"));
                    }
                    else
                    {
                        v = ConvertDeclared(v, type, current.Sort, $"{ctx.Prefix}.{asg.TargetField}");
                        next.Fields[asg.TargetField] = v;
                        if (next.Written.ContainsKey(asg.TargetField))
                        {
                            next.Written[asg.TargetField] = "true";
                            next.WrittenValue[asg.TargetField] = v;
                            next.Adds[asg.TargetField] = [];
                        }
                    }
                }
                else
                {
                    next.Locals[asg.TargetField] = v;
                }
                return next;
            }

            case LetJudgeStmt lj:
            {
                if (!_judges.TryGetValue(lj.JudgeName, out var jd)) throw new EncodingUnsupportedException($"unknown judge '{lj.JudgeName}'");
                var evidence = lj.Args.Select(a => Encode(a, env)).ToList();
                var next = MaybeYield(st, ctx);
                var j = FreshJudgment(jd, $"{ctx.Prefix}.{lj.VarName}");
                next.Locals[lj.VarName] = j;
                ctx.Observables.Add(($"judge {lj.JudgeName} -> {lj.VarName}", j));
                ctx.ReplayInputs.Add(new(pc, lj, j, evidence));
                return next;
            }

            case LetDecideStmt ld:
            {
                if (!_decisions.TryGetValue(ld.DecisionName, out var dec)) throw new EncodingUnsupportedException($"unknown decision '{ld.DecisionName}'");
                // Arguments without a matching parameter are never evaluated.
                var args = ld.Args.Take(dec.Params.Count).Select(a => Encode(a, env)).ToList();
                var r = EncodeDecision(dec, args);
                var next = st.Clone();
                next.Locals[ld.VarName] = r;
                ctx.Observables.Add(($"decide {ld.DecisionName} -> {ld.VarName}", r));
                return next;
            }

            case LetExternStmt le:
            {
                if (!_externs.TryGetValue(le.ExternName, out var ext)) throw new EncodingUnsupportedException($"unknown extern '{le.ExternName}'");
                var args = le.Args.Select(a => Encode(a, env)).ToList();
                var next = MaybeYield(st, ctx);
                var result = FreshResult(ext.ReturnType, $"{ctx.Prefix}.{le.VarName}");
                if (ext.Ensures is not null)
                {
                    var ensEnv = new Dictionary<string, SVal>(StringComparer.Ordinal);
                    for (int i = 0; i < args.Count; i++)
                        ensEnv[i < ext.Params.Count ? ext.Params[i].Name : $"arg{i}"] = args[i];
                    ensEnv["result"] = result;
                    // A failed postcondition rolls the turn back (ENSURES_VIOLATION).
                    Assume(ctx, pc, ToBool(Encode(ext.Ensures, n => ensEnv.TryGetValue(n, out var v) ? v : null)));
                }
                next.Locals[le.VarName] = result;
                ctx.Observables.Add(($"extern {le.ExternName} -> {le.VarName}", result));
                ctx.ReplayInputs.Add(new(pc, le, result, args));
                return next;
            }

            case LetCallStmt lc:
            {
                if (!_tools.TryGetValue(lc.ToolName, out var tool)) throw new EncodingUnsupportedException($"unknown tool '{lc.ToolName}'");
                var op = tool.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)
                         ?? throw new EncodingUnsupportedException($"unknown op '{lc.ToolName}.{lc.OpName}'");
                if (tool.Effect == EffectKind.ExternalIrreversible)
                {
                    var args = lc.Args.Select(a => Encode(a, env)).ToList();
                    if (lc.VarName is not null) Assume(ctx, pc, "false"); // AORG012 contract violation => rollback
                    else ctx.Effects.Add(new EffectSite(lc, op, args, pc));
                    return st;
                }
                var callArgs = lc.Args.Select(a => Encode(a, env)).ToList();
                var next = MaybeYield(st, ctx);
                if (lc.VarName is not null)
                {
                    var result = FreshResult(op.ReturnType, $"{ctx.Prefix}.{lc.VarName}");
                    next.Locals[lc.VarName] = result;
                    ctx.Observables.Add(($"call {lc.ToolName}.{lc.OpName} -> {lc.VarName}", result));
                    ctx.ReplayInputs.Add(new(pc, lc, result, callArgs));
                }
                else ctx.ReplayInputs.Add(new(pc, lc, null, callArgs));
                return next;
            }

            case EmitStmt em:
            {
                if (!_messages.TryGetValue(em.MsgType, out var md)) throw new EncodingUnsupportedException($"unknown message '{em.MsgType}'");
                var payload = new Dictionary<string, SVal>(StringComparer.Ordinal);
                string? illTyped = em.Args.Count != md.Fields.Count
                    ? $"emit {em.MsgType} passes {em.Args.Count} argument(s) for {md.Fields.Count} field(s)"
                    : null;
                for (int i = 0; i < md.Fields.Count; i++)
                {
                    var f = md.Fields[i];
                    if (i >= em.Args.Count)
                    {
                        payload[f.Name] = SVal.Unsupported($"field '{em.MsgType}.{f.Name}' is missing from the emit (null at runtime)");
                        continue;
                    }
                    var v = Encode(em.Args[i], env);
                    var declared = SortOfType(f.TypeName);
                    if (declared == SSort.Unsupported)
                    {
                        // Consumers cannot read such a field either (FreshPayload), so only predicates over it are affected.
                        payload[f.Name] = SVal.Unsupported($"field '{em.MsgType}.{f.Name}' has {UnsupportedTypeReason(f.TypeName)}");
                        continue;
                    }
                    // Contracts must cover the raw outbox value and the double delivered by CoercePayload.
                    if (declared == SSort.Real && v.Sort == SSort.Int)
                        v = SVal.Real(ToDouble(v), mayBeInt: true);
                    if (v.Sort != declared) illTyped ??= $"emit {em.MsgType}: field '{f.Name}' is declared {f.TypeName} but receives a {v.Sort} value";
                    payload[f.Name] = v;
                }
                ctx.Emits.Add(new EmitSite(em.MsgType, payload, pc, em.Targets, ctx.Emits.Count, illTyped));
                return st;
            }

            case IfStmt ifs:
            {
                var c = _s.Define($"{ctx.Prefix}.cond", "Bool", ToBool(Encode(ifs.Condition, env)));
                ctx.Branches.Add(new(ifs, Smt.And(pc, c), Smt.And(pc, Smt.Not(c))));
                var t = ExecBlock(ifs.ThenBranch, st.Clone(), Smt.And(pc, c), ctx);
                var e = ExecBlock(ifs.ElseBranch, st.Clone(), Smt.And(pc, Smt.Not(c)), ctx);
                return Merge(c, t, e);
            }

            case AssignRoleTaskStmt rt:
            {
                var task = _spec.RoleTaskDecls.FirstOrDefault(t => t.Name == rt.TaskName)
                    ?? throw new EncodingUnsupportedException($"unknown task '{rt.TaskName}'");
                // The context isn't actor state, but argument evaluation and conversion can abort the turn.
                foreach (var (param, arg) in task.Params.Zip(rt.Args))
                    ConvertDeclared(Encode(arg, env), param.TypeName, SortOfType(param.TypeName), $"{ctx.Prefix}.{rt.TaskName}.{param.Name}");
                return st;
            }

            case AppendMemoryStmt or CurateMemoryStmt or EscalateStmt
                or ScheduleTimerStmt or CancelTimerStmt or ScheduleReminderStmt or CancelReminderStmt:
                return st; // outbox-only effects: no actor-state change

            default:
                throw new EncodingUnsupportedException($"statement {stmt.GetType().Name}");
        }
    }

    /// <summary>
    /// Reentrant suspension: the turn resumes on an arbitrary committed state (other turns for the same key may have
    /// committed meanwhile) with this turn's pre-suspension writes and set-adds re-applied, exactly like
    /// <see cref="OrgStepKernel.TurnSession.RebaseState"/>.
    /// </summary>
    private SymState MaybeYield(SymState st, RunCtx ctx)
    {
        if (ctx.YieldState is null) return st.Clone();
        int k = ctx.Yields++;
        var fresh = ctx.YieldState(k);
        foreach (var (f, v) in fresh) ctx.Observables.Add(($"resumed-on #{k + 1} {f}", v));
        var next = st.Clone();
        foreach (var f in ctx.Actor.StateFields)
        {
            var name = f.Name;
            var w = st.Written[name];
            var basis = MergeVal(w, st.WrittenValue[name], fresh[name], $"{ctx.Prefix}.rebase.{name}");
            if (basis.Sort == SSort.Set && st.Adds[name].Count > 0)
            {
                var arr = st.Adds[name].Aggregate(basis.Term, (acc, a) => $"(store {acc} {a.Element} (or (select {acc} {a.Element}) {a.Condition}))");
                var namedArr = _s.Define($"{ctx.Prefix}.rebase.{name}", Smt.SortName(SSort.Set), arr);
                var card = _s.Fresh($"{ctx.Prefix}.rebase.{name}.card", Smt.Bv);
                _s.Assert($"(bvsge {card} {Smt.Zero})");
                basis = SVal.Set(namedArr, card);
            }
            next.Fields[name] = basis;
        }
        return next;
    }
}
