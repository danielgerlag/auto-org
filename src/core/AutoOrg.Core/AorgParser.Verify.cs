using System.Globalization;

namespace AutoOrg.Core;

public sealed partial class AorgParser
{
    private static readonly Dictionary<string, string> VerifyOptions = new(StringComparer.Ordinal)
    {
        ["max_mailboxes"] = "MaxMailboxes",
        ["max_agent_steps"] = "MaxAgentSteps",
        ["max_repeat_ticks"] = "MaxRepeatTicks",
        ["max_suspended_turns"] = "MaxSuspendedTurns",
        ["max_states"] = "MaxStates",
        ["max_world_inputs_per_key"] = "MaxWorldInputsPerKey",
        ["max_agent_emits_per_activation"] = "MaxAgentEmitsPerActivation",
        ["agent_step_cost_usd"] = "AgentStepCostUsd",
        ["agent_step_tokens"] = "AgentStepTokens",
        ["agent_key_pinning"] = "AgentKeyPinning",
        ["auto_domains"] = "AutoDomains",
        ["fail_on_vacuity"] = "FailOnVacuity",
        ["fair_delivery_per_key"] = VerifyDecl.FairDeliveryPerKeyBound,
        ["symmetry_reduction"] = "SymmetryReduction",
        ["partial_order_reduction"] = "PartialOrderReduction"
    };

    internal static bool IsScalarVerifyBound(string name) => VerifyOptions.ContainsValue(name);

    private void ParseVerifyBounds(Dictionary<string, IReadOnlyList<object>> bounds)
    {
        Expect("{");
        while (!Match("}"))
        {
            var start = Peek();
            var name = ExpectQualifiedIdent();
            Expect(":");
            if (VerifyOptions.TryGetValue(name, out var option))
            {
                var value = ParseBoundValue();
                bool valid = name switch
                {
                    "auto_domains" or "agent_key_pinning" or "fail_on_vacuity" or "fair_delivery_per_key"
                        or "symmetry_reduction" or "partial_order_reduction" => value is bool,
                    "agent_step_cost_usd" => value is int or double,
                    _ => value is int
                };
                if (!valid)
                    throw new FormatException($"Line {start.Line}: Invalid scalar value for '{name}'.");
                bounds[option] = [value];
                continue;
            }

            if (IsScalarVerifyBound(name))
                throw new FormatException($"Line {start.Line}: Use a snake_case scalar option instead of '{name}'.");
            Expect("{");
            var values = new List<object>();
            while (Peek() is not { Kind: "SYM", Text: "}" })
            {
                values.Add(ParseBoundValue());
                Match(",");
            }
            Expect("}");
            bounds[name] = values;
        }
    }

    private object ParseBoundValue()
    {
        bool negative = Peek().Kind == "SYM" && Match("-");
        var t = Next();
        if (t.Kind == "NUMBER")
        {
            if (int.TryParse(t.Text, CultureInfo.InvariantCulture, out var i)) return negative ? -i : i;
            return (negative ? -1.0 : 1.0) * double.Parse(t.Text, CultureInfo.InvariantCulture);
        }
        if (negative || t.Kind is not ("IDENT" or "STRING"))
            throw new FormatException($"Line {t.Line}: Expected a bound value, got '{t.Text}'.");
        if (t.Kind == "IDENT" && t.Text is "true" or "false") return t.Text == "true";
        return t.Text;
    }

    private void ParseActorProperties(IReadOnlyList<ActorDecl> actors, List<NamedAssertion> invariants,
        List<ResponseAssertion> responses)
    {
        var target = Peek();
        var actor = ExpectIdent();
        if (actor == "__global__")
            throw new FormatException($"Line {target.Line}: 'for' cannot quantify over reserved target '__global__'.");
        var fields = actors.FirstOrDefault(a => a.Name == actor)?.StateFields
            .Select(f => f.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        fields.Add("escalated");

        Expect("{");
        do
        {
            var start = Peek();
            bool recurring = Match("whenever");
            if (!recurring) Expect("invariant");
            var name = ExpectIdent();
            Expect(":");
            if (recurring)
                responses.Add(Mark(ParseResponse(name, actor, fields: fields), start));
            else
            {
                var predicate = ParseExpr();
                var variable = ActorVariable(predicate);
                var assertion = new NamedAssertion(name, variable, actor, QualifyFields(predicate, fields, variable));
                AorgSourceMap.RecordTarget(assertion, new(target.Line, target.Col, target.EndLine, target.EndCol, _sourceFile));
                invariants.Add(Mark(assertion, start));
            }
        } while (!Match("}"));
    }

    private ResponseAssertion ParseResponse(string property, string actor, string? variable = null, HashSet<string>? fields = null)
    {
        var trigger = ParseExpr();
        Expect("eventually");
        var response = ParseExpr();
        variable ??= ActorVariable(trigger, response);
        if (fields is not null)
        {
            trigger = QualifyFields(trigger, fields, variable);
            response = QualifyFields(response, fields, variable);
        }
        int? within = null;
        if (Match("within"))
        {
            var n = Next();
            if (n.Kind != "NUMBER" || !int.TryParse(n.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int steps))
                throw new FormatException($"Line {n.Line}: Expected a non-negative integer step bound.");
            Expect("steps");
            within = steps;
        }
        ResponseRanking? ranking = null;
        if (Match("decreases"))
        {
            if (fields is null)
            {
                Expect(variable);
                Expect(".");
            }
            var field = ExpectIdent();
            Expect("under");
            Expect("fair_delivery");
            ranking = new(field, ExpectIdent());
        }
        return new ResponseAssertion(property, variable, actor, trigger, response, within) { Ranking = ranking };
    }

    // A role, enum value or typo in the user's predicate must not become an implicit binder.
    private static string ActorVariable(params Expr[] predicates)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var predicate in predicates)
            AorgSyntax.Walk(predicate, expr => { if (expr is IdentExpr id) names.Add(id.Name); });
        var variable = "self";
        while (names.Contains(variable)) variable += "_";
        return variable;
    }

    private static Expr QualifyFields(Expr predicate, HashSet<string> fields, string variable) =>
        RewriteProofExpr(predicate, (expr, _) => expr is IdentExpr id && fields.Contains(id.Name)
            ? new MemberExpr(new IdentExpr(variable), id.Name) : expr);

    private void ParseEffectBlock(IReadOnlyList<ToolDecl> tools, List<EffectAssertion> effects)
    {
        var start = Peek();
        var operation = ExpectQualifiedIdent();
        int dot = operation.LastIndexOf('.');
        if (dot <= 0) throw new FormatException($"Line {start.Line}: Expected Tool.op in effect block.");
        var tool = operation[..dot];
        var op = operation[(dot + 1)..];
        Expect("from");
        var actor = ExpectIdent();
        // Unknown or ambiguous operations remain proof-reference diagnostics, not parse errors.
        var declaration = tools.FirstOrDefault(t => t.Name == tool)?.OpDecls.FirstOrDefault(o => o.Name == op);
        var arguments = declaration?.Params.Select(p => p.Name).ToArray() ?? [];

        Expr ExpandApproval(Expr expr, SourceSpan? span)
        {
            if (expr is not CallExpr { FuncName: "approved_by" } call) return expr;
            if (call.Args.Count != 1)
                throw new FormatException($"Line {span?.Line ?? start.Line}: Expected approved_by(Role).");
            return call with { Args = [call.Args[0], .. arguments.Select(a => new IdentExpr(a))] };
        }

        Expect("{");
        do
        {
            var item = Peek();
            bool once = Match("at_most_once");
            if (!once) Expect("invariant");
            var name = ExpectIdent();
            Expect(once ? "by" : ":");
            effects.Add(Mark(new EffectAssertion(name, tool, op, actor, arguments,
                once ? null : RewriteProofExpr(ParseExpr(), ExpandApproval), once ? ExpectIdent() : null), item));
        } while (!Match("}"));
    }

    private static Expr RewriteProofExpr(Expr expr, Func<Expr, SourceSpan?, Expr> transform)
    {
        Expr Walk(Expr node)
        {
            var span = AorgSourceMap.Get(node);
            var result = transform(node switch
            {
                MemberExpr m => m with { Target = Walk(m.Target) },
                SetLiteralExpr s => s with { Elements = s.Elements.Select(Walk).ToList() },
                UnaryExpr u => u with { Operand = Walk(u.Operand) },
                BinaryExpr b => b with { Left = Walk(b.Left), Right = Walk(b.Right) },
                CallExpr c => c with { Args = c.Args.Select(Walk).ToList() },
                _ => node
            }, span);
            if (span is not null && !ReferenceEquals(node, result)) AorgSourceMap.Record(result, span);
            return result;
        }
        return Walk(expr);
    }
}
