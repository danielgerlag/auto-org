using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static class TlaEmitter
{
    public static string EmitTlaModule(OrgSpec spec, VerifyDecl verify)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"---- MODULE {spec.Name}_{verify.Name} ----");
        sb.AppendLine("EXTENDS Integers, Sequences, FiniteSets, TLC");
        sb.AppendLine();

        var consts = verify.Bounds.Keys.ToList();
        if (consts.Count > 0)
            sb.AppendLine("CONSTANTS " + string.Join(", ", consts));

        var vars = new List<string> { "mailboxes", "approvals", "escalated" };
        foreach (var a in spec.Actors)
            vars.Add($"actor_{a.Name}");

        sb.AppendLine("VARIABLES " + string.Join(", ", vars));
        sb.AppendLine("vars == <<" + string.Join(", ", vars) + ">>");
        sb.AppendLine();

        sb.AppendLine(@"\* --- Pure Deterministic Decision Operators (Zero Extra State Variables) ---");
        foreach (var d in spec.Decisions)
        {
            var ps = string.Join(", ", d.Params.Select(p => p.Name));
            sb.AppendLine($"Decision_{d.Name}({ps}) ==");
            for (int i = 0; i < d.Rows.Count; i++)
            {
                var prefix = i == 0 ? "  CASE " : "    [] ";
                sb.AppendLine($"{prefix}{RenderExpr(d.Rows[i].Condition)} -> {RenderExpr(d.Rows[i].Result)}");
            }
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Neural Judge Equivalence-Interval Abstractions ---");
        foreach (var j in spec.Judges)
        {
            sb.AppendLine($"Judge_{j.Name}_Cells ==");
            var fields = new List<string> { "status: {\"Ok\", \"Uncertain\"}" };
            foreach (var q in j.Questions)
            {
                fields.Add(q switch
                {
                    NoulQuestion nq => $"{nq.Name}: {{\"LowProb\", \"HighProb\"}}",
                    ChoiceQuestion cq => $"{cq.Name}: [value: {{{string.Join(", ", cq.Options.Keys.Select(k => $"\"{k}\""))}}}, confidence: {{\"Low\", \"High\"}}]",
                    ScoreQuestion sq => $"{sq.Name}: 0..{sq.Levels.Count - 1}",
                    _ => $"{q.Name}: BOOLEAN"
                });
            }
            sb.AppendLine("  [" + string.Join(", ", fields) + "]");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Demonic Nondeterministic Agent Abstractions ---");
        foreach (var ag in spec.Agents)
        {
            sb.AppendLine($"Agent_{ag.Name}_Step ==");
            sb.AppendLine("  \\E i \\in 1..Len(mailboxes) :");
            sb.AppendLine("    LET msg == mailboxes[i] IN");
            sb.AppendLine($"    /\\ msg.dst = \"{ag.Name}\"");
            sb.AppendLine($"    /\\ (\\/ escalated' = escalated \\cup {{\"{ag.EscalatesToRole}\"}}");
            sb.AppendLine($"        /\\ mailboxes' = SubSeq(mailboxes, 1, i - 1) \\o SubSeq(mailboxes, i + 1, Len(mailboxes))");
            sb.AppendLine($"        /\\ UNCHANGED <<approvals{FormatActorVarsSuffix(spec)}>>");
            foreach (var route in ag.Emits)
            {
                foreach (var tgt in route.Targets)
                {
                    sb.AppendLine($"        \\/ mailboxes' = Append(SubSeq(mailboxes, 1, i - 1) \\o SubSeq(mailboxes, i + 1, Len(mailboxes)), [src |-> \"{ag.Name}\", dst |-> \"{tgt}\", type |-> \"{route.MsgType}\"])");
                    sb.AppendLine($"           /\\ UNCHANGED <<approvals, escalated{FormatActorVarsSuffix(spec)}>>");
                }
            }
            sb.AppendLine("       )");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Specification (Init / Next / Fairness) ---");
        sb.AppendLine("Init ==");
        sb.AppendLine("  /\\ mailboxes = <<>>");
        sb.AppendLine("  /\\ approvals = {}");
        sb.AppendLine("  /\\ escalated = {}");
        foreach (var a in spec.Actors)
            sb.AppendLine($"  /\\ actor_{a.Name} = [k \\in {{}} |-> <<>>]");
        sb.AppendLine();

        var agentDisjuncts = spec.Agents.Select(ag => $"Agent_{ag.Name}_Step").ToList();
        sb.AppendLine("Next ==");
        sb.AppendLine(agentDisjuncts.Count > 0 ? "  \\/ " + string.Join("\n  \\/ ", agentDisjuncts) : "  UNCHANGED vars");
        sb.AppendLine();
        sb.AppendLine("Spec == Init /\\ [][Next]_vars /\\ WF_vars(Next)");
        sb.AppendLine();

        sb.AppendLine(@"\* --- Safety Invariants & Temporal Properties ---");
        foreach (var inv in verify.Invariants)
        {
            sb.AppendLine($"Inv_{inv.Name} ==");
            sb.AppendLine($"  \\A {inv.QuantifierVar} \\in DOMAIN actor_{inv.TargetCollection} :");
            sb.AppendLine($"    LET {inv.QuantifierVar}_st == actor_{inv.TargetCollection}[{inv.QuantifierVar}] IN {RenderExpr(inv.Predicate)}");
            sb.AppendLine();
        }

        foreach (var tmp in verify.Temporals)
        {
            sb.AppendLine($"Prop_{tmp.Name} ==");
            sb.AppendLine($"  <>(\\A {tmp.QuantifierVar} \\in DOMAIN actor_{tmp.TargetCollection} : {RenderExpr(tmp.Predicate)})");
            sb.AppendLine();
        }

        sb.AppendLine("====");
        return sb.ToString();
    }

    public static string EmitTlcConfig(OrgSpec spec, VerifyDecl verify)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SPECIFICATION Spec");
        foreach (var (k, vals) in verify.Bounds)
        {
            var rendered = string.Join(", ", vals.Select(v => v is string s ? $"\"{s}\"" : v.ToString()));
            sb.AppendLine($"CONSTANT {k} = {{{rendered}}}");
        }
        foreach (var inv in verify.Invariants)
            sb.AppendLine($"INVARIANT Inv_{inv.Name}");
        foreach (var tmp in verify.Temporals)
            sb.AppendLine($"PROPERTY Prop_{tmp.Name}");
        return sb.ToString();
    }

    private static string FormatActorVarsSuffix(OrgSpec spec)
        => spec.Actors.Count == 0 ? "" : ", " + string.Join(", ", spec.Actors.Select(a => $"actor_{a.Name}"));

    private static string RenderExpr(Expr e) => e switch
    {
        LiteralExpr l => l.Value is bool b ? (b ? "TRUE" : "FALSE") : l.Value is string s ? $"\"{s}\"" : l.Value?.ToString() ?? "Nil",
        TunableExpr t => $"{t.DefaultVal} \\* tunable({t.MinVal}..{t.MaxVal})",
        IdentExpr id => id.Name,
        MemberExpr m => $"{RenderExpr(m.Target)}.{m.Member}",
        SetLiteralExpr s => "{" + string.Join(", ", s.Elements.Select(RenderExpr)) + "}",
        UnaryExpr u => $"~({RenderExpr(u.Operand)})",
        BinaryExpr b => $"({RenderExpr(b.Left)} {MapOp(b.Op)} {RenderExpr(b.Right)})",
        CallExpr c => $"{c.FuncName}({string.Join(", ", c.Args.Select(RenderExpr))})",
        _ => "TRUE"
    };

    private static string MapOp(string op) => op switch
    {
        "&&" => "/\\",
        "||" => "\\/",
        "==" => "=",
        "!=" => "#",
        "implies" => "=>",
        "in" => "\\in",
        "subset_of" => "\\subseteq",
        _ => op
    };
}
