using System.Numerics;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Verify;

// Mirrors autoorg_core.z3_verifier. Reals overapproximate finite doubles so
// coverage and exclusivity must hold even between representable values.
internal sealed class DecisionSmt
{
    private enum Sort { Bool, Int, Real, Symbol }
    private readonly record struct Term(string Text, Sort Sort);
    private sealed class Unsupported : Exception;

    private readonly Dictionary<string, Term> _names = [];
    private readonly Dictionary<string, Term> _symbols = [];
    private readonly Dictionary<string, string> _inputs = [];
    private readonly HashSet<string> _enumInputs = [];
    private int _tunableIndex;
    private string _decisionName = "";
    private readonly List<string> _floats = [];
    private readonly List<string> _overflow = [];
    private readonly StringBuilder _commands = new();

    private Term Declare(string label, Sort sort)
    {
        var id = $"v{_inputs.Count}";
        _inputs.Add(id, label);
        if (sort == Sort.Symbol) _enumInputs.Add(id);
        _commands.AppendLine($"(declare-const {id} {(sort == Sort.Symbol ? Sort.Int : sort)})");
        return new(id, sort);
    }

    // Source strings never become SMT syntax. Distinct strings have distinct integer IDs.
    private Term Symbol(string value)
    {
        if (!_symbols.TryGetValue(value, out var symbol))
            _symbols[value] = symbol = new(Integer(_symbols.Count), Sort.Symbol);
        return symbol;
    }

    private static string Integer(BigInteger value) => value.Sign < 0
        ? $"(- {BigInteger.Abs(value)})" : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Exact binary64 rational, including subnormal numbers.
    private static string Real(double value)
    {
        if (!double.IsFinite(value)) throw new Unsupported();
        if (value == 0) return "0.0";
        int shift = Math.Max(-1022, Math.ILogB(value)) - 52;
        var mantissa = new BigInteger(Math.ScaleB(value, -shift));
        return shift >= 0 ? $"(to_real {Integer(mantissa << shift)})"
            : $"(/ {Integer(mantissa)} {BigInteger.One << -shift})";
    }

    private static string Boolean(Term term) => term.Sort == Sort.Bool ? term.Text : throw new Unsupported();

    private Term Compile(Expr expr)
    {
        switch (expr)
        {
            case LiteralExpr { Value: bool b }: return new(b ? "true" : "false", Sort.Bool);
            case LiteralExpr { Value: int i }: return new(Integer(i), Sort.Int);
            case LiteralExpr { Value: double d }: return new(Real(d), Sort.Real);
            case LiteralExpr { Value: string s }: return Symbol(s);
            case IdentExpr ident when _names.TryGetValue(ident.Name, out var term): return term;
            // A Judgment field may be absent or nonnumeric. A fresh Real
            // would silently exclude those runtime inputs.
            case MemberExpr: throw new Unsupported();
            case TunableExpr t when t.MinVal <= t.DefaultVal && t.DefaultVal <= t.MaxVal:
                var x = Declare($"{_decisionName}#{_tunableIndex++}", Sort.Real);
                _commands.AppendLine($"(assert (<= {Real(t.MinVal)} {x.Text} {Real(t.MaxVal)}))");
                return x;
            case UnaryExpr { Op: "!" } u: return new($"(not {Boolean(Compile(u.Operand))})", Sort.Bool);
            case BinaryExpr b: return Binary(b.Op, Compile(b.Left), Compile(b.Right));
            default: throw new Unsupported();
        }
    }

    private Term Binary(string op, Term left, Term right)
    {
        var (a, l) = left;
        var (b, r) = right;
        bool numeric = l is Sort.Int or Sort.Real && r is Sort.Int or Sort.Real;
        if (op is "&&" or "||" or "implies")
        {
            var connective = op == "&&" ? "and" : op == "||" ? "or" : "=>";
            return new($"({connective} {Boolean(left)} {Boolean(right)})", Sort.Bool);
        }
        if (op is "==" or "!=")
        {
            if (l != r && !numeric) throw new Unsupported();
            // abs(roundToBinary64(a-b)) < 1e-9 includes the midpoint tie.
            var eq = numeric && (l == Sort.Real || r == Sort.Real)
                ? $"(<= (abs (- {a} {b})) (/ (+ {Real(1e-9)} {Real(Math.BitDecrement(1e-9))}) 2))"
                : $"(= {a} {b})";
            return new(op == "==" ? eq : $"(not {eq})", Sort.Bool);
        }
        if (numeric && op is "<" or "<=" or ">" or ">=") return new($"({op} {a} {b})", Sort.Bool);
        if (l == Sort.Int && r == Sort.Int && op is "+" or "-")
        {
            var sum = $"({op} {a} {b})";
            _overflow.Add($"(not (<= (- 2147483648) {sum} 2147483647))");
            return new(sum, Sort.Int);
        }
        throw new Unsupported();
    }

    // false means unsupported. A counterexample, timeout or solver failure cannot count as a proof.
    internal bool TryCheck(SmtSession solver, DecisionDecl decision, IReadOnlyList<EnumDecl> enums)
    {
        try
        {
            foreach (var e in enums)
                foreach (var value in e.Values) _names[value] = Symbol(value);
            foreach (var p in decision.Params)
            {
                _names.Remove(p.Name);
                var domain = enums.FirstOrDefault(e => e.Name == p.TypeName);
                if (domain != null)
                {
                    if (domain.Values.Count == 0) throw new Unsupported();
                    var x = _names[p.Name] = Declare(p.Name, Sort.Symbol);
                    var choices = domain.Values.Select(v => $"(= {x.Text} {Symbol(v).Text})");
                    _commands.AppendLine($"(assert (or {string.Join(" ", choices)}))");
                }
                else if (p.TypeName is "Int" or "Bool" or "Float")
                {
                    var sort = p.TypeName == "Float" ? Sort.Real : p.TypeName == "Bool" ? Sort.Bool : Sort.Int;
                    var x = _names[p.Name] = Declare(p.Name, sort);
                    if (sort == Sort.Real) _floats.Add(x.Text);
                    if (sort == Sort.Int) _commands.AppendLine($"(assert (<= (- 2147483648) {x.Text} 2147483647))");
                }
            }
            _decisionName = decision.Name;
            var rows = new List<string>();
            foreach (var row in decision.Rows)
            {
                rows.Add(Boolean(Compile(row.Condition)));
                ExprEvaluator.SkipTunables(row.Result, () => _tunableIndex++);
            }
            solver.Reset(false);
            solver.Send(_commands.ToString());
            if (_overflow.Count > 0 && Satisfiable($"(or {string.Join(" ", _overflow)})", null)) return false;
            var matches = string.Join(" ", rows.Select(row => $"(ite {row} 1 0)"));
            solver.Send($"(define-fun hits () Int (+ 0 0 {matches}))");
            // An inconclusive coverage check must not mask a real overlap.
            bool inconclusive = Satisfiable("(= hits 0)", "UniversalCompleteness");
            if (decision.HitPolicy == "unique")
                inconclusive |= Satisfiable("(> hits 1)", "UniversalMutualExclusion");
            return !inconclusive;
        }
        catch (Unsupported) { return false; }

        bool Satisfiable(string constraint, string? property)
        {
            solver.Send($"(push 1)\n(assert {constraint})");
            try { return Query(property); }
            finally { solver.Send("(pop 1)"); }
        }

        bool Query(string? property)
        {
            var result = solver.CheckSat();
            if (result == SmtSat.Unknown) throw new SmtSolverException($"{decision.Name}: Z3 returned unknown.");
            if (result == SmtSat.Sat && property != null)
            {
                // The Real relaxation may find a gap strictly between adjacent
                // doubles. Replay with each Float rounded to binary64. Tunables
                // deliberately remain continuous. A spurious witness is inconclusive.
                if (_floats.Count != 0)
                {
                    var model = solver.GetValues(_floats);
                    for (int i = 0; i < _floats.Count; i++)
                    {
                        var rounded = $"((_ to_fp 11 53) RNE {model[i]})";
                        solver.Send($"(assert (and (not (fp.isInfinite {rounded})) (= {_floats[i]} (fp.to_real {rounded}))))");
                    }
                    if (solver.CheckSat() != SmtSat.Sat) return true;
                }
                var values = solver.GetValues(_inputs.Keys.ToArray());
                var witness = _inputs.Zip(values, (input, value) =>
                {
                    var display = _enumInputs.Contains(input.Key)
                        ? _symbols.Single(pair => pair.Value.Text == value.Atom).Key
                        : value.ToString();
                    return $"{input.Value}={display}";
                });
                throw new SmtSolverException($"{decision.Name}:{property}: {string.Join(", ", witness)}");
            }
            return result == SmtSat.Sat;
        }
    }
}
