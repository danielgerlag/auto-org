using System.Collections.Immutable;
using System.Globalization;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class TlaEmitter
{
    private sealed record ExprRenderContext(
        EmissionContext Emission,
        HashSet<string> RoleNames,
        HashSet<string> EnumValues,
        string? StateVar = null,
        HashSet<string>? StateFields = null,
        string? KeyField = null,
        IReadOnlyDictionary<string, string>? LocalAliases = null,
        string? QuantifierVar = null,
        string? QuantifierAlias = null,
        bool IsGlobalInvariant = false,
        Func<string>? NextTunableParam = null,
        IReadOnlyDictionary<string, VType>? Types = null,
        FloatEncoding? FloatEnc = null,
        HashSet<string>? DirtyFloatFields = null,
        ImmutableHashSet<string>? DirtyLocals = null,
        bool SkipRoundingGuard = false,
        string? MsgParam = null,
        HashSet<string>? DirtyMsgFields = null,
        string? GlobalCorr = null)
    {
        public FloatEncoding FloatEnc { get; init; } = FloatEnc ?? FloatEncoding.Default;
    }

    // ---------------------------------------------------------------- typing

    /// <summary>The TLA+ representation of a value of a declared `.aorg` type.</summary>
    private static VType TypeOfDecl(string typeName)
    {
        var unwrapped = OrgFile.UnwrapOptionalType(typeName);
        return unwrapped switch
        {
            "Int" or "Int64" => VType.Int,
            "Float" or "Double" or "Decimal" => VType.Fix,
            "Bool" => VType.Bool,
            "File" => VType.FileRecord,
            _ when unwrapped == "Set" || unwrapped.StartsWith("Set<", StringComparison.Ordinal) => VType.Set,
            _ when unwrapped.Length > 6 && unwrapped.StartsWith("List<", StringComparison.Ordinal) && unwrapped[^1] == '>'
                => VType.Seq(TypeOfDecl(unwrapped[5..^1])),
            _ when unwrapped == "List" || unwrapped.StartsWith("List<", StringComparison.Ordinal) => VType.Seq(VType.Str),
            _ => VType.Str
        };
    }

    /// <summary>The representation <see cref="RenderExpr"/> produces for <paramref name="e"/> (never advances tunable numbering).</summary>
    private static VType TypeOf(Expr e, ExprRenderContext ctx) => e switch
    {
        LiteralExpr { Value: int or long } => VType.Int,
        LiteralExpr { Value: double or float } => VType.Fix,
        LiteralExpr { Value: string } => VType.Str,
        LiteralExpr { Value: bool } => VType.Bool,
        LiteralExpr => VType.Unknown,
        TunableExpr => VType.Fix,
        IdentExpr { Name: "correlation_cost" } when ctx.IsGlobalInvariant => VType.Cents,
        IdentExpr { Name: "correlation_tokens" or "agent_steps" } when ctx.IsGlobalInvariant => VType.Int,
        IdentExpr id => IdentType(id.Name, ctx),
        MemberExpr m when IsEscalatedMember(m, ctx) => VType.Bool,
        MemberExpr m => TypeOf(m.Target, ctx).Member(m.Member),
        SetLiteralExpr => VType.Set,
        UnaryExpr { Op: "-" } u => TypeOf(u.Operand, ctx),
        UnaryExpr => VType.Bool,
        BinaryExpr { Op: "+" or "-" } b => Join(TypeOf(b.Left, ctx), TypeOf(b.Right, ctx), ctx.FloatEnc),
        BinaryExpr => VType.Bool,
        CallExpr c => c.FuncName switch
        {
            "size" or "len" or "count" => VType.Int,
            "is_empty" or "non_empty" or "not_empty" => VType.Bool,
            "min" or "max" when c.Args.Count == 2 => Join(TypeOf(c.Args[0], ctx), TypeOf(c.Args[1], ctx), ctx.FloatEnc),
            "abs" when c.Args.Count == 1 => TypeOf(c.Args[0], ctx),
            _ => VType.Str
        },
        _ => VType.Unknown
    };

    /// <summary>Same resolution order as <see cref="RenderIdent"/>.</summary>
    private static VType IdentType(string name, ExprRenderContext ctx)
    {
        if (ctx.QuantifierVar is not null && name == ctx.QuantifierVar) return ctx.Types?.GetValueOrDefault(name) ?? VType.Unknown;
        if (ctx.KeyField is not null && name == ctx.KeyField) return VType.Str;
        if (ctx.LocalAliases is not null && ctx.LocalAliases.ContainsKey(name)) return ctx.Types?.GetValueOrDefault(name) ?? VType.Unknown;
        if (ctx.StateVar is not null && ctx.StateFields is not null && ctx.StateFields.Contains(name)) return ctx.Types?.GetValueOrDefault(name) ?? VType.Unknown;
        return VType.Str;
    }

    /// <summary>Mixed Int/Float arithmetic yields a Float in the evaluator; here, Fix whenever either side is Fix, else the finer scale.</summary>
    private static VType Join(VType a, VType b, FloatEncoding enc)
    {
        if (enc.ScaleOf(a) is not long sa || enc.ScaleOf(b) is not long sb) return VType.Unknown;
        if (a.Kind == VKind.Fix || b.Kind == VKind.Fix) return VType.Fix;
        return sa >= sb ? a : b;
    }

    private static bool IsEscalatedMember(MemberExpr m, ExprRenderContext ctx) =>
        m.Member == "escalated" && m.Target is IdentExpr qid && qid.Name == ctx.QuantifierVar
        && (ctx.StateFields is null || !ctx.StateFields.Contains("escalated"));

    /// <summary>Rescales an already-rendered expression of <paramref name="type"/> to <paramref name="scale"/> (or pair Fix when <paramref name="enc"/> uses pairs).</summary>
    private static string RescaleRendered(string rendered, VType type, long scale, FloatEncoding enc)
    {
        if (enc.ScaleOf(type) is not long from) return rendered;
        if (enc.UsePairs && scale == enc.Scale)
        {
            if (type.Kind == VKind.Fix) return rendered;
            if (type.Kind == VKind.Int) return $"_ao_FOfInt({rendered})";
            if (type.Kind == VKind.Cents && enc.Scale % CentsScale == 0) return $"_ao_FOfCents({rendered})";
            throw new TlaEmitException($"cannot convert a {type} value to pair-encoded Float at scale {scale} exactly.");
        }
        if (from == scale) return rendered;
        if (scale % from != 0)
            throw new TlaEmitException($"cannot convert a {type} value to {scale}-unit precision exactly.");
        return $"({rendered} * {scale / from})";
    }

    /// <summary><paramref name="e"/> (of representation <paramref name="type"/>) at <paramref name="scale"/> units; literals are scaled at emit time.</summary>
    private static string Rescale(Expr e, VType type, long scale, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        if (enc.ScaleOf(type) is not long from) return RenderExpr(e, ctx);
        if (enc.UsePairs && scale == enc.Scale)
        {
            if (type.Kind == VKind.Fix) return RenderExpr(e, ctx);
            if (e is LiteralExpr { Value: int or long } litPair)
                return enc.FormatScaled((decimal)Convert.ToInt64(litPair.Value, CultureInfo.InvariantCulture) * enc.Scale, $"integer literal {litPair.Value}");
            return RescaleRendered(RenderExpr(e, ctx), type, scale, enc);
        }
        if (from == scale) return RenderExpr(e, ctx);
        if (scale % from != 0)
            throw new TlaEmitException($"cannot convert a {type} value to {scale}-unit precision exactly.");
        long factor = scale / from;
        if (e is LiteralExpr { Value: int or long } lit)
            return IntLit(CheckTlcInt((decimal)Convert.ToInt64(lit.Value, CultureInfo.InvariantCulture) * factor, $"integer literal {lit.Value}"));
        return $"({RenderExpr(e, ctx)} * {factor})";
    }

    /// <summary>
    /// Renders <paramref name="e"/> for a slot declared as <paramref name="target"/>: an Int stored in a Float slot is
    /// scaled, so every value of the slot has one representation (the evaluator compares Int and Float numerically).
    /// </summary>
    private static string RenderAs(Expr e, VType target, ExprRenderContext ctx, string what)
    {
        var enc = ctx.FloatEnc;
        var src = TypeOf(e, ctx);
        // A null (optional or missing) number stays null in any slot instead of being scaled.
        string KeepNull(string converted) => ctx.Emission.NullIsModelValue && e is IdentExpr or MemberExpr
            ? $"(IF _ao_IsNull({RenderExpr(e, ctx)}) THEN {NullValue} ELSE {converted})"
            : converted;
        if (target.Kind == VKind.Fix && src.IsNumeric && src.Kind != VKind.Fix)
            return KeepNull(Rescale(e, src, enc.Scale, ctx));
        if (enc.ScaleOf(target) is long ts && enc.ScaleOf(src) is long ss && ss != ts)
        {
            if (ss > ts || target.Kind != VKind.Fix)
                throw new TlaEmitException($"{what} stores a {src} value in a {target} slot; the TLA+ backend cannot represent it exactly. Declare the slot as Float.");
            return KeepNull(Rescale(e, src, ts, ctx));
        }
        return RenderExpr(e, ctx);
    }

    private static string RenderStateWrite(Expr e, string declared, VType target, VType source, ExprRenderContext ctx, string what)
    {
        if (e is LiteralExpr literal)
        {
            object? value;
            try { value = OrgValueTypes.CoerceState(literal.Value, declared); }
            catch (InvalidOperationException ex) { throw new TlaEmitException($"{what}: {ex.Message}"); }
            return value is null ? NullValue : FormatBoundValueForType(value, declared, ctx.FloatEnc);
        }
        if (declared is "Str" or "Id" or "Hash" && (source.IsNumeric || source.Kind == VKind.Bool))
            return RenderStateString(e, source, ctx, what);
        if (target != source && !(target.Kind == VKind.Fix && source.IsNumeric))
            throw new TlaEmitException($"{what} requires conversion from {source} to {declared}; use the BFS checker.");
        return RenderAs(e, target, ctx, what);
    }

    private static void CheckSetConversion(string typeName, string what)
    {
        var declared = OrgFile.UnwrapOptionalType(typeName);
        while (declared.StartsWith("List<", StringComparison.Ordinal) && declared.EndsWith('>'))
            declared = OrgFile.UnwrapOptionalType(declared[5..^1].Trim());
        if (declared.StartsWith("Set<", StringComparison.Ordinal) && declared is not ("Set<Str>" or "Set<Id>" or "Set<Role>" or "Set<Hash>"))
            throw new TlaEmitException($"{what} requires typed set conversion ({declared}); use the BFS checker.");
    }

    private static string RenderStateString(Expr e, VType type, ExprRenderContext ctx, string what)
    {
        if (type.Kind is VKind.Set or VKind.Seq or VKind.Record)
            throw new TlaEmitException($"{what} requires structured JSON conversion; use the BFS checker.");
        if (e is LiteralExpr literal)
            return literal.Value is null ? NullValue : Quote(Convert.ToString(literal.Value, CultureInfo.InvariantCulture)!);
        var rendered = RenderExpr(e, ctx);
        var text = ToStr(rendered, type, what);
        return ctx.Emission.NullIsModelValue && e is IdentExpr or MemberExpr
            ? $"(IF _ao_IsNull({rendered}) THEN {NullValue} ELSE {text})"
            : text;
    }

    /// <summary>The string the evaluator would use for a value of <paramref name="type"/> (`value.ToString()`).</summary>
    private static string ToStr(string rendered, VType type, string what) => type.Kind switch
    {
        VKind.Int => $"ToString({rendered})",
        VKind.Bool => $"(IF {rendered} THEN \"True\" ELSE \"False\")",
        VKind.Fix or VKind.Cents => throw new TlaEmitException($"{what} converts a {type} value to a string, which the TLA+ backend cannot reproduce exactly."),
        _ => rendered
    };

    private static string RenderExpr(Expr e, ExprRenderContext ctx) => e switch
    {
        LiteralExpr l => RenderLiteral(l.Value, ctx.FloatEnc),
        TunableExpr t => ctx.NextTunableParam is not null ? ctx.NextTunableParam() : ctx.FloatEnc.FormatExact(t.DefaultVal, "tunable default"),
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_cost" => ctx.GlobalCorr is { } gc ? Spent("correlationCostCents", gc) : "correlationCostCents",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_tokens" => ctx.GlobalCorr is { } gc ? Spent("correlationTokens", gc) : "correlationTokens",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "agent_steps" => ctx.GlobalCorr is { } gc ? Spent("agentSteps", gc) : "agentSteps",
        IdentExpr id => RenderIdent(id.Name, ctx),
        MemberExpr m when IsEscalatedMember(m, ctx) => "(_ao_k \\in escalated)",
        MemberExpr m => TypeOf(m.Target, ctx) is { IsPayload: true } pt
            ? $"{RenderExpr(m.Target, ctx)}.{ctx.Emission.PayloadId(m.Member, pt.Member(m.Member))}"
            : $"{RenderExpr(m.Target, ctx)}.{SafeId(m.Member)}",
        SetLiteralExpr s => RenderSetLiteral(s, ctx),
        UnaryExpr u => u.Op == "-"
            ? (TypeOf(u.Operand, ctx).Kind == VKind.Fix && ctx.FloatEnc.UsePairs ? ctx.FloatEnc.Neg(RenderExpr(u.Operand, ctx)) : $"(-({RenderExpr(u.Operand, ctx)}))")
            : $"~({RenderCond(u.Operand, ctx)})",
        BinaryExpr b => RenderBinary(b, ctx),
        CallExpr c => RenderCall(c, ctx),
        _ => "TRUE"
    };

    private static bool MentionsSpendTally(Expr e) => e switch
    {
        IdentExpr id => id.Name is "correlation_cost" or "correlation_tokens" or "agent_steps",
        BinaryExpr b => MentionsSpendTally(b.Left) || MentionsSpendTally(b.Right),
        UnaryExpr u => MentionsSpendTally(u.Operand),
        CallExpr c => c.Args.Any(MentionsSpendTally),
        MemberExpr m => MentionsSpendTally(m.Target),
        SetLiteralExpr s => s.Elements.Any(MentionsSpendTally),
        // Unknown expression shapes may hide a tally reference, so refuse them conservatively.
        LiteralExpr or TunableExpr => false,
        _ => true
    };

    // A local copied from the message parameter (`let copy = q`) holds the very same type instance (in both encodings).
    private static bool IsMsgAlias(string name, ExprRenderContext ctx) =>
        ctx.MsgParam is { } mp && ctx.Types is { } types && types.TryGetValue(name, out var at) && types.TryGetValue(mp, out var pt)
        && pt.Kind == VKind.Record && ReferenceEquals(at, pt);

    private static bool MayHaveFloatRounding(Expr e, ExprRenderContext ctx) => e switch
    {
        BinaryExpr { Op: "+" or "-" } b => TypeOf(b, ctx).Kind == VKind.Fix,
        UnaryExpr { Op: "-" } u => MayHaveFloatRounding(u.Operand, ctx),
        CallExpr { FuncName: "min" or "max" or "abs" } c => c.Args.Any(a => MayHaveFloatRounding(a, ctx)),
        IdentExpr id => (ctx.DirtyLocals is not null && ctx.DirtyLocals.Contains(id.Name))
            || (ctx.DirtyFloatFields is not null && ctx.DirtyFloatFields.Contains(id.Name)),
        MemberExpr { Target: IdentExpr mp } pm when ctx.MsgParam is not null && (mp.Name == ctx.MsgParam || IsMsgAlias(mp.Name, ctx))
            => ctx.DirtyMsgFields is not null && ctx.DirtyMsgFields.Contains(pm.Member),
        MemberExpr m => ctx.DirtyFloatFields is not null && m.Target is IdentExpr q && q.Name == ctx.QuantifierVar && ctx.DirtyFloatFields.Contains(m.Member),
        _ => false
    };

    private const string RoundingBoundaryMsg =
        "aorg: ordered Float comparison hit a boundary where IEEE double rounding may differ from TLA+ exact decimal; cannot represent it exactly; use the BFS checker";

    private const string EqBoundaryMsg =
        "aorg: Float equality comparison hit the 1e-9 tolerance boundary where IEEE double rounding may differ from TLA+ exact decimal; cannot represent it exactly; use the BFS checker";

    /// <summary>
    /// <paramref name="e"/> as a condition: an optional `Bool` may be null, which the kernel reads as false
    /// (`ToBool(null)`), so it is compared with TRUE instead of used directly.
    /// </summary>
    private static string RenderCond(Expr e, ExprRenderContext ctx) =>
        ctx.Emission.NullIsModelValue && e is IdentExpr or MemberExpr && TypeOf(e, ctx).Kind == VKind.Bool
            ? $"({RenderExpr(e, ctx)} = TRUE)"
            : RenderExpr(e, ctx);

    private static string RenderBinary(BinaryExpr b, ExprRenderContext ctx)
    {
        // An optional (or missing) value is the model value null, which the kernel treats as equal only to null;
        // rescaling, pair arithmetic or string conversion on it would stop TLC or misjudge it, so test it first.
        if (ctx.Emission.NullIsModelValue && b.Op is "==" or "!=" && NeedsNullGuard(TypeOf(b.Left, ctx), TypeOf(b.Right, ctx), ctx.FloatEnc))
        {
            var nullable = new[] { b.Left, b.Right }.Where(e => e is IdentExpr or MemberExpr).Select(e => $"_ao_IsNull({RenderExpr(e, ctx)})").ToList();
            if (nullable.Count > 0)
            {
                var whenNull = nullable.Count == 2 ? string.Join(" /\\ ", nullable) : "FALSE";
                var eq = $"(IF {string.Join(" \\/ ", nullable)} THEN {whenNull} ELSE {RenderBinaryCore(b with { Op = "==" }, ctx)})";
                return b.Op == "==" ? eq : $"~{eq}";
            }
        }
        return RenderBinaryCore(b, ctx);
    }

    // Numeric comparisons rescale both sides; a number or boolean compared with a string is converted to a string.
    private static bool NeedsNullGuard(VType lt, VType rt, FloatEncoding enc) =>
        (enc.ScaleOf(lt) is not null && enc.ScaleOf(rt) is not null)
        || ((lt.Kind == VKind.Str) != (rt.Kind == VKind.Str) && lt.Kind is VKind.Str or VKind.Int or VKind.Bool && rt.Kind is VKind.Str or VKind.Int or VKind.Bool);

    private static string RenderBinaryCore(BinaryExpr b, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        if (b.Op is "<" or "<=" or ">" or ">=" or "+" or "-" or "==" or "!=")
        {
            var lt = TypeOf(b.Left, ctx);
            var rt = TypeOf(b.Right, ctx);
            if (enc.ScaleOf(lt) is long ls && enc.ScaleOf(rt) is long rs)
            {
                bool isFix = lt.Kind == VKind.Fix || rt.Kind == VKind.Fix;
                if (isFix && enc.UsePairs)
                {
                    if (!ctx.SkipRoundingGuard && b.Op is "<" or "<=" or ">" or ">=" && enc.HasFloatRoundingRisk
                        && (MayHaveFloatRounding(b.Left, ctx) || MayHaveFloatRounding(b.Right, ctx)))
                        return RenderGuardedFloatCompare(b, lt, rt, enc.Scale, ctx);
                    var lx = Rescale(b.Left, lt, enc.Scale, ctx);
                    var rx = Rescale(b.Right, rt, enc.Scale, ctx);
                    if (!ctx.SkipRoundingGuard && b.Op is "==" or "!=" && enc.RoundingMargin > 0
                        && (MayHaveFloatRounding(b.Left, ctx) || MayHaveFloatRounding(b.Right, ctx)))
                    {
                        var hiBound = FloatEncoding.FormatPair((decimal)enc.EqTolerance + enc.RoundingMargin, "equality rounding bound");
                        var eqMsg = Quote(EqBoundaryMsg);
                        string eqExpr;
                        if (enc.EqTolerance > enc.RoundingMargin)
                        {
                            var loBound = FloatEncoding.FormatPair((decimal)enc.EqTolerance - enc.RoundingMargin, "equality rounding bound");
                            eqExpr = $"(LET _ao_d == _ao_FAbs(_ao_FSub({lx}, {rx})) IN IF _ao_FLt(_ao_d, {loBound}) THEN TRUE ELSE IF _ao_FLe(_ao_d, {hiBound}) THEN Assert(FALSE, {eqMsg}) ELSE FALSE)";
                        }
                        else
                        {
                            eqExpr = $"(LET _ao_d == _ao_FAbs(_ao_FSub({lx}, {rx})) IN IF _ao_FLe(_ao_d, {hiBound}) THEN Assert(FALSE, {eqMsg}) ELSE FALSE)";
                        }
                        return b.Op == "==" ? eqExpr : $"~{eqExpr}";
                    }
                    return b.Op switch
                    {
                        "+" => enc.Add(lx, rx),
                        "-" => enc.Sub(lx, rx),
                        _ => enc.Cmp(b.Op, lx, rx)
                    };
                }
                long s = Lcm(ls, rs);
                if (isFix && !ctx.SkipRoundingGuard && b.Op is "<" or "<=" or ">" or ">=" && enc.HasFloatRoundingRisk
                    && (MayHaveFloatRounding(b.Left, ctx) || MayHaveFloatRounding(b.Right, ctx)))
                    return RenderGuardedFloatCompare(b, lt, rt, s, ctx);
                var l = Rescale(b.Left, lt, s, ctx);
                var r = Rescale(b.Right, rt, s, ctx);
                if (isFix && b.Op is "==" or "!=" && s >= 1_000_000_000L)
                {
                    long tol = s / 1_000_000_000L;
                    var eqMsg = Quote(EqBoundaryMsg);
                    var eq = $"(LET _ao_d == (IF ({l}) - ({r}) < 0 THEN -(({l}) - ({r})) ELSE ({l}) - ({r})) IN IF _ao_d < {tol} THEN TRUE ELSE IF _ao_d = {tol} THEN Assert(FALSE, {eqMsg}) ELSE FALSE)";
                    return b.Op == "==" ? eq : $"~{eq}";
                }
                return $"({l} {MapOp(b.Op)} {r})";
            }
            // ValuesEqual compares a number or boolean with a string by its string form.
            if (b.Op is "==" or "!=" && (lt.Kind == VKind.Str) != (rt.Kind == VKind.Str) && lt.Kind is VKind.Str or VKind.Int or VKind.Bool && rt.Kind is VKind.Str or VKind.Int or VKind.Bool)
                return $"({ToStr(RenderExpr(b.Left, ctx), lt, "a comparison")} {MapOp(b.Op)} {ToStr(RenderExpr(b.Right, ctx), rt, "a comparison")})";
            // An untyped operand next to a number may be a scaled Float or judge probability; comparing it unscaled
            // would silently disagree with the kernel.
            if ((lt.Kind == VKind.Unknown && enc.ScaleOf(rt) is not null) || (rt.Kind == VKind.Unknown && enc.ScaleOf(lt) is not null)
                || (lt.Kind == VKind.Unknown && rt.Kind == VKind.Unknown && b.Op is "<" or "<=" or ">" or ">=" or "+" or "-" or "==" or "!="))
                throw new TlaEmitException($"`{b.Op}` on a value the TLA+ backend can't type; cannot represent it exactly; use the BFS checker");
        }
        // Lists are TLA+ sequences; membership and subset tests compare against their element set. The runtime compares
        // members by their string form, so elements are converted like the left operand of `in`.
        string AsSet(Expr e)
        {
            var rendered = RenderExpr(e, ctx);
            var type = TypeOf(e, ctx);
            if (type.Kind == VKind.Set)
                return $"{{IF _ao_IsNullStr(_ao_elem) THEN \"\" ELSE _ao_elem : _ao_elem \\in {rendered}}}";
            if (type.Kind != VKind.Seq) return rendered;
            var element = ToStr($"({rendered})[_ao_si]", type.Element ?? VType.Str, "a list element");
            return $"{{{element} : _ao_si \\in DOMAIN ({rendered})}}";
        }
        if (b.Op == "in")
        {
            // The runtime tests a null member by the empty string.
            var left = b.Left is IdentExpr or MemberExpr
                ? $"(IF {IsNullTest(RenderExpr(b.Left, ctx), TypeOf(b.Left, ctx))} THEN \"\" ELSE {ToStr(RenderExpr(b.Left, ctx), TypeOf(b.Left, ctx), "an `in` test")})"
                : ToStr(RenderExpr(b.Left, ctx), TypeOf(b.Left, ctx), "an `in` test");
            return $"({left} \\in {AsSet(b.Right)})";
        }
        if (b.Op == "subset_of")
            return $"({AsSet(b.Left)} {MapOp(b.Op)} {AsSet(b.Right)})";
        if (b.Op is "&&" or "||" or "implies")
            return $"({RenderCond(b.Left, ctx)} {MapOp(b.Op)} {RenderCond(b.Right, ctx)})";
        return $"({RenderExpr(b.Left, ctx)} {MapOp(b.Op)} {RenderExpr(b.Right, ctx)})";
    }

    /// <summary>
    /// Guards an ordered Float comparison whose operand involves Float arithmetic when binary64 rounding can flip the
    /// result: at an exact decimal tie (for non-dyadic arithmetic) or within <see cref="FloatEncoding.RoundingMargin"/>
    /// (when operand magnitude exceeds 53-bit precision relative to the spec's scale), TLC stops with an assertion
    /// instead of silently disagreeing with BFS/runtime.
    /// </summary>
    private static string RenderGuardedFloatCompare(BinaryExpr b, VType lt, VType rt, long scale, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        var msg = Quote(RoundingBoundaryMsg);
        string NearTiePred() => enc.RoundingMargin > 0
            ? enc.Cmp("<=", enc.Abs(enc.Sub("_ao_cl", "_ao_cr")), enc.FormatScaled(enc.RoundingMargin, "rounding margin"))
            : "(_ao_cl = _ao_cr)";
        string RenderOneSideArith(BinaryExpr arith, Expr other, VType otherType, bool arithOnLeft)
        {
            var at0 = TypeOf(arith.Left, ctx);
            var at1 = TypeOf(arith.Right, ctx);
            var a0 = Rescale(arith.Left, at0, scale, ctx);
            var a1 = Rescale(arith.Right, at1, scale, ctx);
            var sum = arith.Op == "+" ? enc.Add("_ao_la", "_ao_lb") : enc.Sub("_ao_la", "_ao_lb");
            var ov = Rescale(other, otherType, scale, ctx);
            var cl = arithOnLeft ? sum : ov;
            var cr = arithOnLeft ? ov : sum;
            var zero = enc.Zero;
            var conds = new List<string> { NearTiePred(), $"_ao_la # {zero}", $"_ao_lb # {zero}" };
            if (arith.Op == "-") conds.Add("_ao_la # _ao_lb");
            // When RoundingMargin == 0, every dyadic sum fits within binary64's 53-bit significand exactly.
            if (enc.RoundingMargin == 0 && enc.DyadicPred("_ao_la") is { } d0 && enc.DyadicPred("_ao_lb") is { } d1)
                conds.Add($"~({d0} /\\ {d1})");
            var cmp = enc.Cmp(b.Op, "_ao_cl", "_ao_cr");
            return $"(LET _ao_la == {a0} _ao_lb == {a1} _ao_cl == {cl} _ao_cr == {cr} IN IF {string.Join(" /\\ ", conds)} THEN Assert(FALSE, {msg}) ELSE {cmp})";
        }
        if (b.Left is BinaryExpr { Op: "+" or "-" } lb && !MayHaveFloatRounding(b.Right, ctx)
            && !MayHaveFloatRounding(lb.Left, ctx) && !MayHaveFloatRounding(lb.Right, ctx)
            && enc.ScaleOf(TypeOf(lb.Left, ctx)) is not null && enc.ScaleOf(TypeOf(lb.Right, ctx)) is not null)
            return RenderOneSideArith(lb, b.Right, rt, arithOnLeft: true);
        if (b.Right is BinaryExpr { Op: "+" or "-" } rb && !MayHaveFloatRounding(b.Left, ctx)
            && !MayHaveFloatRounding(rb.Left, ctx) && !MayHaveFloatRounding(rb.Right, ctx)
            && enc.ScaleOf(TypeOf(rb.Left, ctx)) is not null && enc.ScaleOf(TypeOf(rb.Right, ctx)) is not null)
            return RenderOneSideArith(rb, b.Left, lt, arithOnLeft: false);
        var l = Rescale(b.Left, lt, scale, ctx);
        var r = Rescale(b.Right, rt, scale, ctx);
        return $"(LET _ao_cl == {l} _ao_cr == {r} IN IF {NearTiePred()} THEN Assert(FALSE, {msg}) ELSE {enc.Cmp(b.Op, "_ao_cl", "_ao_cr")})";
    }

    /// <summary>The null test for a value of <paramref name="type"/> (only strings can be null in a Snowcat-typed module).</summary>
    private static string IsNullTest(string rendered, VType type) =>
        type.Kind == VKind.Str ? $"_ao_IsNullStr({rendered})" : $"_ao_IsNull({rendered})";

    /// <summary>Keep null distinct from the empty string for cardinality and equality.</summary>
    private static string RenderSetLiteral(SetLiteralExpr s, ExprRenderContext ctx)
    {
        if (s.Elements.Select(e => TypeOf(e, ctx).Kind).Distinct().Skip(1).Any())
            throw new TlaEmitException("A mixed-type set literal cannot be represented exactly; use the BFS checker.");
        return "{" + string.Join(", ", s.Elements.Select(e => RenderStateString(e, TypeOf(e, ctx), ctx, "a set element"))) + "}";
    }

    private static string RenderCall(CallExpr c, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        var types = c.Args.Select(a => TypeOf(a, ctx)).ToList();
        if (c.FuncName is "min" or "max" && c.Args.Count == 2 && enc.ScaleOf(types[0]) is long s0 && enc.ScaleOf(types[1]) is long s1)
        {
            bool isFix = types[0].Kind == VKind.Fix || types[1].Kind == VKind.Fix;
            long s = isFix && enc.UsePairs ? enc.Scale : Lcm(s0, s1);
            var x = Rescale(c.Args[0], types[0], s, ctx);
            var y = Rescale(c.Args[1], types[1], s, ctx);
            var cond = isFix && enc.UsePairs ? (c.FuncName == "min" ? enc.Cmp("<=", x, y) : enc.Cmp(">=", x, y)) : (c.FuncName == "min" ? $"{x} <= {y}" : $"{x} >= {y}");
            return $"(IF {cond} THEN {x} ELSE {y})";
        }
        var args = c.Args.Select(a => RenderExpr(a, ctx)).ToList();
        // Strings, sets and other values (counted as 0 / never empty by the evaluator) need different operators; null
        // (an optional or missing value) has size 0 and is empty.
        string Size(int i) => types[i].Kind switch
        {
            VKind.Str => $"(IF _ao_IsNullStr({args[i]}) THEN 0 ELSE Len({args[i]}))",
            VKind.Seq => $"(IF _ao_IsNull({args[i]}) THEN 0 ELSE Len({args[i]}))",
            VKind.Int or VKind.Fix or VKind.Cents or VKind.Bool or VKind.Record => "0",
            _ => $"(IF _ao_IsNull({args[i]}) THEN 0 ELSE Cardinality({args[i]}))"
        };
        string IsEmpty(int i) => types[i].Kind switch
        {
            VKind.Str => $"(_ao_IsNullStr({args[i]}) \\/ {args[i]} = \"\")",
            VKind.Seq => $"(_ao_IsNull({args[i]}) \\/ {args[i]} = << >>)",
            VKind.Int or VKind.Fix or VKind.Cents or VKind.Bool or VKind.Record => $"_ao_IsNull({args[i]})",
            _ => $"(_ao_IsNull({args[i]}) \\/ {args[i]} = {{}})"
        };
        return c.FuncName switch
        {
            "size" or "len" or "count" when args.Count == 1 => Size(0),
            "is_empty" when args.Count > 0 => IsEmpty(0),
            "not_empty" or "non_empty" when args.Count > 0 => $"~{IsEmpty(0)}",
            "min" when args.Count == 2 => $"(IF {args[0]} <= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "max" when args.Count == 2 => $"(IF {args[0]} >= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "abs" when args.Count == 1 => types[0].Kind == VKind.Fix && enc.UsePairs ? enc.Abs(args[0]) : $"(IF {args[0]} < 0 THEN -({args[0]}) ELSE {args[0]})",
            _ => $"{SafeId(c.FuncName)}({string.Join(", ", args)})"
        };
    }

    private static string RenderIdent(string name, ExprRenderContext ctx)
    {
        if (ctx.QuantifierVar is not null && name == ctx.QuantifierVar) return ctx.QuantifierAlias ?? SafeId(name);
        if (ctx.KeyField is not null && name == ctx.KeyField) return "_ao_key";
        if (ctx.LocalAliases is not null && ctx.LocalAliases.TryGetValue(name, out var alias)) return alias;
        if (ctx.StateVar is not null && ctx.StateFields is not null && ctx.StateFields.Contains(name)) return $"{ctx.StateVar}.{SafeId(name)}";
        // The evaluator reads any other bare name (an enum or choice option, a role) as that string.
        return Quote(name);
    }
}
