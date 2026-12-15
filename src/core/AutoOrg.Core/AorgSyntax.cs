using System.Globalization;
using System.Text;

namespace AutoOrg.Core;

/// <summary>
/// Renders AST expressions and statements back into `.aorg` surface syntax (single line). Used for human-facing
/// diagnostics such as counterexample guard explanations and mutation-testing reports.
/// </summary>
public static class AorgSyntax
{
    public static string Print(Expr e) => Print(e, 0);

    public static bool ContainsApproval(Expr? predicate) => predicate switch
    {
        CallExpr call => call.FuncName == "approved_by" || call.Args.Any(ContainsApproval),
        UnaryExpr unary => ContainsApproval(unary.Operand),
        BinaryExpr binary => ContainsApproval(binary.Left) || ContainsApproval(binary.Right),
        SetLiteralExpr set => set.Elements.Any(ContainsApproval),
        _ => false
    };

    private static int Precedence(Expr e) => e switch
    {
        BinaryExpr b => BinaryPrecedence(b.Op),
        UnaryExpr => 6,
        _ => 7
    };

    private static int BinaryPrecedence(string op) => op switch
    {
        "implies" => 1,
        "||" => 2,
        "&&" => 3,
        "==" or "!=" or "<=" or ">=" or "<" or ">" or "in" or "subset_of" => 4,
        "+" or "-" => 5,
        _ => 4
    };

    private static string Print(Expr e, int minPrec)
    {
        var text = e switch
        {
            LiteralExpr l => Literal(l.Value),
            TunableExpr t => $"tunable({Num(t.DefaultVal)}, {Num(t.MinVal)}..{Num(t.MaxVal)})",
            IdentExpr i => i.Name,
            MemberExpr m => $"{Print(m.Target, 7)}.{m.Member}",
            SetLiteralExpr s => "{" + string.Join(", ", s.Elements.Select(x => Print(x, 0))) + "}",
            UnaryExpr u => u.Op + Print(u.Operand, 6),
            BinaryExpr b => b.Op == "implies"
                // `implies` is right-associative in the parser; parenthesize binary operands for readability
                ? $"{Print(b.Left, b.Left is BinaryExpr ? 8 : 2)} implies {Print(b.Right, b.Right is BinaryExpr ? 8 : 1)}"
                : $"{Print(b.Left, BinaryPrecedence(b.Op))} {b.Op} {Print(b.Right, BinaryPrecedence(b.Op) + 1)}",
            CallExpr c => $"{c.FuncName}({string.Join(", ", c.Args.Select(x => Print(x, 0)))})",
            _ => e.ToString() ?? "?"
        };
        return Precedence(e) < minPrec ? $"({text})" : text;
    }

    /// <summary>One-line rendering of a statement header (nested `if` bodies are elided).</summary>
    public static string Print(ActorStmt st) => st switch
    {
        RequireStmt r => $"require {Print(r.Condition)}",
        StashUntilStmt su => $"stash_until {Print(su.Condition)}",
        AssignStmt a => a.SetAdd ? $"{a.TargetField} += {Print(a.Value)}" : $"{a.TargetField} = {Print(a.Value)}",
        LetJudgeStmt lj => $"let {lj.VarName} = judge {lj.JudgeName}({Args(lj.Args)})",
        LetDecideStmt ld => $"let {ld.VarName} = decide {ld.DecisionName}({Args(ld.Args)})",
        LetExternStmt le => $"let {le.VarName} = extern {le.ExternName}({Args(le.Args)})",
        LetCallStmt lc => lc.VarName is null
            ? $"call {lc.ToolName}.{lc.OpName}({Args(lc.Args)})"
            : $"let {lc.VarName} = call {lc.ToolName}.{lc.OpName}({Args(lc.Args)})",
        AppendMemoryStmt am => $"append {am.MemoryName}({Print(am.EntryExpr)})",
        CurateMemoryStmt cm => $"curate {cm.MemoryName}({Print(cm.EntryExpr)})",
        EmitStmt em => $"emit {em.MsgType}({Args(em.Args)}) -> {string.Join(", ", em.Targets)}",
        RequestApprovalStmt ra => $"request_approval {Print(ra.RolesExpr)} on_hash {Print(ra.PayloadHashExpr)}",
        EscalateStmt es => $"escalate {es.RoleName} reason {Literal(es.Reason)}",
        IfStmt i => $"if {Print(i.Condition)} {{ … }}" + (i.ElseBranch.Count > 0 ? " else { … }" : ""),
        ScheduleTimerStmt t => $"schedule_timer {t.TimerName} after {t.AfterDuration}" + (t.EveryDuration is null ? "" : $" every {t.EveryDuration}"),
        CancelTimerStmt ct => $"cancel_timer {ct.TimerName}",
        ScheduleReminderStmt r => $"schedule_reminder {r.ReminderName} after {r.AfterDuration}" + (r.EveryDuration is null ? "" : $" every {r.EveryDuration}"),
        CancelReminderStmt cr => $"cancel_reminder {cr.ReminderName}",
        _ => st.GetType().Name
    };

    private static string Args(IReadOnlyList<Expr> args) => string.Join(", ", args.Select(a => Print(a)));

    private static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    private static string Literal(object? v) => v switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => Quote(s),
        double d => Num(d),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "null"
    };

    private static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in s)
        {
            if (ch is '"' or '\\') sb.Append('\\');
            sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Collects identifier / member-access paths referenced by an expression (e.g. `amount`, `ev.amount`).</summary>
    public static IReadOnlyList<Expr> ReferencedPaths(Expr e)
    {
        var list = new List<Expr>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(Expr x)
        {
            switch (x)
            {
                case IdentExpr:
                case MemberExpr { Target: IdentExpr or MemberExpr }:
                    if (seen.Add(Print(x))) list.Add(x);
                    break;
                case MemberExpr m: Walk(m.Target); break;
                case UnaryExpr u: Walk(u.Operand); break;
                case BinaryExpr b: Walk(b.Left); Walk(b.Right); break;
                case CallExpr c: foreach (var a in c.Args) Walk(a); break;
                case SetLiteralExpr s: foreach (var a in s.Elements) Walk(a); break;
            }
        }
        Walk(e);
        return list;
    }
}
