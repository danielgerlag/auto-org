namespace AutoOrg.Core;

/// <summary>Checks recurring claims before exploration, including predicates on unreachable states.</summary>
public static class TemporalBindings
{
    public static IReadOnlyList<StaticDiagnostic> Validate(OrgSpec spec, VerifyDecl verify)
    {
        if (!verify.HasMonitors) return [];
        var errors = new List<StaticDiagnostic>();
        void Error(string message) => errors.Add(new("ERROR", "AORG031", $"Verify '{verify.Name}': {message}"));

        if (spec.Verifications.Count(v => v.Name == verify.Name) > 1)
            Error("duplicate verify block name.");

        var names = verify.Invariants.Concat(verify.Temporals).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        names.UnionWith(verify.EffectList.Select(e => e.Name));
        void CheckName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
                Error($"empty or duplicate property name '{name}'.");
        }

        foreach (var claim in verify.Responses ?? [])
        {
            CheckName(claim.Name);
            if (claim.WithinSteps is < 0)
                Error($"temporal '{claim.Name}' requires a nonnegative deadline in steps.");
            if (spec.Actors.Where(a => a.Name == claim.TargetCollection).ToList() is not [var actor])
            {
                Error($"temporal '{claim.Name}' references unknown or ambiguous actor '{claim.TargetCollection}'.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(claim.QuantifierVar) || claim.QuantifierVar is "true" or "false" or "tunable")
                Error($"temporal '{claim.Name}' has invalid variable '{claim.QuantifierVar}'.");
            ValidatePredicate(spec, actor, claim.QuantifierVar, claim.Trigger,
                reason => Error($"temporal '{claim.Name}' trigger: {reason}"));
            ValidatePredicate(spec, actor, claim.QuantifierVar, claim.Response,
                reason => Error($"temporal '{claim.Name}' response: {reason}"));
            if (claim.Ranking is { } rank)
            {
                if (claim.WithinSteps is not null)
                    Error($"temporal '{claim.Name}': fair delivery cannot prove a step deadline; declare a separate bounded response.");
                if (actor.StateFields.Where(f => f.Name == rank.Field).ToList() is not [{ TypeName: "Int" }])
                    Error($"temporal '{claim.Name}': rank '{actor.Name}.{rank.Field}' must be a unique Int state field.");
                if (spec.Messages.Count(m => m.Name == rank.FairDelivery) != 1 ||
                    actor.Handlers.Where(h => h.HandlerKind == "message" && h.MsgType == rank.FairDelivery).ToList()
                        is not [var handler] || !handler.AllowedSources.Contains(actor.Name))
                    Error($"temporal '{claim.Name}': fair_delivery requires a unique '{rank.FairDelivery}' handler accepting messages from '{actor.Name}'.");
            }
        }

        foreach (var claim in verify.Precedences ?? [])
        {
            CheckName(claim.Name);
            ValidatePrecedence(spec, claim, reason => Error($"temporal '{claim.Name}': {reason}"));
        }
        return errors;
    }

    private static bool IsPrimitive(string type) => type is "Id" or "Str" or "Hash" or "Bool" or "Int" or "Float";

    private static bool IsScalar(OrgSpec spec, string type) =>
        IsPrimitive(type) || spec.Enums.Any(e => e.Name == type && e.Values.Count > 0);

    private static void ValidatePrecedence(OrgSpec spec, PrecedenceAssertion claim, Action<string> error)
    {
        IReadOnlyList<FieldDecl>? PayloadFields(string name)
        {
            if (spec.Messages.Where(m => m.Name == name).ToList() is [var msg]) return msg.Fields;
            if (spec.RoleTaskDecls.Where(rt => rt.Name == name).ToList() is [var rt])
            {
                var fields = new List<FieldDecl>
                {
                    new("role", "Str"),
                    new("principal", "Str"),
                    new("hash", "Hash")
                };
                foreach (var rf in rt.ResponseFields) fields.Add(new(rf.Name, rf.TypeName));
                // Include key fields from actors that handle this role_task
                foreach (var actor in spec.Actors.Where(a => a.KeyBy is not null && a.Handlers.Any(h => h.MsgType == rt.Name)))
                    if (!fields.Any(f => f.Name == actor.KeyBy!.Name))
                        fields.Add(actor.KeyBy!);
                return fields;
            }
            error($"unknown or ambiguous message or role_task '{name}'.");
            return null;
        }

        var messageFields = PayloadFields(claim.Message);
        var prerequisiteFields = PayloadFields(claim.Prerequisite);
        if (messageFields is null || prerequisiteFields is null) return;
        if (claim.Matching.Count == 0)
            error("matching requires at least one field.");
        var matching = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in claim.Matching)
        {
            if (string.IsNullOrWhiteSpace(field) || !matching.Add(field))
                error($"empty or duplicate matching field '{field}'.");
            else if (messageFields.Where(f => f.Name == field).ToList() is not [var left] ||
                     prerequisiteFields.Where(f => f.Name == field).ToList() is not [var right])
                error($"matching field '{field}' must be declared exactly once on both '{claim.Message}' and '{claim.Prerequisite}'.");
            else if (left.TypeName != right.TypeName)
                error($"matching field '{field}' has different types '{left.TypeName}' and '{right.TypeName}'.");
            else if (!IsScalar(spec, left.TypeName))
                error($"matching field '{field}' has unsupported type '{left.TypeName}'; expected a scalar or enum.");
        }

        foreach (var id in messageFields.Where(f => f.TypeName == "Id"))
            if (prerequisiteFields.Contains(id) && !matching.Contains(id.Name))
                error($"matching must include shared Id field '{id.Name}'.");
    }

    // ExprEvaluator intentionally treats unused identifiers as strings and coerces non-Bool conditions.
    // Check both sides statically, even when short-circuiting would hide an invalid operand.
    private static void ValidatePredicate(OrgSpec spec, ActorDecl actor, string variable, Expr predicate, Action<string> error)
    {
        string? Invalid(string reason)
        {
            error(reason);
            return null;
        }

        bool EnumValue(string type, string value) =>
            !IsPrimitive(type) && spec.Enums.Any(e => e.Name == type && e.Values.Contains(value));

        string? CompareSymbol(IdentExpr symbol, Expr operand)
        {
            var type = TypeOf(operand);
            if (type is null) return null;
            return symbol.Name != variable && EnumValue(type, symbol.Name) ? "Bool"
                : Invalid($"'{symbol.Name}' is not an enum value of '{type}'.");
        }

        string? TypeOf(Expr expr)
        {
            switch (expr)
            {
                case LiteralExpr { Value: bool }: return "Bool";
                case LiteralExpr { Value: int }: return "Int";
                case LiteralExpr { Value: double d } when double.IsFinite(d): return "Float";
                case LiteralExpr { Value: string }: return "Str";
                case MemberExpr { Target: IdentExpr id, Member: var field }:
                    if (id.Name != variable)
                        return Invalid($"unknown variable '{id.Name}'; expected '{variable}'.");
                    var fields = actor.StateFields.Where(f => f.Name == field).ToList();
                    if (fields.Count == 0 && field == "escalated") return "Bool";
                    if (fields is not [var state])
                        return Invalid($"unknown or ambiguous state field '{actor.Name}.{field}'.");
                    return IsScalar(spec, state.TypeName) ? state.TypeName
                        : Invalid($"unsupported state field type '{state.TypeName}' for '{actor.Name}.{field}'.");
                case UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int or double } number }:
                    return TypeOf(number);
                case UnaryExpr { Op: "!" } unary:
                    return TypeOf(unary.Operand) switch
                    {
                        null => null,
                        "Bool" => "Bool",
                        _ => Invalid("'!' requires a Bool operand.")
                    };
                case BinaryExpr("==" or "!=", IdentExpr symbol, var operand):
                    return CompareSymbol(symbol, operand);
                case BinaryExpr("==" or "!=", var operand, IdentExpr symbol):
                    return CompareSymbol(symbol, operand);
                case BinaryExpr binary:
                    var left = TypeOf(binary.Left);
                    var right = TypeOf(binary.Right);
                    if (left is null || right is null) return null;
                    bool numeric = left is "Int" or "Float" && right is "Int" or "Float";
                    bool valid = binary.Op switch
                    {
                        "&&" or "||" or "implies" => left == "Bool" && right == "Bool",
                        "<" or "<=" or ">" or ">=" => numeric,
                        "==" or "!=" => left == right || numeric ||
                            MatchesString(binary.Left, right) || MatchesString(binary.Right, left),
                        _ => false
                    };
                    return valid ? "Bool" : Invalid($"unsupported operator or operand types: {left} {binary.Op} {right}.");
                case IdentExpr id: return Invalid($"unbound symbol '{id.Name}'.");
                case CallExpr call: return Invalid($"unsupported function '{call.FuncName}'.");
                default: return Invalid($"unsupported expression '{expr}'.");
            }
        }

        bool MatchesString(Expr expr, string type) => expr is LiteralExpr { Value: string text } &&
            (type is "Id" or "Hash" || EnumValue(type, text));

        if (TypeOf(predicate) is { } actual && actual != "Bool")
            error($"expected a Bool predicate, got '{actual}'.");
    }
}
