using System.Globalization;
using System.Text;

namespace AutoOrg.Core;

public sealed record Token(string Kind, string Text, int Line);

public sealed class AorgParser
{
    private readonly List<Token> _tokens;
    private int _pos;

    private AorgParser(List<Token> tokens) => _tokens = tokens;

    public static OrgSpec Parse(string source)
    {
        var tokens = Tokenize(source);
        return new AorgParser(tokens).ParseOrg();
    }

    private Token Peek(int offset = 0) => _pos + offset < _tokens.Count ? _tokens[_pos + offset] : new Token("EOF", "", _tokens.LastOrDefault()?.Line ?? 1);
    private Token Next() => _pos < _tokens.Count ? _tokens[_pos++] : Peek();
    private bool Match(string text) { if (Peek().Text == text) { _pos++; return true; } return false; }

    private Token Expect(string text)
    {
        var t = Next();
        if (t.Text != text)
            throw new FormatException($"Line {t.Line}: Expected '{text}', got '{t.Text}' ({t.Kind})");
        return t;
    }

    private string ExpectIdent()
    {
        var t = Next();
        if (t.Kind != "IDENT")
            throw new FormatException($"Line {t.Line}: Expected identifier, got '{t.Text}'");
        return t.Text;
    }

    private string ExpectString()
    {
        var t = Next();
        if (t.Kind != "STRING")
            throw new FormatException($"Line {t.Line}: Expected string literal, got '{t.Text}'");
        return t.Text;
    }

    private OrgSpec ParseOrg()
    {
        Expect("org");
        var name = ExpectIdent();
        var version = Match("version") ? ExpectString() : "0.1.0";
        Expect("{");

        var enums = new List<EnumDecl>();
        var msgs = new List<MsgDecl>();
        var tools = new List<ToolDecl>();
        var externs = new List<ExternFnDecl>();
        var memories = new List<MemoryDecl>();
        var groups = new List<MemoryGroupDecl>();
        var judges = new List<JudgeDecl>();
        var decisions = new List<DecisionDecl>();
        var roles = new List<RoleDecl>();
        var actors = new List<ActorDecl>();
        var agents = new List<AgentDecl>();
        var policies = new List<PolicyDecl>();
        var verifies = new List<VerifyDecl>();

        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            switch (Peek().Text)
            {
                case "enum": enums.Add(ParseEnum()); break;
                case "msg": msgs.Add(ParseMsg()); break;
                case "tool": tools.Add(ParseTool()); break;
                case "extern": externs.Add(ParseExternFn()); break;
                case "memory": memories.Add(ParseMemory()); break;
                case "memory_group": groups.Add(ParseMemoryGroup()); break;
                case "judge": judges.Add(ParseJudge()); break;
                case "decision": decisions.Add(ParseDecision()); break;
                case "role": roles.Add(ParseRole()); break;
                case "actor": actors.Add(ParseActor()); break;
                case "agent": agents.Add(ParseAgent()); break;
                case "policy": policies.Add(ParsePolicy()); break;
                case "verify": verifies.Add(ParseVerify()); break;
                default:
                    throw new FormatException($"Line {Peek().Line}: Unexpected top-level keyword '{Peek().Text}'");
            }
        }
        Expect("}");
        return new OrgSpec(name, version, enums, msgs, tools, memories, groups, judges, decisions, roles, actors, agents, policies, verifies, externs);
    }

    private EnumDecl ParseEnum()
    {
        Expect("enum");
        var name = ExpectIdent();
        Expect("{");
        var vals = new List<string>();
        while (Peek().Text != "}")
        {
            vals.Add(ExpectIdent());
            Match(",");
        }
        Expect("}");
        return new EnumDecl(name, vals);
    }

    private MsgDecl ParseMsg()
    {
        Expect("msg");
        var name = ExpectIdent();
        var fields = ParseParamList();
        return new MsgDecl(name, fields);
    }

    private List<FieldDecl> ParseParamList()
    {
        Expect("(");
        var list = new List<FieldDecl>();
        while (Peek().Text != ")")
        {
            var fname = ExpectIdent();
            Expect(":");
            var ftype = ParseTypeName();
            list.Add(new FieldDecl(fname, ftype));
            Match(",");
        }
        Expect(")");
        return list;
    }

    private string ParseTypeName()
    {
        var baseName = ExpectIdent();
        if (Match("<"))
        {
            var inner = ParseTypeName();
            Expect(">");
            return $"{baseName}<{inner}>";
        }
        return baseName;
    }

    private ToolDecl ParseTool()
    {
        Expect("tool");
        var name = ExpectIdent();
        Expect("{");
        var effect = EffectKind.SandboxedMutating;
        var ops = new List<ToolOpDecl>();
        while (Peek().Text != "}")
        {
            if (Match("op"))
            {
                var opName = ExpectIdent();
                var pars = ParseParamList();
                var retType = Match("->") ? ParseTypeName() : "Str";
                ops.Add(new ToolOpDecl(opName, pars, retType));
                continue;
            }

            var prop = ExpectIdent();
            Expect(":");
            if (prop == "effect")
            {
                effect = ExpectIdent() switch
                {
                    "pure" => EffectKind.Pure,
                    "read_only" => EffectKind.ReadOnly,
                    "sandboxed_mutating" => EffectKind.SandboxedMutating,
                    "external_irreversible" => EffectKind.ExternalIrreversible,
                    var e => throw new FormatException($"Unknown effect '{e}'")
                };
            }
            else if (prop == "ops")
            {
                Expect("[");
                while (Peek().Text != "]")
                {
                    ops.Add(new ToolOpDecl(ExpectIdent(), [], "Str"));
                    Match(",");
                }
                Expect("]");
            }
        }
        Expect("}");
        return new ToolDecl(name, effect, ops);
    }

    private ExternFnDecl ParseExternFn()
    {
        Expect("extern");
        Expect("fn");
        var name = ExpectIdent();
        var pars = ParseParamList();
        Expect("->");
        var retType = ParseTypeName();
        Expr? ensures = Match("ensures") ? ParseExpr() : null;
        return new ExternFnDecl(name, pars, retType, ensures);
    }

    private MemoryDecl ParseMemory()
    {
        Expect("memory");
        var name = ExpectIdent();
        Expect(":");
        var kind = ExpectIdent() switch
        {
            "kv" => MemoryKind.Kv,
            "log" => MemoryKind.Log,
            "semantic" => MemoryKind.Semantic,
            "graph" => MemoryKind.Graph,
            "artifact" => MemoryKind.Artifact,
            var k => throw new FormatException($"Unknown memory kind '{k}'")
        };
        var classification = "Internal";
        if (Match("{"))
        {
            while (Peek().Text != "}")
            {
                var p = ExpectIdent();
                Expect(":");
                if (p == "classification") classification = ExpectIdent();
                else Next();
            }
            Expect("}");
        }
        return new MemoryDecl(name, kind, classification);
    }

    private MemoryGroupDecl ParseMemoryGroup()
    {
        Expect("memory_group");
        var name = ExpectIdent();
        Expect("{");
        var grants = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        while (Peek().Text != "}")
        {
            var store = ExpectIdent();
            Expect(":");
            var perms = new HashSet<string>(StringComparer.Ordinal) { ExpectIdent() };
            while (Match("|")) perms.Add(ExpectIdent());
            grants[store] = perms;
        }
        Expect("}");
        return new MemoryGroupDecl(name, grants);
    }

    private JudgeDecl ParseJudge()
    {
        Expect("judge");
        var name = ExpectIdent();
        var pars = ParseParamList();
        Expect("{");
        var tier = "fast-text";
        var questions = new List<JudgeQuestion>();
        while (Peek().Text != "}")
        {
            var key = ExpectIdent();
            if (key == "model")
            {
                Expect(":");
                Expect("decision_tier");
                Expect("(");
                tier = ExpectString();
                Expect(")");
            }
            else if (key == "questions")
            {
                Expect("{");
                while (Peek().Text != "}")
                {
                    var qname = ExpectIdent();
                    Expect(":");
                    var qkind = ExpectIdent();
                    if (qkind is "noul" or "predicate")
                    {
                        Expect("(");
                        var prompt = ExpectString();
                        Expect(")");
                        questions.Add(new NoulQuestion(qname, prompt));
                    }
                    else if (qkind == "choice")
                    {
                        Expect("{");
                        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
                        while (Peek().Text != "}")
                        {
                            var optKey = ExpectIdent();
                            Expect(":");
                            opts[optKey] = ExpectString();
                            Match(",");
                        }
                        Expect("}");
                        questions.Add(new ChoiceQuestion(qname, opts));
                    }
                    else if (qkind == "score")
                    {
                        Expect("[");
                        var levels = new List<string>();
                        while (Peek().Text != "]") { levels.Add(ExpectString()); Match(","); }
                        Expect("]");
                        questions.Add(new ScoreQuestion(qname, levels));
                    }
                }
                Expect("}");
            }
        }
        Expect("}");
        return new JudgeDecl(name, pars, tier, questions);
    }

    private DecisionDecl ParseDecision()
    {
        Expect("decision");
        var name = ExpectIdent();
        var pars = ParseParamList();
        Expect("->");
        var retType = ParseTypeName();
        Expect("by");

        if (Match("table"))
        {
            Expect("(");
            var hitPolicy = ExpectIdent();
            Expect(")");
            Expect("{");
            var rows = new List<DecisionRow>();
            while (Peek().Text != "}")
            {
                Expect("when");
                var cond = ParseExpr();
                Expect("=>");
                var res = ParseExpr();
                rows.Add(new DecisionRow(cond, res));
            }
            Expect("}");
            return new DecisionDecl(name, pars, retType, hitPolicy, rows);
        }

        if (Match("utility"))
        {
            Expect("{");
            var constraints = new List<Expr>();
            var terms = new List<UtilityTerm>();
            while (Peek().Text != "}")
            {
                if (Match("require"))
                {
                    constraints.Add(ParseExpr());
                }
                else if (Match("maximize"))
                {
                    while (Peek().Text is "+" or "-" || Peek().Kind == "NUMBER")
                    {
                        double sign = 1.0;
                        if (Match("+")) sign = 1.0;
                        else if (Match("-")) sign = -1.0;
                        double weight = sign * double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Expect("*");
                        Expect("linear");
                        Expect("(");
                        var valExpr = ParseExpr();
                        Expect(",");
                        double minV = double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Expect("..");
                        double maxV = double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Expect(")");
                        terms.Add(new UtilityTerm(weight, valExpr, minV, maxV));
                    }
                }
                else
                {
                    throw new FormatException($"Line {Peek().Line}: Unexpected token '{Peek().Text}' inside utility decision '{name}'");
                }
            }
            Expect("}");
            return new DecisionDecl(name, pars, retType, "utility", [], Utility: new UtilitySpec(constraints, terms));
        }

        if (Match("protocol"))
        {
            Expect("(");
            var kind = ExpectIdent();
            Expect(")");
            Expect("{");
            string? approversDec = null;
            var staticApprovers = new List<string>();
            var vetoers = new List<string>();
            var consults = new List<string>();
            while (Peek().Text != "}")
            {
                var prop = ExpectIdent();
                Expect(":");
                if (prop == "approvers")
                {
                    if (Match("decide"))
                    {
                        approversDec = ExpectIdent();
                        ParseArgExprList(); // consume arg list syntax
                    }
                    else if (Match("{"))
                    {
                        while (Peek().Text != "}") { staticApprovers.Add(ExpectIdent()); Match(","); }
                        Expect("}");
                    }
                }
                else if (prop == "vetoers")
                {
                    Expect("{");
                    while (Peek().Text != "}") { vetoers.Add(ExpectIdent()); Match(","); }
                    Expect("}");
                }
                else if (prop == "consult")
                {
                    Expect("[");
                    while (Peek().Text != "]") { consults.Add(ExpectIdent()); Match(","); }
                    Expect("]");
                }
                else
                {
                    Next();
                }
            }
            Expect("}");
            return new DecisionDecl(name, pars, retType, "protocol", [],
                Protocol: new ProtocolSpec(kind, approversDec, staticApprovers, vetoers, consults));
        }

        throw new FormatException($"Line {Peek().Line}: Expected 'table', 'utility', or 'protocol' after 'by' in decision '{name}'");
    }

    private RoleDecl ParseRole()
    {
        Expect("role");
        var name = ExpectIdent();
        Expect("{");
        var timeoutAction = "default_reject";
        string? escalateTarget = null;
        string? slaDuration = null;
        while (Peek().Text != "}")
        {
            var k = ExpectIdent();
            if (k == "sla")
            {
                Expect(":");
                var numTok = Next().Text;
                var unitTok = (Peek().Kind == "IDENT" && Peek().Text is "s" or "m" or "h" or "d") ? Next().Text : "m";
                slaDuration = numTok + unitTok;
                Expect("on_timeout");
                Expect("->");
                var act = ExpectIdent();
                timeoutAction = act;
                if (act == "escalate")
                {
                    Expect("(");
                    escalateTarget = ExpectIdent();
                    Expect(")");
                }
            }
            else if (Match("{"))
            {
                SkipBalancedBlock();
            }
            else
            {
                Next();
            }
        }
        Expect("}");
        return new RoleDecl(name, timeoutAction, escalateTarget, slaDuration);
    }

    private void SkipBalancedBlock()
    {
        int depth = 1;
        while (depth > 0 && Peek().Kind != "EOF")
        {
            var t = Next().Text;
            if (t == "{") depth++;
            else if (t == "}") depth--;
        }
    }

    private ActorDecl ParseActor()
    {
        Expect("actor");
        var name = ExpectIdent();
        FieldDecl? keyBy = null;
        if (Match("keyed_by"))
        {
            var kp = ParseParamList();
            keyBy = kp.FirstOrDefault();
        }
        Expect("{");
        var stateFields = new List<StateFieldDecl>();
        var memGroups = new List<string>();
        var handlers = new List<ActorHandler>();

        while (Peek().Text != "}")
        {
            if (Match("state"))
            {
                Expect("{");
                while (Peek().Text != "}")
                {
                    var fn = ExpectIdent();
                    Expect(":");
                    var ft = ParseTypeName();
                    Expect("=");
                    var defVal = ParseExpr();
                    stateFields.Add(new StateFieldDecl(fn, ft, defVal));
                }
                Expect("}");
            }
            else if (Match("memory_groups"))
            {
                Expect(":");
                Expect("[");
                while (Peek().Text != "]") { memGroups.Add(ExpectIdent()); Match(","); }
                Expect("]");
            }
            else if (Match("on"))
            {
                var pName = ExpectIdent();
                Expect(":");
                var msgType = ExpectIdent();
                Expect("from");
                var sources = new List<string> { ExpectIdent() };
                while (Match("|")) sources.Add(ExpectIdent());
                Expect("{");
                var body = ParseActorStmts();
                Expect("}");
                handlers.Add(new ActorHandler(pName, msgType, sources, body));
            }
            else
            {
                throw new FormatException($"Line {Peek().Line}: Unexpected token '{Peek().Text}' in actor {name}");
            }
        }
        Expect("}");
        return new ActorDecl(name, keyBy, stateFields, memGroups, handlers);
    }

    private List<ActorStmt> ParseActorStmts()
    {
        var list = new List<ActorStmt>();
        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            if (Match("require"))
            {
                list.Add(new RequireStmt(ParseExpr()));
            }
            else if (Match("stash_until"))
            {
                list.Add(new StashUntilStmt(ParseExpr()));
            }
            else if (Match("let"))
            {
                var vname = ExpectIdent();
                Expect("=");
                if (Match("judge"))
                {
                    var jn = ExpectIdent();
                    list.Add(new LetJudgeStmt(vname, jn, ParseArgExprList()));
                }
                else if (Match("decide"))
                {
                    var dn = ExpectIdent();
                    list.Add(new LetDecideStmt(vname, dn, ParseArgExprList()));
                }
                else if (Match("extern"))
                {
                    var en = ExpectIdent();
                    list.Add(new LetExternStmt(vname, en, ParseArgExprList()));
                }
                else if (Match("call"))
                {
                    var tool = ExpectIdent();
                    Expect(".");
                    var op = ExpectIdent();
                    list.Add(new LetCallStmt(vname, tool, op, ParseArgExprList()));
                }
                else
                {
                    list.Add(new AssignStmt(vname, ParseExpr()));
                }
            }
            else if (Match("call"))
            {
                var tool = ExpectIdent();
                Expect(".");
                var op = ExpectIdent();
                list.Add(new LetCallStmt(null, tool, op, ParseArgExprList()));
            }
            else if (Match("append"))
            {
                var mem = ExpectIdent();
                Expect("(");
                var entry = ParseExpr();
                Expect(")");
                list.Add(new AppendMemoryStmt(mem, entry));
            }
            else if (Match("emit"))
            {
                var msgType = ExpectIdent();
                var args = ParseArgExprList();
                Expect("->");
                var targets = new List<string> { ExpectIdent() };
                while (Match(",")) targets.Add(ExpectIdent());
                list.Add(new EmitStmt(msgType, args, targets));
            }
            else if (Match("request_approval"))
            {
                var rolesExpr = ParseExpr();
                Expect("on_hash");
                var hashExpr = ParseExpr();
                list.Add(new RequestApprovalStmt(rolesExpr, hashExpr));
            }
            else if (Match("escalate"))
            {
                var role = ExpectIdent();
                Expect("reason");
                var reason = ExpectString();
                list.Add(new EscalateStmt(role, reason));
            }
            else if (Match("if"))
            {
                var cond = ParseExpr();
                Expect("{");
                var thenB = ParseActorStmts();
                Expect("}");
                var elseB = new List<ActorStmt>();
                if (Match("else"))
                {
                    if (Peek().Text == "if")
                    {
                        // nested else if
                        elseB.AddRange(ParseSingleIfWrapper());
                    }
                    else
                    {
                        Expect("{");
                        elseB = ParseActorStmts();
                        Expect("}");
                    }
                }
                list.Add(new IfStmt(cond, thenB, elseB));
            }
            else
            {
                var field = ExpectIdent();
                if (Match("+="))
                    list.Add(new AssignStmt(field, ParseExpr(), SetAdd: true));
                else
                {
                    Expect("=");
                    list.Add(new AssignStmt(field, ParseExpr()));
                }
            }
        }
        return list;
    }

    private List<ActorStmt> ParseSingleIfWrapper()
    {
        Expect("if");
        var cond = ParseExpr();
        Expect("{");
        var thenB = ParseActorStmts();
        Expect("}");
        var elseB = new List<ActorStmt>();
        if (Match("else"))
        {
            if (Peek().Text == "if") elseB.AddRange(ParseSingleIfWrapper());
            else { Expect("{"); elseB = ParseActorStmts(); Expect("}"); }
        }
        return [new IfStmt(cond, thenB, elseB)];
    }

    private List<Expr> ParseArgExprList()
    {
        Expect("(");
        var args = new List<Expr>();
        while (Peek().Text != ")")
        {
            args.Add(ParseExpr());
            Match(",");
        }
        Expect(")");
        return args;
    }

    private AgentDecl ParseAgent()
    {
        Expect("agent");
        var name = ExpectIdent();
        string? threadBy = null;
        if (Match("thread_by"))
        {
            Expect("(");
            threadBy = ExpectIdent();
            if (Match(":")) ParseTypeName(); // optional `: Type` annotation
            Expect(")");
        }
        Expect("{");
        var modelTier = "reasoning-high";
        var maxTurns = 8;
        var privateMems = new List<MemoryDecl>();
        var memGroups = new List<MemoryGroupBinding>();
        var tools = new List<ToolBinding>();
        var decisions = new List<string>();
        var receives = new List<string>();
        var emits = new List<AgentEmitRoute>();
        var escalatesTo = "Admin";
        var directive = "";

        while (Peek().Text != "}")
        {
            var k = ExpectIdent();
            switch (k)
            {
                case "harness":
                    Expect("{");
                    while (Peek().Text != "}")
                    {
                        var hk = ExpectIdent();
                        Expect(":");
                        if (hk == "model") { Expect("tier"); Expect("("); modelTier = ExpectString(); Expect(")"); }
                        else if (hk == "max_turns") maxTurns = int.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Match(",");
                    }
                    Expect("}");
                    break;

                case "private_memory":
                    Expect("{");
                    while (Peek().Text != "}")
                    {
                        var pmName = ExpectIdent();
                        Expect(":");
                        var pmKind = ExpectIdent() switch
                        {
                            "kv" => MemoryKind.Kv,
                            "log" => MemoryKind.Log,
                            "semantic" => MemoryKind.Semantic,
                            "graph" => MemoryKind.Graph,
                            "artifact" => MemoryKind.Artifact,
                            var mk => throw new FormatException($"Unknown private_memory kind '{mk}'")
                        };
                        privateMems.Add(new MemoryDecl(pmName, pmKind, "Private"));
                        Match(",");
                    }
                    Expect("}");
                    break;

                case "memory_groups":
                    Expect(":"); Expect("[");
                    while (Peek().Text != "]")
                    {
                        var gn = ExpectIdent();
                        List<string>? att = null;
                        if (Match("(")) { att = []; while (Peek().Text != ")") { att.Add(ExpectIdent()); Match("|"); Match(","); } Expect(")"); }
                        memGroups.Add(new MemoryGroupBinding(gn, att));
                        Match(",");
                    }
                    Expect("]");
                    break;

                case "tools":
                    Expect(":"); Expect("[");
                    while (Peek().Text != "]")
                    {
                        var tn = ExpectIdent();
                        List<string>? ops = null;
                        if (Match("(")) { ops = []; while (Peek().Text != ")") { ops.Add(ExpectIdent()); Match(","); } Expect(")"); }
                        tools.Add(new ToolBinding(tn, ops));
                        Match(",");
                    }
                    Expect("]");
                    break;

                case "decisions":
                    Expect(":"); Expect("[");
                    while (Peek().Text != "]") { decisions.Add(ExpectIdent()); Match(","); }
                    Expect("]");
                    break;

                case "receives":
                    Expect(":"); Expect("[");
                    while (Peek().Text != "]") { receives.Add(ExpectIdent()); Match(","); }
                    Expect("]");
                    break;

                case "emits":
                    Expect(":"); Expect("[");
                    while (Peek().Text != "]")
                    {
                        var mt = ExpectIdent();
                        Expect("->");
                        var tgts = new List<string> { ExpectIdent() };
                        while (Match("|")) tgts.Add(ExpectIdent());
                        emits.Add(new AgentEmitRoute(mt, tgts));
                        Match(",");
                    }
                    Expect("]");
                    break;

                case "escalates_to":
                    Expect(":"); escalatesTo = ExpectIdent();
                    break;

                case "directive":
                    Expect(":"); directive = ExpectString();
                    break;
            }
        }
        Expect("}");
        return new AgentDecl(name, modelTier, maxTurns, memGroups, tools, decisions, receives, emits, escalatesTo, directive, privateMems, threadBy);
    }

    private PolicyDecl ParsePolicy()
    {
        Expect("policy");
        var name = ExpectIdent();
        Expect("{");
        var rules = new List<PolicyRule>();
        while (Peek().Text != "}")
        {
            Expect("deny");
            if (Match("agent"))
            {
                Expect("("); Expect("*"); Expect(")"); Expect("->"); Expect("tool"); Expect("(");
                var toolName = ExpectIdent();
                Expect(")");
                rules.Add(new DenyAgentToolRule(toolName));
            }
            else if (Match("classification"))
            {
                Expect("("); var cls = ExpectIdent(); Expect(")"); Expect("~>"); Expect("external");
                rules.Add(new DenyClassificationExternalRule(cls));
            }
        }
        Expect("}");
        return new PolicyDecl(name, rules);
    }

    private VerifyDecl ParseVerify()
    {
        Expect("verify");
        var name = ExpectIdent();
        Expect("{");
        var bounds = new Dictionary<string, IReadOnlyList<object>>(StringComparer.Ordinal);
        var extEmits = new List<ExternalEmitSpec>();
        var invariants = new List<NamedAssertion>();
        var temporals = new List<NamedAssertion>();

        while (Peek().Text != "}")
        {
            if (Match("bounds"))
            {
                Expect("{");
                while (Peek().Text != "}")
                {
                    var bn = ExpectIdent();
                    Expect(":");
                    Expect("{");
                    var vals = new List<object>();
                    while (Peek().Text != "}")
                    {
                        var t = Next();
                        if (t.Kind == "NUMBER") vals.Add(int.TryParse(t.Text, out var i) ? i : double.Parse(t.Text, CultureInfo.InvariantCulture));
                        else if (t.Text is "true" or "false") vals.Add(t.Text == "true");
                        else vals.Add(t.Text);
                        Match(",");
                    }
                    Expect("}");
                    bounds[bn] = vals;
                }
                Expect("}");
            }
            else if (Match("world_emit"))
            {
                var extName = ExpectIdent();
                Expect(":");
                var msgType = ExpectIdent();
                Expect("->");
                var target = ExpectIdent();
                extEmits.Add(new ExternalEmitSpec(extName, msgType, target));
            }
            else if (Match("invariant"))
            {
                var iname = ExpectIdent();
                Expect(":");
                Expect("always");
                Expect("forall");
                var qvar = ExpectIdent();
                Expect("in");
                var col = ExpectIdent();
                Expect(":");
                invariants.Add(new NamedAssertion(iname, qvar, col, ParseExpr()));
            }
            else if (Match("temporal"))
            {
                var tname = ExpectIdent();
                Expect(":");
                Expect("eventually");
                Expect("forall");
                var qvar = ExpectIdent();
                Expect("in");
                var col = ExpectIdent();
                Expect(":");
                temporals.Add(new NamedAssertion(tname, qvar, col, ParseExpr()));
            }
        }
        Expect("}");
        return new VerifyDecl(name, bounds, extEmits, invariants, temporals);
    }

    // --- Precedence-Climbing Expression Parser ---
    private Expr ParseExpr() => ParseImplies();

    private Expr ParseImplies()
    {
        var left = ParseOr();
        if (Match("implies")) return new BinaryExpr("implies", left, ParseImplies());
        return left;
    }

    private Expr ParseOr()
    {
        var left = ParseAnd();
        while (Match("||")) left = new BinaryExpr("||", left, ParseAnd());
        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseComparison();
        while (Match("&&")) left = new BinaryExpr("&&", left, ParseComparison());
        return left;
    }

    private Expr ParseComparison()
    {
        var left = ParseAdditive();
        while (Peek().Text is "==" or "!=" or "<=" or ">=" or "<" or ">" or "in" or "subset_of")
        {
            var op = Next().Text;
            left = new BinaryExpr(op, left, ParseAdditive());
        }
        return left;
    }

    private Expr ParseAdditive()
    {
        var left = ParseUnary();
        while (Peek().Text is "+" or "-")
        {
            var op = Next().Text;
            left = new BinaryExpr(op, left, ParseUnary());
        }
        return left;
    }

    private Expr ParseUnary()
    {
        if (Match("!")) return new UnaryExpr("!", ParseUnary());
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var expr = ParsePrimary();
        while (Match("."))
        {
            expr = new MemberExpr(expr, ExpectIdent());
        }
        return expr;
    }

    private Expr ParsePrimary()
    {
        if (Match("(")) { var inner = ParseExpr(); Expect(")"); return inner; }
        if (Match("{"))
        {
            var els = new List<Expr>();
            while (Peek().Text != "}") { els.Add(ParseExpr()); Match(","); }
            Expect("}");
            return new SetLiteralExpr(els);
        }

        var t = Next();
        if (t.Text == "true") return new LiteralExpr(true);
        if (t.Text == "false") return new LiteralExpr(false);
        if (t.Text == "tunable")
        {
            Expect("(");
            var def = double.Parse(Next().Text, CultureInfo.InvariantCulture);
            Expect(",");
            var min = double.Parse(Next().Text, CultureInfo.InvariantCulture);
            Expect("..");
            var max = double.Parse(Next().Text, CultureInfo.InvariantCulture);
            Expect(")");
            return new TunableExpr(def, min, max);
        }
        if (t.Kind == "NUMBER")
        {
            return t.Text.Contains('.')
                ? new LiteralExpr(double.Parse(t.Text, CultureInfo.InvariantCulture))
                : new LiteralExpr(int.Parse(t.Text, CultureInfo.InvariantCulture));
        }
        if (t.Kind == "STRING") return new LiteralExpr(t.Text);
        if (t.Kind == "IDENT")
        {
            if (Peek().Text == "(")
                return new CallExpr(t.Text, ParseArgExprList());
            return new IdentExpr(t.Text);
        }

        throw new FormatException($"Line {t.Line}: Unexpected expression token '{t.Text}'");
    }

    private static List<Token> Tokenize(string src)
    {
        var tokens = new List<Token>();
        int i = 0, line = 1;
        while (i < src.Length)
        {
            char c = src[i];
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                while (i < src.Length && src[i] != '\n') i++;
                continue;
            }
            if (c == '"')
            {
                if (i + 2 < src.Length && src[i + 1] == '"' && src[i + 2] == '"')
                {
                    i += 3;
                    int startLine = line;
                    var sb = new StringBuilder();
                    while (i + 2 < src.Length && !(src[i] == '"' && src[i + 1] == '"' && src[i + 2] == '"'))
                    {
                        if (src[i] == '\n') line++;
                        sb.Append(src[i++]);
                    }
                    i += 3;
                    tokens.Add(new Token("STRING", sb.ToString().Trim(), startLine));
                    continue;
                }
                i++;
                var sb1 = new StringBuilder();
                while (i < src.Length && src[i] != '"')
                {
                    if (src[i] == '\\' && i + 1 < src.Length) { i++; }
                    sb1.Append(src[i++]);
                }
                i++;
                tokens.Add(new Token("STRING", sb1.ToString(), line));
                continue;
            }
            if (char.IsDigit(c))
            {
                int start = i;
                while (i < src.Length && (char.IsDigit(src[i]) || src[i] == '_')) i++;
                if (i + 1 < src.Length && src[i] == '.' && char.IsDigit(src[i + 1]))
                {
                    i++;
                    while (i < src.Length && char.IsDigit(src[i])) i++;
                }
                tokens.Add(new Token("NUMBER", src[start..i].Replace("_", ""), line));
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                tokens.Add(new Token("IDENT", src[start..i], line));
                continue;
            }

            string[] twoChar = ["->", "=>", "~>", "==", "!=", "<=", ">=", "&&", "||", "+=", ".."];
            var matchedTwo = twoChar.FirstOrDefault(op => i + 1 < src.Length && src.Substring(i, 2) == op);
            if (matchedTwo is not null)
            {
                tokens.Add(new Token("SYM", matchedTwo, line));
                i += 2;
                continue;
            }

            tokens.Add(new Token("SYM", c.ToString(), line));
            i++;
        }
        return tokens;
    }
}
