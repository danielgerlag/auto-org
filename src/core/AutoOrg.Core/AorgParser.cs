using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AutoOrg.Core;

/// <summary>Lexical token. <see cref="Col"/> is 1-based; <see cref="EndLine"/>/<see cref="EndCol"/> point just past the token.</summary>
public sealed record Token(string Kind, string Text, int Line, int Col = 1, int EndLine = 0, int EndCol = 0);

public sealed class AorgNestingException(string message) : FormatException(message);

public sealed partial class AorgParser
{
    private readonly List<Token> _tokens;
    private readonly string? _baseDirectory;
    private bool _selfContained;
    private bool _syntaxOnly;
    private readonly string? _rootDirectory;
    private readonly HashSet<string> _importStack;
    private readonly string? _sourceFile;
    private int _pos;
    private int _syntaxDepth;
    private int _branchDepth;
    private const int MaxBranchDepth = 24;
    private static int ExpressionDepthBudget(int branches) => 52 - 2 * branches;

    private T Nested<T>(Func<T> parse)
    {
        if (++_syntaxDepth > 200)
            throw new AorgNestingException($"Line {Peek().Line}: Syntax nesting exceeds 200 levels.");
        try { return parse(); }
        finally { _syntaxDepth--; }
    }

    private void EnterBranch()
    {
        // Each if adds both an object and a branch array to the serialized IR.
        if (++_branchDepth > MaxBranchDepth)
            throw new AorgNestingException($"Line {Peek().Line}: Actor branch nesting exceeds {MaxBranchDepth} levels.");
    }

    private AorgParser(List<Token> tokens, string? baseDirectory, string? rootDirectory = null, HashSet<string>? importStack = null, string? sourceFile = null)
    {
        _tokens = tokens;
        _baseDirectory = baseDirectory;
        _rootDirectory = rootDirectory ?? baseDirectory;
        _importStack = importStack ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _sourceFile = sourceFile;
        if (_importStack.Count > 200)
            throw new AorgNestingException("Import nesting exceeds 200 levels.");
    }

    /// <summary>Records the span from <paramref name="start"/> to the last consumed token in <see cref="AorgSourceMap"/>.</summary>
    private T Mark<T>(T node, Token start) where T : class
    {
        var end = _pos > 0 ? _tokens[Math.Min(_pos, _tokens.Count) - 1] : start;
        int endLine = end.EndLine > 0 ? end.EndLine : end.Line;
        int endCol = end.EndCol > 0 ? end.EndCol : end.Col + end.Text.Length;
        AorgSourceMap.Record(node, new SourceSpan(start.Line, start.Col, endLine, endCol, _sourceFile));
        return node;
    }

    /// <summary>Parses source received from someone else: anything that would read a file on this machine is refused.</summary>
    public static OrgSpec ParseSelfContained(string source)
        => new AorgParser(Tokenize(source), baseDirectory: null) { _selfContained = true }.ParseOrg();

    public static OrgSpec Parse(string source, string? baseDirectory = null)
    {
        var tokens = Tokenize(source);
        return new AorgParser(tokens, baseDirectory, baseDirectory).ParseOrg();
    }

    /// <summary>Parses a standalone `.aorg` expression (e.g. a proposed invariant lemma).</summary>
    public static Expr ParseExpression(string source)
    {
        var parser = new AorgParser(Tokenize(source), null);
        var expr = parser.ParseExpr();
        if (parser.Peek().Kind != "EOF")
            throw new FormatException($"Unexpected trailing input '{parser.Peek().Text}' in expression.");
        return expr;
    }

    /// <summary>Check an organization or library without loading files referenced by the source.</summary>
    public static void ValidateSyntax(string source)
    {
        var parser = new AorgParser(Tokenize(source), null) { _syntaxOnly = true };
        parser.ParseImports();
        var library = parser.Peek().Text == "lib";
        parser._pos = 0;
        if (library) parser.ParseLib();
        else parser.ParseOrg();
    }

    public static OrgSpec ParseFile(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var source = File.ReadAllText(fullPath);
        var stack = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullPath };
        var dir = Path.GetDirectoryName(fullPath);
        var tokens = Tokenize(source);
        return new AorgParser(tokens, dir, dir, stack, fullPath).ParseOrg();
    }

    /// <summary>Returns true when <paramref name="source"/> declares a `lib` module after optional `import` headers.</summary>
    public static bool IsLibrarySource(string source)
    {
        try
        {
            var parser = new AorgParser(Tokenize(source), null);
            parser.ParseImports();
            return parser.Peek().Text == "lib";
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Lightweight syntax-only scan used by `aorg fetch` to discover `import` and `skill { source: ... }` references
    /// before remote entries are locked in `aorg.lock`.
    /// </summary>
    public static (IReadOnlyList<ImportDecl> Imports, IReadOnlyList<string> SkillSources) ExtractSourceReferences(string source)
    {
        var tokens = Tokenize(source);
        var imports = new List<ImportDecl>();
        var skillSources = new List<string>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text == "import" && i + 1 < tokens.Count && tokens[i + 1].Kind == "STRING")
            {
                var p = tokens[i + 1].Text;
                string? alias = null;
                if (i + 3 < tokens.Count && tokens[i + 2].Text == "as" && tokens[i + 3].Kind == "IDENT")
                    alias = tokens[i + 3].Text;
                imports.Add(new ImportDecl(p, alias));
            }
            else if (tokens[i].Text == "skill" && i + 2 < tokens.Count && tokens[i + 1].Kind == "IDENT" && tokens[i + 2].Text == "{")
            {
                int j = i + 3;
                while (j < tokens.Count && tokens[j].Text != "}")
                {
                    if (tokens[j].Text == "source" && j + 2 < tokens.Count && tokens[j + 1].Text == ":" && tokens[j + 2].Kind == "STRING")
                        skillSources.Add(tokens[j + 2].Text);
                    j++;
                }
            }
        }
        return (imports, skillSources);
    }

    private Token Peek(int offset = 0) => _pos + offset < _tokens.Count ? _tokens[_pos + offset] : new Token("EOF", "", _tokens.LastOrDefault()?.Line ?? 1);
    private Token Next() => _pos < _tokens.Count ? _tokens[_pos++] : Peek();
    private bool Match(string text) { if (Peek().Kind != "STRING" && Peek().Text == text) { _pos++; return true; } return false; }

    private Token Expect(string text)
    {
        var t = Next();
        if (t.Kind == "STRING" || t.Text != text)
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

    private string ExpectQualifiedIdent()
    {
        var sb = new StringBuilder(ExpectIdent());
        while (Peek().Text == "." && Peek(1).Kind == "IDENT")
        {
            Next(); // '.'
            sb.Append('.').Append(ExpectIdent());
        }
        return sb.ToString();
    }

    private string ExpectString()
    {
        var t = Next();
        if (t.Kind != "STRING")
            throw new FormatException($"Line {t.Line}: Expected string literal, got '{t.Text}'");
        return t.Text;
    }

    private List<ImportDecl> ParseImports()
    {
        var imports = new List<ImportDecl>();
        while (Peek().Text == "import")
        {
            Expect("import");
            var path = ExpectString();
            string? alias = Match("as") ? ExpectIdent() : null;
            imports.Add(new ImportDecl(path, alias));
        }
        return imports;
    }

    private sealed record ParsedLib(
        string Name,
        string Version,
        List<EnumDecl> Enums,
        List<MsgDecl> Messages,
        List<ToolDecl> Tools,
        List<ExternFnDecl> Externs,
        List<JudgeDecl> Judges,
        List<DecisionDecl> Decisions,
        List<RoleDecl> Roles,
        List<RoleTaskDecl> RoleTasks,
        List<PolicyDecl> Policies,
        List<SkillDecl> Skills);

    private ParsedLib ParseLib()
    {
        var imports = ParseImports();
        Expect("lib");
        var name = ExpectIdent();
        var version = Match("version") ? ExpectString() : "0.1.0";

        var enums = new List<EnumDecl>();
        var msgs = new List<MsgDecl>();
        var tools = new List<ToolDecl>();
        var externs = new List<ExternFnDecl>();
        var judges = new List<JudgeDecl>();
        var decisions = new List<DecisionDecl>();
        var roles = new List<RoleDecl>();
        var roleTasks = new List<RoleTaskDecl>();
        var policies = new List<PolicyDecl>();
        var skills = new List<SkillDecl>();

        ResolveImportsInto(imports, enums, msgs, tools, externs, judges, decisions, roles, roleTasks, policies, skills);

        while (Peek().Kind != "EOF")
        {
            switch (Peek().Text)
            {
                case "enum": enums.Add(ParseEnum()); break;
                case "msg": msgs.Add(ParseMsg()); break;
                case "pure" or "readonly" or "sandboxed" or "irreversible": tools.Add(ParseTool()); break;
                case "extern": externs.Add(ParseExternFn()); break;
                case "judge": judges.Add(ParseJudge()); break;
                case "decision": decisions.Add(ParseDecision(enums)); break;
                case "role": roles.Add(ParseRole()); break;
                case "task" or "approval": { var t0 = Peek(); roleTasks.Add(Mark(ParseRoleTask(), t0)); break; }
                case "policy": policies.Add(ParsePolicy()); break;
                case "skill": skills.Add(ParseSkill()); break;
                default:
                    throw new FormatException($"Line {Peek().Line}: Unexpected keyword '{Peek().Text}' inside lib '{name}'");
            }
        }
        if (!_syntaxOnly) ValidateDecisions(decisions, enums);
        return new ParsedLib(name, version, enums, msgs, tools, externs, judges, decisions, roles, roleTasks, policies, skills);
    }

    private void ResolveImportsInto(
        List<ImportDecl> imports,
        List<EnumDecl> enums,
        List<MsgDecl> msgs,
        List<ToolDecl> tools,
        List<ExternFnDecl> externs,
        List<JudgeDecl> judges,
        List<DecisionDecl> decisions,
        List<RoleDecl> roles,
        List<RoleTaskDecl> roleTasks,
        List<PolicyDecl> policies,
        List<SkillDecl> skills)
    {
        if (_syntaxOnly) return;
        foreach (var imp in imports)
        {
            string libSrc;
            string? nextBaseDir;
            string cycleKey;

            if (RemoteSourceResolver.IsRemoteUri(imp.Path))
            {
                if (string.IsNullOrWhiteSpace(_rootDirectory))
                    throw new FormatException($"Cannot resolve remote import '{imp.Path}' without a root directory (use AorgParser.ParseFile or pass baseDirectory).");
                cycleKey = imp.Path;
                if (!_importStack.Add(cycleKey))
                    throw new FormatException($"Cyclic .aorg import detected: '{cycleKey}'");
                (libSrc, _) = RemoteSourceResolver.ResolveLockedOffline(imp.Path, _rootDirectory, "lib");
                nextBaseDir = _rootDirectory;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(_baseDirectory))
                    throw new FormatException($"Cannot resolve import '{imp.Path}' without a base directory (use AorgParser.ParseFile or pass baseDirectory).");

                var resolved = Path.GetFullPath(Path.Combine(_baseDirectory, imp.Path));
                if (!File.Exists(resolved))
                    throw new FileNotFoundException($"Imported .aorg library not found: '{imp.Path}' (resolved to '{resolved}')", resolved);
                cycleKey = resolved;
                if (!_importStack.Add(cycleKey))
                    throw new FormatException($"Cyclic .aorg import detected: '{resolved}'");
                libSrc = File.ReadAllText(resolved);
                nextBaseDir = Path.GetDirectoryName(resolved);
            }

            try
            {
                var lib = new AorgParser(Tokenize(libSrc), nextBaseDir, _rootDirectory, _importStack, cycleKey).ParseLib();
                var q = new LibQualifier(imp.Alias, lib);
                string Qualify(string n) => q.Name(n);

                foreach (var e in lib.Enums) enums.Add(e with { Name = Qualify(e.Name) });
                foreach (var m in lib.Messages) msgs.Add(m with { Name = Qualify(m.Name), Fields = q.Fields(m.Fields) });
                foreach (var t in lib.Tools)
                    tools.Add(t with
                    {
                        Name = Qualify(t.Name),
                        OpDecls = t.OpDecls.Select(o => o with { Params = q.Fields(o.Params), ReturnType = q.Type(o.ReturnType) }).ToList()
                    });
                foreach (var x in lib.Externs)
                {
                    var qualified = x with
                    {
                        Name = Qualify(x.Name),
                        Params = q.Fields(x.Params),
                        ReturnType = q.Type(x.ReturnType),
                        Ensures = x.Ensures is null ? null : q.Expr(x.Ensures, x.Params.Select(f => f.Name).Append("result"))
                    };
                    if (AorgSourceMap.Get(x) is { } span) AorgSourceMap.Record(qualified, span);
                    externs.Add(qualified);
                }
                foreach (var j in lib.Judges) judges.Add(j with { Name = Qualify(j.Name), Params = q.Fields(j.Params) });
                foreach (var d in lib.Decisions) decisions.Add(q.Decision(d));
                foreach (var r in lib.Roles)
                    roles.Add(r with { Name = Qualify(r.Name), EscalateTarget = r.EscalateTarget is null ? null : q.Ref(r.EscalateTarget) });
                foreach (var rt in lib.RoleTasks)
                {
                    var bound = rt.ResponseFields.Select(f => f.Name).ToList();
                    var qualifiedRt = rt with
                    {
                        Name = Qualify(rt.Name),
                        Params = q.Fields(rt.Params),
                        ResponseFields = rt.ResponseFields.Select(rf => rf with
                        {
                            TypeName = q.Type(rf.TypeName),
                            DefaultValue = rf.DefaultValue is null ? null : q.Expr(rf.DefaultValue, [])
                        }).ToList(),
                        AuthorizesWhen = rt.AuthorizesWhen is null ? null : q.Expr(rt.AuthorizesWhen, bound)
                    };
                    if (AorgSourceMap.Get(rt) is { } span) AorgSourceMap.Record(qualifiedRt, span);
                    roleTasks.Add(qualifiedRt);
                }
                foreach (var p in lib.Policies)
                {
                    var remappedRules = p.Rules.Select(rule => rule is DenyAgentToolRule dat
                        ? new DenyAgentToolRule(Qualify(dat.ToolName))
                        : rule).ToList();
                    policies.Add(p with { Name = Qualify(p.Name), Rules = remappedRules });
                }
                foreach (var s in lib.Skills) skills.Add(s with { Name = Qualify(s.Name) });
            }
            finally
            {
                _importStack.Remove(cycleKey);
            }
        }
    }

    /// <summary>
    /// Rewrites an aliased lib's declarations so that references between them (type names, role/decision
    /// identifiers) follow the `alias.Name` qualification applied to the declarations themselves.
    /// </summary>
    private sealed class LibQualifier
    {
        private readonly string? _alias;
        private readonly HashSet<string> _localNames = new(StringComparer.Ordinal);

        public LibQualifier(string? alias, ParsedLib lib)
        {
            _alias = string.IsNullOrEmpty(alias) ? null : alias;
            foreach (var n in lib.Enums.Select(e => e.Name)
                         .Concat(lib.Messages.Select(m => m.Name))
                         .Concat(lib.Tools.Select(t => t.Name))
                         .Concat(lib.Externs.Select(x => x.Name))
                         .Concat(lib.Judges.Select(j => j.Name))
                         .Concat(lib.Decisions.Select(d => d.Name))
                         .Concat(lib.Roles.Select(r => r.Name))
                         .Concat(lib.RoleTasks.Select(rt => rt.Name))
                         .Concat(lib.Policies.Select(p => p.Name))
                         .Concat(lib.Skills.Select(s => s.Name)))
                _localNames.Add(n);
            // Enum values are matched by bare name at runtime; never treat them as declaration references.
            foreach (var v in lib.Enums.SelectMany(e => e.Values))
                _localNames.Remove(v);
        }

        public string Name(string n) => _alias is null ? n : $"{_alias}.{n}";

        public string Ref(string n) => _alias is not null && _localNames.Contains(n) ? Name(n) : n;

        public string Type(string typeName) => _alias is null
            ? typeName
            : System.Text.RegularExpressions.Regex.Replace(typeName, @"[A-Za-z_][\w.]*", m => Ref(m.Value));

        public IReadOnlyList<FieldDecl> Fields(IReadOnlyList<FieldDecl> fields) =>
            fields.Select(f => f with { TypeName = Type(f.TypeName) }).ToList();

        public Expr Expr(Expr e, IEnumerable<string> boundNames)
        {
            if (_alias is null) return e;
            var bound = boundNames.ToHashSet(StringComparer.Ordinal);
            Expr Walk(Expr x) => x switch
            {
                IdentExpr id when !bound.Contains(id.Name) => new IdentExpr(Ref(id.Name)),
                MemberExpr m => m with { Target = Walk(m.Target) },
                SetLiteralExpr set => new SetLiteralExpr(set.Elements.Select(Walk).ToList()),
                UnaryExpr u => u with { Operand = Walk(u.Operand) },
                BinaryExpr b => b with { Left = Walk(b.Left), Right = Walk(b.Right) },
                CallExpr c => c with { Args = c.Args.Select(Walk).ToList() },
                _ => x
            };
            return Walk(e);
        }

        public DecisionDecl Decision(DecisionDecl d)
        {
            if (_alias is null) return d;
            var bound = d.Params.Select(p => p.Name).ToList();
            return d with
            {
                Name = Name(d.Name),
                Params = Fields(d.Params),
                ReturnType = Type(d.ReturnType),
                Rows = d.Rows.Select(r => new DecisionRow(Expr(r.Condition, bound), Expr(r.Result, bound))).ToList(),
                Utility = d.Utility is null ? null : new UtilitySpec(
                    d.Utility.HardConstraints.Select(c => Expr(c, bound)).ToList(),
                    d.Utility.Terms.Select(t => t with { ValueExpr = Expr(t.ValueExpr, bound) }).ToList()),
                Protocol = d.Protocol is null ? null : d.Protocol with
                {
                    ApproversDecisionName = d.Protocol.ApproversDecisionName is null ? null : Ref(d.Protocol.ApproversDecisionName),
                    StaticApprovers = d.Protocol.StaticApprovers.Select(Ref).ToList(),
                    Vetoers = d.Protocol.Vetoers.Select(Ref).ToList(),
                    Consults = d.Protocol.Consults.Select(Ref).ToList()
                }
            };
        }
    }

    private SkillDecl ParseSkill()
    {
        Expect("skill");
        var name = ExpectIdent();
        Expect("{");
        var sourcePath = "";
        string? description = null;
        while (Peek().Text != "}")
        {
            var k = ExpectIdent();
            Expect(":");
            if (k == "source") sourcePath = ExpectString();
            else if (k == "description") description = ExpectString();
            else Next();
            Match(",");
        }
        Expect("}");
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new FormatException($"Skill '{name}' must declare a 'source' path to a SKILL.md file.");

        if (_syntaxOnly) return new SkillDecl(name, sourcePath, description, null, null);
        string? resolvedContent = null;
        string? contentHash = null;
        if (RemoteSourceResolver.IsRemoteUri(sourcePath))
        {
            if (string.IsNullOrWhiteSpace(_rootDirectory))
                throw new FormatException($"Cannot resolve remote skill '{name}' ('{sourcePath}') without a root directory (use AorgParser.ParseFile or pass baseDirectory).");
            (resolvedContent, contentHash) = RemoteSourceResolver.ResolveLockedOffline(sourcePath, _rootDirectory, "skill");
        }
        else if (!string.IsNullOrWhiteSpace(_baseDirectory))
        {
            var fullSkillPath = Path.GetFullPath(Path.Combine(_baseDirectory, sourcePath));
            if (!File.Exists(fullSkillPath))
                throw new FileNotFoundException($"Skill '{name}' source file not found: '{sourcePath}' (resolved to '{fullSkillPath}')", fullSkillPath);
            resolvedContent = File.ReadAllText(fullSkillPath);
            contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resolvedContent))).ToLowerInvariant();
        }
        return new SkillDecl(name, sourcePath, description, resolvedContent, contentHash);
    }

    private OrgSpec ParseOrg()
    {
        var imports = ParseImports();
        Expect("org");
        var name = ExpectIdent();
        var version = Match("version") ? ExpectString() : "0.1.0";

        var enums = new List<EnumDecl>();
        var msgs = new List<MsgDecl>();
        var tools = new List<ToolDecl>();
        var externs = new List<ExternFnDecl>();
        var memories = new List<MemoryDecl>();
        var groups = new List<MemoryGroupDecl>();
        var judges = new List<JudgeDecl>();
        var decisions = new List<DecisionDecl>();
        var roles = new List<RoleDecl>();
        var roleTasks = new List<RoleTaskDecl>();
        var actors = new List<ActorDecl>();
        var agents = new List<AgentDecl>();
        var policies = new List<PolicyDecl>();
        var verifies = new List<VerifyDecl>();
        var verifyStarts = new List<int>();
        AssuranceDecl? assurance = null;
        var learns = new List<LearnDecl>();
        var budgets = new List<BudgetDecl>();
        var domains = new List<DomainDecl>();
        var worlds = new List<WorldDecl>();
        var migrations = new List<MigrateDecl>();
        var skills = new List<SkillDecl>();

        ResolveImportsInto(imports, enums, msgs, tools, externs, judges, decisions, roles, roleTasks, policies, skills);

        while (Peek().Kind != "EOF")
        {
            switch (Peek().Text)
            {
                case "enum": enums.Add(ParseEnum()); break;
                case "msg": msgs.Add(ParseMsg()); break;
                case "pure" or "readonly" or "sandboxed" or "irreversible": tools.Add(ParseTool()); break;
                case "extern": externs.Add(ParseExternFn()); break;
                case "memory": memories.Add(ParseMemory()); break;
                case "group": groups.Add(ParseMemoryGroup()); break;
                case "judge": judges.Add(ParseJudge()); break;
                case "decision": { var t0 = Peek(); decisions.Add(Mark(ParseDecision(enums), t0)); break; }
                case "role": { var t0 = Peek(); roles.Add(Mark(ParseRole(), t0)); break; }
                case "task" or "approval": { var t0 = Peek(); roleTasks.Add(Mark(ParseRoleTask(), t0)); break; }
                case "stateless":
                case "reentrant":
                case "actor": actors.Add(ParseActor()); break;
                case "agent": { var t0 = Peek(); agents.Add(Mark(ParseAgent(), t0)); break; }
                case "policy": policies.Add(ParsePolicy()); break;
                case "skill": skills.Add(ParseSkill()); break;
                case "verify":
                    // Scoped assertions bind to declarations that can occur later in this file.
                    verifyStarts.Add(_pos);
                    Expect("verify");
                    ExpectIdent();
                    SkipBalancedBlock();
                    break;
                case "assurance":
                    if (assurance is not null) throw new FormatException($"Line {Peek().Line}: duplicate assurance declaration.");
                    assurance = ParseAssurance();
                    break;
                case "learn": learns.Add(ParseLearn()); break;
                case "budget": budgets.Add(ParseBudget()); break;
                case "world": worlds.Add(ParseWorld()); break;
                case "migrate": migrations.Add(ParseMigrate()); break;
                case "domain":
                    var start = Peek();
                    var dom = ParseDomain(enums, msgs, tools, externs, memories, groups, judges, decisions, roles, roleTasks, actors, agents, policies, budgets, skills);
                    domains.Add(Mark(dom, start));
                    break;
                default:
                    throw new FormatException($"Line {Peek().Line}: Unexpected top-level keyword '{Peek().Text}'");
            }
        }
        CheckNoDuplicates("enum", enums.Select(e => e.Name));
        CheckNoDuplicates("tool", tools.Select(t => t.Name));
        CheckNoDuplicates("skill", skills.Select(s => s.Name));
        CheckNoDuplicates("msg", msgs.Select(m => m.Name));
        CheckNoDuplicates("task", roleTasks.Select(rt => rt.Name));
        CheckNoDuplicates("actor", actors.Select(a => (a.Name, AorgSourceMap.Get(a))));
        CheckNoDuplicates("agent", agents.Select(a => (a.Name, AorgSourceMap.Get(a))));
        CheckNoDuplicates("role", roles.Select(r => (r.Name, AorgSourceMap.Get(r))));
        CheckNoDuplicates("memory", memories.Select(m => (m.Name, AorgSourceMap.Get(m))));
        CheckNoDuplicates("group", groups.Select(g => (g.Name, AorgSourceMap.Get(g))));
        CheckNoDuplicates("judge", judges.Select(j => (j.Name, AorgSourceMap.Get(j))));
        CheckNoDuplicates("extern", externs.Select(e => (e.Name, AorgSourceMap.Get(e))));
        CheckNoDuplicates("policy", policies.Select(p => (p.Name, AorgSourceMap.Get(p))));
        CheckNoDuplicates("budget", budgets.Select(b => (b.Name, AorgSourceMap.Get(b))));
        if (!_syntaxOnly)
        {
            ValidateDecisions(decisions, enums);
            foreach (var agent in agents)
                foreach (var decision in agent.Decisions)
                    if (!decisions.Any(d => d.Name == decision))
                        throw new FormatException($"Line {AorgSourceMap.Get(agent)?.Line}: Agent '{agent.Name}' references unknown decision '{decision}'.");
            foreach (var expr in actors.SelectMany(a => a.StateFields).Select(f => f.DefaultValue)
                         .Concat(roleTasks.SelectMany(t => t.ResponseFields).Select(f => f.DefaultValue).OfType<Expr>())
                         .Concat(migrations.SelectMany(m => m.ActorRules).SelectMany(a => a.Ops).Select(o => o.InitExpr).OfType<Expr>()))
                ValidatePureExpression(expr, decisions);
        }
        foreach (var start in verifyStarts)
        {
            _pos = start;
            verifies.Add(ParseVerify(tools, actors));
        }
        _pos = _tokens.Count;
        if (!_syntaxOnly) ResolveAgentTools(agents, tools);

        var spec = new OrgSpec(
            name, version, enums, msgs, tools, memories, groups, judges, decisions, roles, actors, agents, policies, verifies,
            externs, skills, imports,
            learns.Count > 0 ? learns : null,
            budgets.Count > 0 ? budgets : null,
            domains.Count > 0 ? domains : null,
            worlds.Count > 0 ? worlds : null,
            migrations.Count > 0 ? migrations : null,
            roleTasks.Count > 0 ? roleTasks : null) { Assurance = assurance };
        if (!_syntaxOnly) LowerActors(spec, actors);
        return spec;
    }

    private AssuranceDecl ParseAssurance()
    {
        Expect("assurance");
        var name = ExpectIdent();
        Expect("{");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int? threshold = null;
        while (!Match("}"))
        {
            Expect("require");
            var requirement = ExpectIdent();
            if (!seen.Add(requirement))
                throw new FormatException($"Line {Peek().Line}: duplicate assurance requirement '{requirement}'.");
            switch (requirement)
            {
                case "unbounded": Expect("safety"); break;
                case "verified": Expect("liveness"); break;
                case "protected": Expect("irreversible_effects"); break;
                case "no_vacuity": break;
                case "mutation_score":
                    Expect(">=");
                    var token = Next();
                    if (token.Kind != "NUMBER" || !int.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var percent) || percent > 100)
                        throw new FormatException($"Line {token.Line}: mutation_score requires a whole percentage from 0 to 100.");
                    Expect("%");
                    threshold = percent;
                    break;
                default: throw new FormatException($"Line {Peek().Line}: unknown assurance requirement '{requirement}'.");
            }
            Match(";");
        }
        if (seen.Count == 0) throw new FormatException($"Assurance '{name}' needs at least one requirement.");
        return new(name, seen.Contains("unbounded"), seen.Contains("verified"), seen.Contains("protected"), seen.Contains("no_vacuity"), threshold);
    }

    private static void CheckNoDuplicates(string kind, IEnumerable<string> names) =>
        CheckNoDuplicates(kind, names.Select(n => (n, (SourceSpan?)null)));

    private static void CheckNoDuplicates(string kind, IEnumerable<(string Name, SourceSpan? Span)> declarations)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, span) in declarations)
            if (!seen.Add(name))
                throw new FormatException($"{(span is null ? "" : $"Line {span.Line}: ")}Duplicate {kind} declaration '{name}' (use an import alias `import \"...\" as alias` to disambiguate).");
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
        var baseName = ExpectQualifiedIdent();
        string type = baseName;
        if (Match("<"))
        {
            var inner = Nested(ParseTypeName);
            Expect(">");
            type = $"{baseName}<{inner}>";
        }
        if (Match("?"))
            type += "?";
        return type;
    }

    private ToolDecl ParseTool()
    {
        var effect = ExpectIdent() switch
        {
            "pure" => EffectKind.Pure,
            "readonly" => EffectKind.ReadOnly,
            "sandboxed" => EffectKind.SandboxedMutating,
            "irreversible" => EffectKind.ExternalIrreversible,
            var e => throw new FormatException($"Unknown tool effect '{e}'.")
        };
        Expect("tool");
        var name = ExpectIdent();
        Expect("{");
        var ops = new List<ToolOpDecl>();
        double costUsd = 0.0;
        while (Peek().Text != "}")
        {
            var opName = ExpectIdent();
            if (opName == "cost_usd" && Match(":"))
            {
                bool neg = Match("-");
                costUsd = double.Parse(Next().Text, CultureInfo.InvariantCulture) * (neg ? -1.0 : 1.0);
                continue;
            }
            var pars = ParseParamList();
            var retType = Match("->") ? ParseTypeName() : "Str";
            ops.Add(new ToolOpDecl(opName, pars, retType));
        }
        Expect("}");
        return new ToolDecl(name, effect, ops, costUsd);
    }

    private ExternFnDecl ParseExternFn()
    {
        var start = Peek();
        Expect("extern");
        var name = ExpectIdent();
        var pars = ParseParamList();
        Expect("->");
        var retType = ParseTypeName();
        Expr? ensures = Match("ensures") ? ParseExpr() : null;
        return Mark(new ExternFnDecl(name, pars, retType, ensures), start);
    }

    private MemoryDecl ParseMemory(bool isPrivate = false)
    {
        var start = Peek();
        if (!isPrivate) Expect("memory");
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
        var classification = isPrivate ? "Private" : ExpectIdent();
        return Mark(new MemoryDecl(name, kind, classification), start);
    }

    private MemoryGroupDecl ParseMemoryGroup()
    {
        var start = Peek();
        Expect("group");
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
        return Mark(new MemoryGroupDecl(name, grants), start);
    }

    private JudgeDecl ParseJudge()
    {
        var start = Peek();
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
        return Mark(new JudgeDecl(name, pars, tier, questions), start);
    }

    private static void ValidateBuiltin(CallExpr call)
    {
        var arity = AorgSyntax.ScalarBuiltinArity(call.FuncName);
        if (call.FuncName == "effect_hash" && call.Args.Count > 0) return;
        var line = AorgSourceMap.Get(call)?.Line;
        if (arity == 0)
            throw new FormatException($"Line {line}: Unknown or invalid function '{call.FuncName}'.");
        if (call.Args.Count != arity)
            throw new FormatException($"Line {line}: '{call.FuncName}' expects {arity} argument(s), got {call.Args.Count}.");
    }

    // Only actor statements can lower decisions to evaluation steps, with their own tunable scope.
    private static void ValidatePureExpression(Expr expression, IReadOnlyList<DecisionDecl> decisions)
    {
        AorgSyntax.Walk(expression, node =>
        {
            if (node is not CallExpr call) return;
            if (decisions.Any(d => d.Name == call.FuncName))
                throw new FormatException($"Line {AorgSourceMap.Get(call)?.Line}: Call decision '{call.FuncName}' in a handler or action and pass its result as an argument.");
            ValidateBuiltin(call);
        });
    }

    private static bool IsEnumLabel(Expr value, EnumDecl domain) => value switch
    {
        IdentExpr id => domain.Values.Contains(id.Name),
        LiteralExpr { Value: string label } => domain.Values.Contains(label),
        _ => false
    };

    private static void ValidateDecisions(List<DecisionDecl> decisions, List<EnumDecl> enums)
    {
        CheckNoDuplicates("decision", decisions.Select(d => d.Name));
        foreach (var decision in decisions)
        {
            if (AorgSyntax.ScalarBuiltinArity(decision.Name) != 0 || decision.Name is "effect_hash" or "approved_by" or "tunable")
                throw new FormatException($"Decision '{decision.Name}' conflicts with a built-in function.");
            CheckNoDuplicates($"parameter in decision '{decision.Name}'", decision.Params.Select(p => p.Name));
            foreach (var expression in AorgSyntax.DecisionExpressions(decision))
                ValidatePureExpression(expression, decisions);

            if (decision.Protocol?.ApproversDecisionName is { } target)
            {
                var inner = decisions.FirstOrDefault(d => d.Name == target);
                if (inner is not { HitPolicy: "collect" } || inner.ReturnType != decision.ReturnType ||
                    !inner.Params.SequenceEqual(decision.Params))
                    throw new FormatException($"Protocol '{decision.Name}' requires a collect decision '{target}' with identical parameter names, order, types and return type.");
            }

            var domain = enums.FirstOrDefault(e => e.Name == decision.ReturnType);
            if (domain is null) continue;
            if (decision.HitPolicy is not ("first" or "unique"))
                throw new FormatException($"Decision '{decision.Name}' cannot return enum '{domain.Name}' with policy '{decision.HitPolicy}'.");
            foreach (var row in decision.Rows)
            {
                bool valid = row.Result is IdentExpr id && decision.Params.FirstOrDefault(p => p.Name == id.Name) is { } param
                    ? param.TypeName == domain.Name : IsEnumLabel(row.Result, domain);
                if (!valid)
                    throw new FormatException($"Line {AorgSourceMap.Get(row)?.Line}: Decision '{decision.Name}' must return a value of '{domain.Name}', got '{AorgSyntax.Print(row.Result)}'.");
            }
        }
    }

    private DecisionDecl ParseDecision(List<EnumDecl> enums)
    {
        Expect("decision");
        var name = ExpectIdent();
        var pars = ParseParamList();
        var retType = Match("->") ? ParseTypeName() : null;
        if (Peek().Text is "first" or "unique" or "collect")
        {
            var hitPolicy = ExpectIdent();
            Expect("{");
            var rows = new List<DecisionRow>();
            while (Peek().Text != "}")
            {
                var rowStart = Peek();
                var fallback = Match("else");
                var cond = fallback ? new LiteralExpr(true) : ParseExpr();
                Expect("=>");
                _inDecisionResult = true;
                var res = ParseExpr();
                _inDecisionResult = false;
                rows.Add(Mark(new DecisionRow(cond, res), rowStart));
                if (fallback && (hitPolicy != "first" || Peek().Text != "}"))
                    throw new FormatException($"Line {rowStart.Line}: 'else' must be the final row of a first decision.");
            }
            Expect("}");
            if (retType is null)
            {
                if (hitPolicy is not ("first" or "unique") || rows.Count == 0 ||
                    rows.Any(r => r.Result is not IdentExpr id || pars.Any(p => p.Name == id.Name)))
                    throw new FormatException($"Decision '{name}' needs an explicit return type unless all results are symbolic alternatives of a first or unique decision.");
                retType = name + "Result";
                enums.Add(new EnumDecl(retType, rows.Select(r => ((IdentExpr)r.Result).Name).Distinct(StringComparer.Ordinal).ToList()));
            }
            return new DecisionDecl(name, pars, retType, hitPolicy, rows);
        }

        if (retType is null)
            throw new FormatException($"Line {Peek().Line}: Expected a result type or 'first' or 'unique' after decision '{name}'.");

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
                    if (Peek().Kind == "IDENT")
                    {
                        approversDec = ExpectQualifiedIdent();
                        var args = ParseArgExprList();
                        // Protocol evaluation shares the caller's environment, not positional arguments.
                        if (args.Count != pars.Count || args.Where((arg, i) => arg is not IdentExpr id || id.Name != pars[i].Name).Any())
                            throw new FormatException($"Protocol '{name}' must forward its parameters unchanged to '{approversDec}'.");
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
                    throw new FormatException($"Line {Peek().Line}: Unexpected field '{prop}' in protocol '{name}'.");
                }
            }
            Expect("}");
            return new DecisionDecl(name, pars, retType, "protocol", [],
                Protocol: new ProtocolSpec(kind, approversDec, staticApprovers, vetoers, consults));
        }

        throw new FormatException($"Line {Peek().Line}: Expected a hit policy, 'utility', or 'protocol' in decision '{name}'.");
    }

    private RoleDecl ParseRole()
    {
        Expect("role");
        var name = ExpectIdent();
        if (!Match("sla")) return new RoleDecl(name, "expire", null);
        var slaDuration = ParseDurationLiteral();
        Expect("timeout");
        var timeoutAction = ExpectIdent();
        string? escalateTarget = null;
        if (timeoutAction == "escalate")
        {
            Expect("(");
            escalateTarget = ExpectQualifiedIdent();
            Expect(")");
        }
        return new RoleDecl(name, timeoutAction, escalateTarget, slaDuration);
    }

    private RoleTaskDecl ParseRoleTask()
    {
        bool approval = Match("approval");
        if (!approval) Expect("task");
        var name = ExpectIdent();
        var pars = Peek().Text == "(" ? ParseParamList() : [];
        Expect("{");
        var prompt = "";
        var responseFields = new List<RoleTaskResponseFieldDecl>();
        Expr? authorizesWhen = null;
        if (approval)
        {
            responseFields.Add(new("approved", "Bool"));
            authorizesWhen = new IdentExpr("approved");
        }

        void ParseResponseField()
        {
            bool isOptional = Match("optional");
            var fname = ExpectIdent();
            if (approval && fname == "approved")
                throw new FormatException($"Line {Peek().Line}: Approval '{name}' already declares 'approved'.");
            Expect(":");
            var ftype = ParseTypeName();
            var defVal = Match("=") ? ParseExpr() : null;
            responseFields.Add(new(fname, ftype, isOptional, defVal));
            Match(",");
        }

        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            if (Match("prompt"))
            {
                prompt = ExpectString();
            }
            else if (approval)
            {
                ParseResponseField();
            }
            else if (Match("response"))
            {
                Expect("{");
                while (Peek().Text != "}" && Peek().Kind != "EOF")
                    ParseResponseField();
                Expect("}");
            }
            else if (Match("authorizes"))
            {
                Expect("when");
                authorizesWhen = ParseExpr();
            }
            else
            {
                throw new FormatException($"Line {Peek().Line}: Unexpected field '{Peek().Text}' inside task '{name}'.");
            }
            Match(",");
        }
        Expect("}");
        return new RoleTaskDecl(name, pars, prompt, responseFields, authorizesWhen);
    }

    private void SkipBalancedBlock()
    {
        Expect("{");
        int depth = 1;
        while (depth > 0)
        {
            var token = Next();
            if (token.Kind == "EOF") throw new FormatException($"Line {token.Line}: Expected '}}' before end of file.");
            if (token.Kind != "SYM") continue;
            if (token.Text == "{") depth++;
            else if (token.Text == "}") depth--;
        }
    }

    private string ParseDurationLiteral()
    {
        var numTok = Next().Text;
        if (!int.TryParse(numTok, out var n) || n <= 0)
            throw new FormatException($"Line {Peek().Line}: Expected positive integer duration, got '{numTok}'.");
        var unitTok = (Peek().Kind == "IDENT" && Peek().Text is "ms" or "s" or "m" or "h" or "d")
            ? Next().Text
            : throw new FormatException($"Line {Peek().Line}: Expected duration unit (ms|s|m|h|d) after '{numTok}', got '{Peek().Text}'.");
        return numTok + unitTok;
    }

    private ActorDecl ParseActor()
    {
        var actorStart = Peek();
        bool isStateless = false;
        bool isReentrant = false;
        while (Peek() is { Kind: "IDENT", Text: "stateless" or "reentrant" })
        {
            if (Match("stateless")) isStateless = true;
            else if (Match("reentrant")) isReentrant = true;
        }
        Expect("actor");
        var name = ExpectIdent();
        FieldDecl? keyBy = null;
        if (Match("["))
        {
            var key = ExpectIdent();
            Expect(":");
            keyBy = new FieldDecl(key, ParseTypeName());
            Expect("]");
        }
        Expect("{");
        var stateFields = new List<StateFieldDecl>();
        var memGroups = new List<string>();
        var handlers = new List<ActorHandler>();
        var actions = new Dictionary<string, ActorAction>(StringComparer.Ordinal);

        while (Peek().Text != "}")
        {
            if (Match("state"))
            {
                Expect("{");
                while (Peek().Text != "}")
                {
                    var fn = ExpectIdent();
                    var ft = Match(":") ? ParseTypeName() : null;
                    Expect("=");
                    var defVal = ParseExpr();
                    ft ??= ActorLiteralType(defVal) ?? throw new FormatException(
                        $"Line {Peek().Line}: Cannot infer the type of state field '{fn}'. Add an explicit type annotation.");
                    stateFields.Add(new StateFieldDecl(fn, ft, defVal));
                }
                Expect("}");
            }
            else if (Match("memory"))
            {
                memGroups.AddRange(ParseNames());
            }
            else if (Match("action"))
            {
                var start = Peek();
                var action = ExpectIdent();
                var parameters = ParseParamList();
                if (parameters.Select(p => p.Name).Distinct().Count() != parameters.Count)
                    throw new FormatException($"Line {start.Line}: Duplicate parameter in action '{action}'.");
                var body = ParseActorBlock();
                if (!actions.TryAdd(action, Mark(new ActorAction(action, parameters, body), start)))
                    throw new FormatException($"Line {start.Line}: Duplicate action '{action}' in actor '{name}'.");
            }
            else if (Peek().Text is "reentrant" or "on")
            {
                var handlerStart = Peek();
                bool handlerReentrant = Match("reentrant");
                Expect("on");
                if (Match("timer"))
                {
                    var timerName = ExpectIdent();
                    handlers.Add(new ActorHandler(
                        "_tick",
                        OrgStepKernel.TimerMsgType(timerName),
                        [OrgStepKernel.TimerSender],
                        ParseActorBlock(),
                        HandlerKind: "timer",
                        IsReentrant: handlerReentrant || isReentrant));
                }
                else if (Match("reminder"))
                {
                    var reminderName = ExpectIdent();
                    handlers.Add(new ActorHandler(
                        "_tick",
                        OrgStepKernel.ReminderMsgType(reminderName),
                        [OrgStepKernel.ReminderSender],
                        ParseActorBlock(),
                        HandlerKind: "reminder",
                        IsReentrant: handlerReentrant || isReentrant));
                }
                else if (Match("timeout"))
                {
                    string pName = "_timeout";
                    string taskName;
                    if (Peek(1).Text == ":")
                    {
                        pName = ExpectIdent();
                        Expect(":");
                        taskName = ExpectQualifiedIdent();
                    }
                    else
                    {
                        taskName = ExpectQualifiedIdent();
                    }
                    handlers.Add(new ActorHandler(
                        pName,
                        OrgStepKernel.RoleTaskTimeoutMsgType(taskName),
                        [OrgStepKernel.RoleTaskTimeoutSender],
                        ParseActorBlock(),
                        HandlerKind: "role_task_timeout",
                        IsReentrant: handlerReentrant || isReentrant));
                }
                else
                {
                    var pName = Peek(1).Text == ":" ? ExpectIdent() : null;
                    if (pName is not null) Expect(":");
                    var msgType = ExpectQualifiedIdent();
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (pName is null && Match("{"))
                    {
                        while (Peek().Text != "}")
                        {
                            var field = ExpectIdent();
                            var alias = Match(":") ? ExpectIdent() : field;
                            if (fields.ContainsValue(field) || !fields.TryAdd(alias, field))
                                throw new FormatException($"Line {Peek().Line}: Duplicate field '{field}' or binding '{alias}' in '{msgType}'.");
                            if (!Match(",")) break;
                        }
                        Expect("}");
                    }
                    Expect("from");
                    var sources = ParseNames("|");
                    var body = ParseActorBlock();
                    handlers.Add(new ActorHandler(
                        pName ?? FreshActorName("msg"),
                        msgType,
                        sources,
                        body,
                        HandlerKind: "message",
                        IsReentrant: handlerReentrant || isReentrant));
                    if (fields.Count != 0) _actorPatterns.Add(handlers[^1], fields);
                }
                Mark(handlers[^1], handlerStart);
            }
            else
            {
                throw new FormatException($"Line {Peek().Line}: Unexpected token '{Peek().Text}' in actor {name}");
            }
        }
        Expect("}");
        var actor = Mark(new ActorDecl(name, keyBy, stateFields, memGroups, handlers, isStateless, isReentrant), actorStart);
        _actorActions.Add(actor, actions);
        return actor;
    }

    private List<ActorStmt> ParseActorBlock()
    {
        Expect("{");
        var body = ParseActorStmts();
        Expect("}");
        return body;
    }

    private List<ActorStmt> ParseActorStmts()
    {
        var list = new List<ActorStmt>();
        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            var stmtStart = Peek();
            int countBefore = list.Count;
            ParseOneActorStmt(list);
            for (int k = countBefore; k < list.Count; k++)
                Mark(list[k], stmtStart);
        }
        return list;
    }

    private void ParseOneActorStmt(List<ActorStmt> list)
    {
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
                    var jn = ExpectQualifiedIdent();
                    list.Add(new LetJudgeStmt(vname, jn, ParseArgExprList()));
                }
                else if (Match("extern"))
                {
                    var en = ExpectQualifiedIdent();
                    list.Add(new LetExternStmt(vname, en, ParseArgExprList()));
                }
                else if (Match("call"))
                {
                    var fullCall = ExpectQualifiedIdent();
                    var lastDot = fullCall.LastIndexOf('.');
                    if (lastDot <= 0) throw new FormatException($"Expected Tool.op in call '{fullCall}'");
                    var tool = fullCall[..lastDot];
                    var op = fullCall[(lastDot + 1)..];
                    list.Add(new LetCallStmt(vname, tool, op, ParseArgExprList()));
                }
                else
                {
                    list.Add(new ActorLet(vname, ParseExpr()));
                }
            }
            else if (Peek(1).Text is not ("=" or "+=") && Match("do"))
            {
                list.Add(new ActorDo(ExpectIdent(), ParseArgExprList()));
            }
            else if (Peek(1).Text is not ("=" or "+=") && Match("match"))
            {
                var value = ParseExpr();
                Expect("{");
                var arms = new List<ActorArm>();
                while (Peek().Text != "}")
                {
                    // Each match arm lowers to another nested if.
                    EnterBranch();
                    var start = Peek();
                    var label = ExpectIdent();
                    Expect("=>");
                    List<ActorStmt> body;
                    if (Peek().Text == "{") body = ParseActorBlock();
                    else
                    {
                        var statement = Peek();
                        body = [];
                        ParseOneActorStmt(body);
                        foreach (var item in body) Mark(item, statement);
                    }
                    arms.Add(Mark(new ActorArm(label, body), start));
                    Match(",");
                }
                Expect("}");
                _branchDepth -= arms.Count;
                list.Add(new ActorMatch(value, arms));
            }
            else if (Match("call"))
            {
                var fullCall = ExpectQualifiedIdent();
                var lastDot = fullCall.LastIndexOf('.');
                if (lastDot <= 0) throw new FormatException($"Expected Tool.op in call '{fullCall}'");
                var tool = fullCall[..lastDot];
                var op = fullCall[(lastDot + 1)..];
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
            else if (Match("curate"))
            {
                var mem = ExpectIdent();
                Expect("(");
                var entry = ParseExpr();
                Expect(")");
                list.Add(new CurateMemoryStmt(mem, entry));
            }
            else if (Peek(1).Text is not ("=" or "+=") && Match("timer"))
            {
                var tname = ExpectIdent();
                Expect("after");
                var afterDur = ParseDurationLiteral();
                string? everyDur = Match("every") ? ParseDurationLiteral() : null;
                list.Add(new ScheduleTimerStmt(tname, afterDur, everyDur));
            }
            else if (Peek(1).Text is not ("=" or "+=") && Match("reminder"))
            {
                var rname = ExpectIdent();
                Expect("after");
                var afterDur = ParseDurationLiteral();
                string? everyDur = Match("every") ? ParseDurationLiteral() : null;
                list.Add(new ScheduleReminderStmt(rname, afterDur, everyDur));
            }
            else if (Peek(1).Text is not ("=" or "+=") && Match("cancel"))
            {
                if (Match("timer")) list.Add(new CancelTimerStmt(ExpectIdent()));
                else { Expect("reminder"); list.Add(new CancelReminderStmt(ExpectIdent())); }
            }
            else if (Match("emit"))
            {
                var msgType = ExpectQualifiedIdent();
                var args = ParseArgExprList();
                Expect("->");
                var targets = new List<string> { ExpectIdent() };
                while (Peek(2).Text != "=>" && Match(",")) targets.Add(ExpectIdent());
                list.Add(new EmitStmt(msgType, args, targets));
            }
            else if (Peek().Text == "assign" && Peek(1).Text is not ("=" or "+="))
            {
                Expect("assign");
                var taskName = ExpectQualifiedIdent();
                var args = Peek().Text == "(" ? ParseArgExprList() : [];
                Expect("->");
                var rolesExpr = ParseExpr();
                Expr? hashExpr = null;
                if (Match("for"))
                {
                    var operation = Peek();
                    var name = ExpectQualifiedIdent();
                    if (!name.Contains('.'))
                        throw new FormatException($"Line {operation.Line}: Expected Tool.op(...) after 'for'.");
                    var hash = Mark(new CallExpr("effect_hash", [new LiteralExpr(name), .. ParseArgExprList()]), operation);
                    _actorOperations.Add(hash, name);
                    hashExpr = hash;
                }
                else if (Match("on_hash")) hashExpr = ParseExpr();
                list.Add(new AssignRoleTaskStmt(taskName, args, rolesExpr, hashExpr));
            }
            else if (Match("escalate"))
            {
                var role = ExpectIdent();
                Expect("reason");
                var reason = ExpectString();
                list.Add(new EscalateStmt(role, reason));
            }
            else if (Peek().Text == "if") list.Add(ParseActorIf());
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
    }

    private IfStmt ParseActorIf()
    {
        EnterBranch();
        var ifStart = Expect("if");
        var cond = ParseExpr();
        var thenB = ParseActorBlock();
        List<ActorStmt> elseB = !Match("else") ? [] : Peek().Text == "if" ? [ParseActorIf()] : ParseActorBlock();
        _branchDepth--;
        return Mark(new IfStmt(cond, thenB, elseB), ifStart);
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

    private List<string> ParseNames(string separator = ",")
    {
        var names = new List<string> { ExpectQualifiedIdent() };
        while (Match(separator)) names.Add(ExpectQualifiedIdent());
        return names;
    }

    private int ParseAgentLimit(string limit)
    {
        var t = Next();
        if (t.Kind != "NUMBER" || !int.TryParse(t.Text, CultureInfo.InvariantCulture, out int value))
            throw new FormatException($"Line {t.Line}: Expected an integer for '{limit}'.");
        return value;
    }

    private AgentDecl ParseAgent()
    {
        Expect("agent");
        var name = ExpectIdent();
        string? threadBy = null;
        if (Match("["))
        {
            threadBy = ExpectIdent();
            Expect("]");
        }
        Expect("{");
        var modelTier = "reasoning-high";
        var maxTurns = 8;
        int? maxTokens = null;
        var privateMems = new List<MemoryDecl>();
        var memGroups = new List<MemoryGroupBinding>();
        var tools = new List<ToolBinding>();
        var skills = new List<string>();
        var decisions = new List<string>();
        var receives = new List<string>();
        var emits = new List<AgentEmitRoute>();
        var escalatesTo = "Admin";
        string? directive = null;

        while (!Match("}"))
        {
            if (Peek().Kind == "STRING")
            {
                if (directive is not null)
                    throw new FormatException($"Line {Peek().Line}: Duplicate directive for agent '{name}'.");
                directive = ExpectString();
                continue;
            }
            var k = ExpectIdent();
            switch (k)
            {
                case "model":
                    modelTier = ExpectString();
                    if (Match("turns")) maxTurns = ParseAgentLimit("turns");
                    if (Match("tokens")) maxTokens = ParseAgentLimit("tokens");
                    break;

                case "private_memory":
                    Expect("{");
                    while (Peek().Text != "}")
                    {
                        privateMems.Add(ParseMemory(isPrivate: true));
                        Match(",");
                    }
                    Expect("}");
                    break;

                case "memory":
                    do
                    {
                        var gn = ExpectIdent();
                        List<string>? att = null;
                        if (Match("(")) { att = ParseNames("|"); Expect(")"); }
                        memGroups.Add(new MemoryGroupBinding(gn, att));
                    } while (Match(","));
                    break;

                case "tools":
                    do
                    {
                        var tn = ExpectQualifiedIdent();
                        List<string>? ops = null;
                        if (Match("(")) { ops = ParseNames(); Expect(")"); }
                        tools.Add(new ToolBinding(tn, ops));
                    } while (Match(","));
                    break;

                case "skills":
                    skills.AddRange(ParseNames());
                    break;

                case "decisions":
                    decisions.AddRange(ParseNames());
                    break;

                case "receives":
                    receives.AddRange(ParseNames());
                    break;

                case "emits":
                    do
                    {
                        var mt = ExpectQualifiedIdent();
                        Expect("->");
                        emits.Add(new AgentEmitRoute(mt, ParseNames("|")));
                    } while (Match(","));
                    break;

                case "escalates":
                    escalatesTo = ExpectQualifiedIdent();
                    break;

                default:
                    throw new FormatException($"Line {Peek().Line}: Unexpected field '{k}' in agent '{name}'.");
            }
        }
        return new AgentDecl(name, modelTier, maxTurns, memGroups, tools, decisions, receives, emits, escalatesTo, directive ?? "", privateMems, threadBy, maxTokens, skills);
    }

    private static void ResolveAgentTools(List<AgentDecl> agents, List<ToolDecl> tools)
    {
        // A dotted binding can be either an imported tool or one operation on a tool.
        var declared = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        for (int i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            var bindings = new List<ToolBinding>();
            foreach (var binding in agent.Tools)
            {
                var tool = binding.ToolName;
                var ops = binding.AllowedOps;
                var dot = tool.LastIndexOf('.');
                if (dot > 0 && ops is null && declared.ContainsKey(tool[..dot]))
                {
                    if (declared.ContainsKey(tool))
                        throw new FormatException($"Agent '{agent.Name}': ambiguous tool binding '{tool}'. Use explicit operation lists.");
                    ops = [tool[(dot + 1)..]];
                    tool = tool[..dot];
                }
                if (ops is not null && declared.TryGetValue(tool, out var declaration))
                    foreach (var op in ops)
                        if (!declaration.OpDecls.Any(o => o.Name == op))
                            throw new FormatException($"Agent '{agent.Name}': unknown operation '{tool}.{op}'.");
                var existing = bindings.FindIndex(b => b.ToolName == tool);
                if (existing < 0) bindings.Add(new(tool, ops));
                else if (ops is not null && bindings[existing].AllowedOps is { } previous)
                    bindings[existing] = new(tool, previous.Concat(ops).Distinct(StringComparer.Ordinal).ToList());
                else
                    throw new FormatException($"Agent '{agent.Name}': duplicate binding for tool '{tool}'.");
            }
            if (bindings.SequenceEqual(agent.Tools)) continue;
            agents[i] = agent with { Tools = bindings };
            if (AorgSourceMap.Get(agent) is { } span) AorgSourceMap.Record(agents[i], span);
        }
    }

    private PolicyDecl ParsePolicy()
    {
        var start = Peek();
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
                var toolName = ExpectQualifiedIdent();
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
        return Mark(new PolicyDecl(name, rules), start);
    }

    private LearnDecl ParseLearn()
    {
        Expect("learn");
        var name = ExpectIdent();
        Expect("{");
        var targets = new List<string>();
        string evalPath = "";
        bool evalFrozen = false;
        string metric = "accuracy";
        double stepSize = 0.05;
        string? reqRole = null;

        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            if (Match("targets"))
            {
                Expect(":");
                Expect("[");
                if (Peek().Text != "]")
                {
                    do
                    {
                        if (Peek().Kind == "STRING")
                            targets.Add(ExpectString());
                        else
                        {
                            var baseName = ExpectIdent();
                            if (Match("#"))
                                baseName += "#" + Next().Text;
                            targets.Add(baseName);
                        }
                    } while (Match(","));
                }
                Expect("]");
            }
            else if (Match("evaluator"))
            {
                Expect(":");
                if (Match("frozen"))
                {
                    evalFrozen = true;
                    Expect("(");
                    evalPath = ExpectString();
                    Expect(")");
                }
                else
                {
                    evalFrozen = false;
                    evalPath = Peek().Kind == "STRING" ? ExpectString() : ExpectIdent();
                }
            }
            else if (Match("metric"))
            {
                Expect(":");
                metric = Peek().Kind == "STRING" ? ExpectString() : ExpectIdent();
            }
            else if (Match("step_size"))
            {
                Expect(":");
                stepSize = double.Parse(Next().Text, System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (Match("require_approval"))
            {
                Expect(":");
                reqRole = ExpectIdent();
            }
            else
            {
                throw new FormatException($"Line {Peek().Line}: Unexpected field '{Peek().Text}' inside learn '{name}'");
            }
        }
        Expect("}");
        return new LearnDecl(name, targets, evalPath, evalFrozen, metric, stepSize, reqRole);
    }

    private BudgetDecl ParseBudget()
    {
        var start = Peek();
        Expect("budget");
        var name = ExpectIdent();
        Expect("{");
        double? maxUsd = null;
        int? maxTokens = null;
        int? maxLatencyMs = null;
        string onExceeded = "halt";
        string? escalateRole = null;

        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            if (Match("max_usd_per_correlation"))
            {
                Expect(":");
                bool neg = Match("-");
                maxUsd = double.Parse(Next().Text, CultureInfo.InvariantCulture) * (neg ? -1.0 : 1.0);
            }
            else if (Match("max_tokens_per_correlation"))
            {
                Expect(":");
                bool neg = Match("-");
                maxTokens = int.Parse(Next().Text, CultureInfo.InvariantCulture) * (neg ? -1 : 1);
            }
            else if (Match("max_latency_ms"))
            {
                Expect(":");
                bool neg = Match("-");
                maxLatencyMs = int.Parse(Next().Text, CultureInfo.InvariantCulture) * (neg ? -1 : 1);
            }
            else if (Match("on_exceeded"))
            {
                if (!Match("->")) Expect(":");
                if (Match("escalate"))
                {
                    onExceeded = "escalate";
                    if (Match("(")) { escalateRole = ExpectIdent(); Expect(")"); }
                    else escalateRole = ExpectIdent();
                }
                else
                {
                    onExceeded = ExpectIdent();
                }
            }
            else
            {
                throw new FormatException($"Line {Peek().Line}: Unexpected field '{Peek().Text}' inside budget '{name}'");
            }
            Match(",");
        }
        Expect("}");
        return Mark(new BudgetDecl(name, maxUsd, maxTokens, maxLatencyMs, onExceeded, escalateRole), start);
    }

    private DomainDecl ParseDomain(
        List<EnumDecl> enums,
        List<MsgDecl> msgs,
        List<ToolDecl> tools,
        List<ExternFnDecl> externs,
        List<MemoryDecl> memories,
        List<MemoryGroupDecl> groups,
        List<JudgeDecl> judges,
        List<DecisionDecl> decisions,
        List<RoleDecl> roles,
        List<RoleTaskDecl> roleTasks,
        List<ActorDecl> actors,
        List<AgentDecl> agents,
        List<PolicyDecl> policies,
        List<BudgetDecl> budgets,
        List<SkillDecl> skills)
    {
        Expect("domain");
        var name = ExpectIdent();
        string? sourcePath = null;
        var exportsMsgs = new List<string>();
        var importsMsgs = new List<string>();
        var exportsMems = new List<string>();
        var domActors = new List<string>();
        var domAgents = new List<string>();
        var assumes = new List<string>();
        var guarantees = new List<string>();
        var contracts = new List<DomainContract>();

        if (Match("from")) sourcePath = ExpectString();
        if (sourcePath is not null && !_syntaxOnly)
        {
            if (_selfContained)
                throw new FormatException($"Domain '{name}' is loaded from a file ('{sourcePath}'). Source sent to a server must be complete; write the domain here instead.");
            var resolved = Path.IsPathRooted(sourcePath)
                ? sourcePath
                : Path.GetFullPath(Path.Combine(_baseDirectory ?? Directory.GetCurrentDirectory(), sourcePath));
            if (!File.Exists(resolved))
                throw new FileNotFoundException($"Domain '{name}' module file not found: {resolved}");
            if (!_importStack.Add(resolved))
                throw new FormatException($"Cyclic domain module import detected involving '{resolved}'.");
            OrgSpec sub;
            try
            {
                var subSource = File.ReadAllText(resolved);
                var subTokens = Tokenize(subSource);
                var subDir = Path.GetDirectoryName(resolved);
                sub = new AorgParser(subTokens, subDir, _rootDirectory, _importStack, resolved).ParseOrg();
                if (sub.Assurance is not null)
                    throw new FormatException($"Domain '{name}' declares assurance; place assurance and its verify blocks in the root org.");
                if (sub.Verifications.Any(v => v.ConservationClaims.Count > 0))
                    throw new FormatException($"Domain '{name}' contains a conservation claim. Declare it in the root org's verify block so it covers all actors.");
                if (sub.Verifications.Any(v => v.KeyRelationClaims.Count > 0))
                    throw new FormatException($"Domain '{name}' contains a same-key relational invariant. Declare it in the root org's verify block.");
                if (sub.Verifications.Any(v => v.HasMonitors))
                    throw new FormatException($"Domain '{name}' cannot import recurring response or precedence claims. Verify the module directly with BFS.");
                if (sub.Verifications.Any(v => v.EffectList.Count > 0))
                    throw new FormatException($"Domain '{name}' cannot import effect contracts. Verify the module directly with BFS.");
            }
            finally
            {
                _importStack.Remove(resolved);
            }
            void MergeUnique<T>(List<T> target, IEnumerable<T> src, Func<T, string> keyOf)
            {
                var existing = target.Select(keyOf).ToHashSet(StringComparer.Ordinal);
                foreach (var item in src)
                    if (existing.Add(keyOf(item))) target.Add(item);
            }
            MergeUnique(enums, sub.Enums, x => x.Name);
            MergeUnique(msgs, sub.Messages, x => x.Name);
            MergeUnique(tools, sub.Tools, x => x.Name);
            MergeUnique(externs, sub.ExternFunctions, x => x.Name);
            MergeUnique(memories, sub.Memories, x => x.Name);
            MergeUnique(groups, sub.MemoryGroups, x => x.Name);
            MergeUnique(judges, sub.Judges, x => x.Name);
            MergeUnique(decisions, sub.Decisions, x => x.Name);
            MergeUnique(roles, sub.Roles, x => x.Name);
            MergeUnique(roleTasks, sub.RoleTaskDecls, x => x.Name);
            MergeUnique(actors, sub.Actors, x => x.Name);
            MergeUnique(agents, sub.Agents, x => x.Name);
            MergeUnique(policies, sub.Policies, x => x.Name);
            MergeUnique(budgets, sub.Budgets, x => x.Name);
            MergeUnique(skills, sub.SkillDecls, x => x.Name);
            domActors.AddRange(sub.Actors.Select(a => a.Name));
            domAgents.AddRange(sub.Agents.Select(a => a.Name));
            var subDom = sub.Domains.FirstOrDefault();
            if (subDom is not null)
            {
                exportsMsgs.AddRange(subDom.ExportsMsgs);
                importsMsgs.AddRange(subDom.ImportsMsgs);
                exportsMems.AddRange(subDom.ExportsMemories);
                assumes.AddRange(subDom.Assumes);
                guarantees.AddRange(subDom.Guarantees);
                contracts.AddRange(subDom.ContractList);
            }
        }
        if (sourcePath is not null && Peek().Text != "{")
            return new DomainDecl(name, exportsMsgs, importsMsgs, exportsMems, domActors, domAgents, assumes, guarantees, sourcePath,
                contracts.Count > 0 ? contracts : null);
        Expect("{");

        List<string> ParseListOfIdOrStr()
        {
            Expect(":"); Expect("[");
            var res = new List<string>();
            while (Peek().Text != "]" && Peek().Kind != "EOF")
            {
                res.Add(Peek().Kind == "STRING" ? ExpectString() : ExpectQualifiedIdent());
                Match(",");
            }
            Expect("]");
            return res;
        }

        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            if (Match("exports_msgs") || Match("exports")) exportsMsgs.AddRange(ParseListOfIdOrStr());
            else if (Match("imports_msgs") || Match("imports")) importsMsgs.AddRange(ParseListOfIdOrStr());
            else if (Match("exports_memories") || Match("exports_memory")) exportsMems.AddRange(ParseListOfIdOrStr());
            else if (Match("actors")) domActors.AddRange(ParseListOfIdOrStr());
            else if (Match("agents")) domAgents.AddRange(ParseListOfIdOrStr());
            else if ((Peek().Text is "assume" or "guarantee") && Peek(1).Kind == "IDENT")
                contracts.Add(ParseDomainContract(guarantees));
            else if (Match("assume") || Match("assumes")) assumes.AddRange(ParseListOfIdOrStr());
            else if (Match("guarantee") || Match("guarantees")) guarantees.AddRange(ParseListOfIdOrStr());
            else throw new FormatException($"Line {Peek().Line}: Unexpected field '{Peek().Text}' inside domain '{name}'");
            Match(",");
        }
        Expect("}");
        return new DomainDecl(name, exportsMsgs, importsMsgs, exportsMems, domActors, domAgents, assumes, guarantees, sourcePath,
            contracts.Count > 0 ? contracts : null);
    }

    /// <summary>`guarantee Name: forall m in Msg: <predicate>` / `assume Name: forall m in Msg: <predicate>`.</summary>
    private DomainContract ParseDomainContract(List<string> guaranteeTags)
    {
        var start = Peek();
        var kind = Next().Text == "guarantee" ? DomainContract.GuaranteeKind : DomainContract.AssumeKind;
        var cname = ExpectIdent();
        Expect(":");
        Expect("forall");
        var qvar = ExpectIdent();
        Expect("in");
        var msgType = ExpectIdent();
        Expect(":");
        var pred = ParseExpr();
        // Predicate guarantees are guarantees: keep the legacy tag list in sync for name-based tooling.
        if (kind == DomainContract.GuaranteeKind && !guaranteeTags.Contains(cname)) guaranteeTags.Add(cname);
        return Mark(new DomainContract(kind, cname, qvar, msgType, pred), start);
    }

    private WorldDecl ParseWorld()
    {
        Expect("world");
        var name = ExpectIdent();
        Expect("{");
        int arrivals = 100;
        int seed = 42;
        double judgeMean = 120.0, judgeStd = 30.0, taskLatMin = 15.0;
        var roleTaskRates = new Dictionary<string, double>(StringComparer.Ordinal);
        var profiles = new List<WorldProfileDecl>();

        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            if (Match("arrivals")) { Expect(":"); arrivals = int.Parse(Next().Text, CultureInfo.InvariantCulture); }
            else if (Match("seed")) { Expect(":"); seed = int.Parse(Next().Text, CultureInfo.InvariantCulture); }
            else if (Match("judge_latency_ms"))
            {
                Expect(":");
                if (Match("normal")) { Expect("("); judgeMean = double.Parse(Next().Text, CultureInfo.InvariantCulture); Expect(","); judgeStd = double.Parse(Next().Text, CultureInfo.InvariantCulture); Expect(")"); }
                else judgeMean = double.Parse(Next().Text, CultureInfo.InvariantCulture);
            }
            else if (Match("role_task_latency_min"))
            {
                Expect(":");
                if (Match("exp") || Match("normal")) { Expect("("); taskLatMin = double.Parse(Next().Text, CultureInfo.InvariantCulture); if (Match(",")) Next(); Expect(")"); }
                else taskLatMin = double.Parse(Next().Text, CultureInfo.InvariantCulture);
            }
            else if (Match("role_task_rate"))
            {
                var role = ExpectIdent();
                Expect(":");
                roleTaskRates[role] = double.Parse(Next().Text, CultureInfo.InvariantCulture);
            }
            else if (Match("profile"))
            {
                var extName = ExpectIdent();
                Expect(":");
                var msgType = ExpectIdent();
                Expect("->");
                var target = ExpectIdent();
                Expect("{");
                var fields = new List<WorldFieldDist>();
                while (Peek().Text != "}" && Peek().Kind != "EOF")
                {
                    var fn = ExpectIdent();
                    Expect(":");
                    if (Match("uniform"))
                    {
                        Expect("(");
                        var lo = double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        if (!Match("..")) Expect(",");
                        var hi = double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Expect(")");
                        fields.Add(new WorldFieldDist(fn, "uniform", lo, hi));
                    }
                    else if (Match("normal"))
                    {
                        Expect("(");
                        var mean = double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Expect(",");
                        var std = double.Parse(Next().Text, CultureInfo.InvariantCulture);
                        Expect(")");
                        fields.Add(new WorldFieldDist(fn, "normal", mean, std));
                    }
                    else if (Match("choice"))
                    {
                        Expect("(");
                        var ch = new List<string>();
                        while (Peek().Text != ")" && Peek().Kind != "EOF")
                        {
                            ch.Add(Peek().Kind == "STRING" ? ExpectString() : Next().Text);
                            Match(",");
                        }
                        Expect(")");
                        fields.Add(new WorldFieldDist(fn, "choice", Choices: ch));
                    }
                    else
                    {
                        var lit = Peek().Kind == "STRING" ? ExpectString() : Next().Text;
                        if (double.TryParse(lit, CultureInfo.InvariantCulture, out var num))
                            fields.Add(new WorldFieldDist(fn, "const", num));
                        else
                            fields.Add(new WorldFieldDist(fn, "choice", Choices: [lit]));
                    }
                    Match(",");
                }
                Expect("}");
                profiles.Add(new WorldProfileDecl(extName, msgType, target, fields));
            }
            else
            {
                throw new FormatException($"Line {Peek().Line}: Unexpected field '{Peek().Text}' inside world '{name}'");
            }
            Match(",");
        }
        Expect("}");
        return new WorldDecl(name, arrivals, seed, profiles, judgeMean, judgeStd, roleTaskRates.Count > 0 ? roleTaskRates : null, taskLatMin);
    }

    private MigrateDecl ParseMigrate()
    {
        Expect("migrate");
        Expect("from");
        var fromVer = ExpectString();
        Expect("{");
        var rules = new List<ActorMigrationRule>();
        while (Peek().Text != "}" && Peek().Kind != "EOF")
        {
            Expect("actor");
            var actorName = ExpectIdent();
            Expect("{");
            var ops = new List<ActorFieldMigration>();
            while (Peek().Text != "}" && Peek().Kind != "EOF")
            {
                if (Match("map"))
                {
                    var src = ExpectIdent();
                    Expect("->");
                    var dst = ExpectIdent();
                    ops.Add(new ActorFieldMigration("map", dst, SourceField: src));
                }
                else if (Match("init"))
                {
                    var dst = ExpectIdent();
                    Expect("=");
                    var expr = ParseExpr();
                    ops.Add(new ActorFieldMigration("init", dst, InitExpr: expr));
                }
                else if (Match("drop"))
                {
                    var oldField = ExpectIdent();
                    ops.Add(new ActorFieldMigration("drop", oldField));
                }
                else
                {
                    throw new FormatException($"Line {Peek().Line}: Unexpected migration op '{Peek().Text}' in actor '{actorName}'");
                }
                Match(",");
            }
            Expect("}");
            rules.Add(new ActorMigrationRule(actorName, ops));
        }
        Expect("}");
        return new MigrateDecl(fromVer, rules);
    }

    private VerifyDecl ParseVerify(IReadOnlyList<ToolDecl> tools, IReadOnlyList<ActorDecl> actors)
    {
        var verifyStart = Peek();
        Expect("verify");
        var name = ExpectIdent();
        Expect("{");
        var bounds = new Dictionary<string, IReadOnlyList<object>>(StringComparer.Ordinal);
        var extEmits = new List<ExternalEmitSpec>();
        var invariants = new List<NamedAssertion>();
        var temporals = new List<NamedAssertion>();
        var conservations = new List<ConservationDecl>();
        var keyRelations = new List<KeyRelationDecl>();
        var effects = new List<EffectAssertion>();
        var responses = new List<ResponseAssertion>();
        var precedences = new List<PrecedenceAssertion>();

        while (Peek().Text != "}")
        {
            var itemStart = Peek();
            if (Match("conservation"))
            {
                var claim = ExpectIdent();
                Expect(":");
                var left = ParseConservationSum();
                Expect("==");
                conservations.Add(Mark(new ConservationDecl(claim, left, ParseConservationSum()), itemStart));
            }
            else if (Match("effect"))
                ParseEffectBlock(tools, effects);
            else if (Match("for"))
                ParseActorProperties(actors, invariants, responses);
            else if (Match("temporal"))
            {
                var property = ExpectIdent();
                Expect(":");
                if (Match("eventually"))
                {
                    temporals.Add(Mark(ParseAssertion(property), itemStart));
                }
                else if (Peek().Text == "forall")
                {
                    var (variable, actor, _) = ParseActorQuantifier(property);
                    Expect("whenever");
                    responses.Add(Mark(ParseResponse(property, actor, variable), itemStart));
                }
                else
                {
                    var message = ExpectIdent();
                    Expect("must_be_preceded_by");
                    var prerequisite = ExpectIdent();
                    Expect("matching");
                    var fields = new List<string> { ExpectIdent() };
                    while (Match(",")) fields.Add(ExpectIdent());
                    precedences.Add(Mark(new PrecedenceAssertion(property, message, prerequisite, fields), itemStart));
                }
            }
            else if (Match("bounds"))
                ParseVerifyBounds(bounds);
            else if (Match("input"))
            {
                var extName = ExpectIdent();
                Expect(":");
                var msgType = ExpectQualifiedIdent();
                Expect("->");
                var target = ExpectIdent();
                bool optional = Match("optional");
                if (!optional) Match("fair");
                extEmits.Add(Mark(new ExternalEmitSpec(extName, msgType, target) { Optional = optional }, itemStart));
            }
            else if (Match("invariant"))
            {
                var iname = ExpectIdent();
                Expect(":");
                if (Peek() is { Kind: "IDENT", Text: "always" })
                    throw new FormatException($"Line {Peek().Line}: Omit 'always' after invariant '{iname}'.");
                if (IsKeyRelation()) keyRelations.Add(Mark(ParseKeyRelation(iname), itemStart));
                else invariants.Add(Mark(ParseAssertion(iname), itemStart));
            }
            else throw new FormatException($"Line {Peek().Line}: Unexpected verify item '{Peek().Text}'.");
        }
        Expect("}");
        return Mark(new VerifyDecl(name, bounds, extEmits, invariants, temporals, effects.Count == 0 ? null : effects)
        {
            Conservations = conservations.Count == 0 ? null : conservations,
            KeyRelations = keyRelations.Count == 0 ? null : keyRelations,
            Responses = responses.Count == 0 ? null : responses,
            Precedences = precedences.Count == 0 ? null : precedences
        }, verifyStart);
    }

    private List<ConservationTerm> ParseConservationSum()
    {
        var terms = new List<ConservationTerm>();
        do
        {
            var start = Peek();
            bool transit = Match("in_transit");
            if (!transit) Expect("sum");
            Expect("(");
            var owner = ExpectIdent();
            Expect(".");
            var field = ExpectIdent();
            Expect(")");
            terms.Add(Mark(new ConservationTerm(owner, field, transit), start));
        } while (Match("+"));
        return terms;
    }

    private (string Variable, string Actor, SourceSpan Target) ParseActorQuantifier(string name)
    {
        Expect("forall");
        var variable = ExpectIdent();
        Expect("in");
        var target = Peek();
        var actor = ExpectIdent();
        if (actor == "__global__")
            throw new FormatException($"Line {target.Line}: '{name}' cannot quantify over reserved target '__global__'. Omit 'forall' for a global property.");
        Expect(":");
        return (variable, actor, new SourceSpan(target.Line, target.Col, target.EndLine, target.EndCol, _sourceFile));
    }

    private NamedAssertion ParseAssertion(string name)
    {
        if (Peek().Text != "forall") return new(name, "__global__", "__global__", ParseExpr());
        var (variable, actor, target) = ParseActorQuantifier(name);
        var assertion = new NamedAssertion(name, variable, actor, ParseExpr());
        AorgSourceMap.RecordTarget(assertion, target);
        return assertion;
    }

    // `forall a in A, b in B same key:` or `forall a in A same key:`
    private bool IsKeyRelation() =>
        Peek().Text == "forall" && Peek(2).Text == "in" && (Peek(4).Text == "," || Peek(4).Text == "same" && Peek(5).Text == "key");

    private KeyRelationDecl ParseKeyRelation(string name)
    {
        Expect("forall");
        var binders = new List<KeyBinder>();
        do
        {
            var variable = ExpectIdent();
            Expect("in");
            var target = Peek();
            var actor = ExpectIdent();
            if (actor == "__global__")
                throw new FormatException($"Line {target.Line}: '{name}' cannot quantify over reserved target '__global__'.");
            if (binders.Any(b => b.Variable == variable))
                throw new FormatException($"Line {target.Line}: '{name}' binds '{variable}' twice.");
            if (binders.Any(b => b.Actor == actor))
                throw new FormatException($"Line {target.Line}: '{name}' binds actor '{actor}' twice; one key has one instance of each actor.");
            binders.Add(new KeyBinder(variable, actor));
        } while (Match(","));
        if (!Match("same") || !Match("key"))
            throw new FormatException($"Line {Peek().Line}: '{name}' quantifies over several actors; end the binders with `same key:` (instances sharing one correlation key).");
        Expect(":");
        return new KeyRelationDecl(name, binders, ParseExpr());
    }

    // --- Precedence-Climbing Expression Parser ---
    private Expr ParseExpr()
    {
        var start = Peek();
        var expr = ParseImplies();
        // Infix and member chains are parsed iteratively but walked recursively later.
        // Leave room for the enclosing declarations in the 64-level JSON manifest.
        if (_syntaxDepth == 0) CheckExpressionDepth(expr, ExpressionDepthBudget(_branchDepth), start.Line);
        return expr;
    }

    private static void CheckExpressionDepth(Expr expr, int remaining, int line)
    {
        if (remaining < 1)
            throw new AorgNestingException($"Line {line}: Expression nesting exceeds the IR depth limit.");
        switch (expr)
        {
            case UnaryExpr unary: CheckExpressionDepth(unary.Operand, remaining - 1, line); break;
            case MemberExpr member: CheckExpressionDepth(member.Target, remaining - 1, line); break;
            case BinaryExpr binary:
                CheckExpressionDepth(binary.Left, remaining - 1, line);
                CheckExpressionDepth(binary.Right, remaining - 1, line);
                break;
            case CallExpr call:
                foreach (var arg in call.Args) CheckExpressionDepth(arg, remaining - 2, line);
                break;
            case SetLiteralExpr set:
                foreach (var item in set.Elements) CheckExpressionDepth(item, remaining - 2, line);
                break;
        }
    }

    private Expr ParseImplies()
    {
        var left = ParseOr();
        if (Match("implies")) return new BinaryExpr("implies", left, Nested(ParseImplies));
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

    // Without a row prefix, a new line beginning with '-' or '(' can start the next guard.
    private bool _inDecisionResult;
    private bool StartsNewGuard => _inDecisionResult && _pos > 0 && Peek().Line > _tokens[_pos - 1].EndLine;

    private Expr ParseAdditive()
    {
        var left = ParseUnary();
        while (Peek().Text == "+" || (Peek().Text == "-" && !StartsNewGuard))
        {
            var op = Next().Text;
            left = new BinaryExpr(op, left, ParseUnary());
        }
        return left;
    }

    private Expr ParseUnary()
    {
        if (Match("!")) return new UnaryExpr("!", Nested(ParseUnary));
        if (Match("-")) return new UnaryExpr("-", Nested(ParseUnary));
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var expr = ParsePrimary();
        while (Match("."))
        {
            var start = Peek();
            expr = Mark(new MemberExpr(expr, ExpectIdent()), start);
        }
        return expr;
    }

    private Expr ParsePrimary()
    {
        if (Match("(")) { var inner = Nested(ParseExpr); Expect(")"); return inner; }
        if (Match("{"))
        {
            var els = new List<Expr>();
            while (Peek().Text != "}") { els.Add(Nested(ParseExpr)); Match(","); }
            Expect("}");
            return new SetLiteralExpr(els);
        }

        var t = Next();
        if (t.Kind == "STRING") return new LiteralExpr(t.Text);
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
        if (t.Kind == "IDENT")
        {
            int suffix = 0;
            while (Peek(suffix).Text == "." && Peek(suffix + 1).Kind == "IDENT") suffix += 2;
            if (Peek(suffix).Text == "(" && (!_inDecisionResult || Peek(suffix).Line == _tokens[_pos + suffix - 1].EndLine))
            {
                var name = t.Text;
                if (suffix > 0)
                {
                    Expect(".");
                    name += "." + ExpectQualifiedIdent();
                }
                return Mark(new CallExpr(name, Nested(ParseArgExprList)), t);
            }
            return Mark(new IdentExpr(t.Text), t);
        }

        throw new FormatException($"Line {t.Line}: Unexpected expression token '{t.Text}'");
    }

    public static List<Token> Tokenize(string src)
    {
        // Multi-line strings (agent directives) must not depend on the checkout's line endings: they feed law_sha256.
        src = src.Replace("\r\n", "\n");
        var tokens = new List<Token>();
        int i = 0, line = 1, lineStart = 0;
        void Add(string kind, string text, int startLine, int startIdx, int startLineStart) =>
            tokens.Add(new Token(kind, text, startLine, startIdx - startLineStart + 1, line, i - lineStart + 1));
        while (i < src.Length)
        {
            char c = src[i];
            if (c == '\n') { line++; i++; lineStart = i; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                while (i < src.Length && src[i] != '\n') i++;
                continue;
            }
            if (c == '"')
            {
                int tokStart = i, tokLineStart = lineStart;
                if (i + 2 < src.Length && src[i + 1] == '"' && src[i + 2] == '"')
                {
                    i += 3;
                    int startLine = line;
                    var sb = new StringBuilder();
                    while (i + 2 < src.Length && !(src[i] == '"' && src[i + 1] == '"' && src[i + 2] == '"'))
                    {
                        if (src[i] == '\n') { line++; lineStart = i + 1; }
                        sb.Append(src[i++]);
                    }
                    if (i + 2 >= src.Length)
                        throw new FormatException($"Line {startLine}: Unterminated multi-line string.");
                    i += 3;
                    Add("STRING", sb.ToString().Trim(), startLine, tokStart, tokLineStart);
                    continue;
                }
                i++;
                var sb1 = new StringBuilder();
                while (i < src.Length && src[i] != '"')
                {
                    if (src[i] == '\\' && i + 1 < src.Length) { i++; }
                    sb1.Append(src[i++]);
                }
                if (i == src.Length)
                    throw new FormatException($"Line {line}: Unterminated string.");
                i++;
                Add("STRING", sb1.ToString(), line, tokStart, tokLineStart);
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
                Add("NUMBER", src[start..i].Replace("_", ""), line, start, lineStart);
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                Add("IDENT", src[start..i], line, start, lineStart);
                continue;
            }

            string[] twoChar = ["->", "=>", "~>", "==", "!=", "<=", ">=", "&&", "||", "+=", ".."];
            var matchedTwo = twoChar.FirstOrDefault(op => i + 1 < src.Length && src.Substring(i, 2) == op);
            if (matchedTwo is not null)
            {
                int start = i;
                i += 2;
                Add("SYM", matchedTwo, line, start, lineStart);
                continue;
            }

            int symStart = i;
            i++;
            Add("SYM", c.ToString(), line, symStart, lineStart);
        }
        return tokens;
    }
}
