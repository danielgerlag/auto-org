namespace AutoOrg.Core;

public sealed partial class AorgParser
{
    // Parser-only forms. Resolve after the entire org (including forward declarations) is available.
    private sealed record ActorAction(string Name, List<FieldDecl> Parameters, List<ActorStmt> Body);
    private sealed record ActorLet(string Name, Expr Value) : ActorStmt;
    private sealed record ActorDo(string Name, List<Expr> Args) : ActorStmt;
    private sealed record ActorArm(string Label, List<ActorStmt> Body);
    private sealed record ActorMatch(Expr Value, List<ActorArm> Arms) : ActorStmt;

    private readonly Dictionary<ActorDecl, Dictionary<string, ActorAction>> _actorActions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ActorHandler, Dictionary<string, string>> _actorPatterns = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CallExpr, string> _actorOperations = new(ReferenceEqualityComparer.Instance);
    private HashSet<string>? _reservedActorNames;
    private int _actorNameIndex;

    private string FreshActorName(string hint)
    {
        _reservedActorNames ??= _tokens.Where(t => t.Kind == "IDENT").Select(t => t.Text).ToHashSet(StringComparer.Ordinal);
        string name;
        do name = $"__aorg_{hint}_{_actorNameIndex++}"; while (!_reservedActorNames.Add(name));
        return name;
    }

    private static string? ActorLiteralType(Expr expr) => expr switch
    {
        LiteralExpr { Value: bool } => "Bool",
        LiteralExpr { Value: string } => "Str",
        LiteralExpr { Value: int } or UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int } } => "Int",
        LiteralExpr { Value: double } or UnaryExpr { Op: "-", Operand: LiteralExpr { Value: double } } => "Float",
        SetLiteralExpr { Elements: [var first, ..] items } when ActorLiteralType(first) is { } type &&
            items.Skip(1).All(el => ActorLiteralType(el) == type) => $"Set<{type}>",
        _ => null
    };

    private void LowerActors(OrgSpec spec, List<ActorDecl> actors)
    {
        for (int i = 0; i < actors.Count; i++)
        {
            // Actors imported from domain files were already lowered by their own parser.
            if (_actorActions.TryGetValue(actors[i], out var actions))
                actors[i] = new ActorLowering(this, spec, actors[i], actions).Lower();
        }
    }

    private sealed class ActorLowering(AorgParser parser, OrgSpec spec, ActorDecl actor, Dictionary<string, ActorAction> actions)
    {
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);

        private sealed record Scope(string? Message, Dictionary<string, string> Fields, Dictionary<string, Expr> Bindings,
            Dictionary<string, string?> Types)
        {
            public Scope Branch() => this with { Bindings = new(Bindings), Types = new(Types) };
        }

        private static T At<T>(T node, object origin) where T : class
        {
            if (AorgSourceMap.Get(origin) is { } span) AorgSourceMap.Record(node, span);
            return node;
        }

        private FormatException Error(object site, string message) =>
            new($"Line {AorgSourceMap.Get(site)?.Line}: Actor '{actor.Name}': {message}");

        private bool IsActorField(string name) => actor.KeyBy?.Name == name || actor.StateFields.Any(f => f.Name == name);

        public ActorDecl Lower()
        {
            foreach (var field in actor.StateFields)
            {
                var domain = spec.Enums.FirstOrDefault(e => e.Name == field.TypeName);
                if (domain is not null && !IsEnumLabel(field.DefaultValue, domain))
                    throw Error(actor, $"Default for '{field.Name}' must be a value of '{domain.Name}'.");
                try
                {
                    var value = ExprEvaluator.Evaluate(field.DefaultValue, new Dictionary<string, object?>());
                    OrgValueTypes.CoerceState(value, field.TypeName);
                }
                catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
                {
                    throw Error(actor, $"Invalid default for '{field.Name}' ({field.TypeName}): {ex.Message}");
                }
            }
            var handlers = actor.Handlers.Select(LowerHandler).ToList();
            // Even an uncalled action must be well formed, in particular non-recursive.
            foreach (var action in actions.Values)
            {
                if (_expanded.Contains(action.Name)) continue;
                var scope = new Scope(null, [], [], []);
                foreach (var p in action.Parameters)
                {
                    scope.Types[p.Name] = p.TypeName;
                    scope.Bindings[p.Name] = new IdentExpr(p.Name);
                }
                Expand(action, scope, []);
            }
            return At(actor with { Handlers = handlers }, actor);
        }

        private ActorHandler LowerHandler(ActorHandler handler)
        {
            var scope = new Scope(handler.ParamName, [], [], []);
            var parameter = handler.ParamName;
            if (IsActorField(parameter))
            {
                parameter = parser.FreshActorName("msg");
                scope.Bindings[handler.ParamName] = new IdentExpr(parameter);
            }
            scope.Types[handler.ParamName] = handler.MsgType;
            if (spec.Messages.FirstOrDefault(m => m.Name == handler.MsgType) is { } msg)
                foreach (var f in msg.Fields) scope.Fields[f.Name] = f.TypeName;
            else if (handler.HandlerKind == "role_task_timeout")
            {
                scope.Fields["role"] = scope.Fields["task"] = "Str";
                scope.Fields["hash"] = "Hash";
                if (actor.KeyBy is { } key) scope.Fields[key.Name] = key.TypeName;
            }
            else if (spec.RoleTaskDecls.FirstOrDefault(t => t.Name == handler.MsgType) is { } task)
            {
                foreach (var f in task.ResponseFields) scope.Fields[f.Name] = f.TypeName;
                scope.Fields["role"] = scope.Fields["principal"] = "Str";
                scope.Fields["hash"] = "Hash";
                if (actor.KeyBy is { } key) scope.Fields[key.Name] = key.TypeName;
            }
            if (parser._actorPatterns.TryGetValue(handler, out var pattern))
            {
                foreach (var (alias, field) in pattern)
                {
                    if (!scope.Fields.TryGetValue(field, out var type))
                        throw Error(handler, $"Unknown field '{field}' on '{handler.MsgType}'.");
                    if (actor.StateFields.Any(f => f.Name == alias) || alias == actor.KeyBy?.Name && alias != field)
                        throw Error(handler, $"Binding '{alias}' shadows actor state or its key. Use a different alias.");
                    scope.Bindings[alias] = new MemberExpr(new IdentExpr(handler.ParamName), field);
                    scope.Types[alias] = type;
                }
            }
            var body = Block(handler.Body, scope);
            // Action inlining and short-circuit decisions can introduce branches absent from the source.
            CheckLoweredDepth(body, 0);
            return At(handler with { ParamName = parameter, Body = body }, handler);
        }

        private static void CheckLoweredDepth(IReadOnlyList<ActorStmt> body, int branches)
        {
            foreach (var statement in body)
            {
                var line = AorgSourceMap.Get(statement)?.Line ?? 1;
                foreach (var expression in AorgSyntax.DirectExpressions(statement))
                    CheckExpressionDepth(expression, ExpressionDepthBudget(branches), line);
                if (statement is not IfStmt choice) continue;
                if (branches >= MaxBranchDepth)
                    throw new AorgNestingException($"Line {line}: Expanded actor branch nesting exceeds {MaxBranchDepth} levels.");
                CheckLoweredDepth(choice.ThenBranch, branches + 1);
                CheckLoweredDepth(choice.ElseBranch, branches + 1);
            }
        }

        private List<ActorStmt> Block(IReadOnlyList<ActorStmt> body, Scope scope, int depth = 0)
        {
            // Calls disappear from the lowered tree. Bound recursion independently of the final IR.
            if (depth > 64)
                throw new AorgNestingException($"Line {AorgSourceMap.Get(actor)?.Line}: Actor expansion nesting exceeds 64 levels.");
            var output = new List<ActorStmt>();
            foreach (var stmt in body)
            {
                Expr Value(Expr expr) => Expression(expr, scope, output, stmt);
                List<Expr> Args(IReadOnlyList<Expr> args) => Sequence(args, scope, output, stmt);
                void Add(ActorStmt result) => output.Add(At(result, stmt));
                string Bind(string name, string? type)
                {
                    // The kernel treats an assignment to a state name as a durable write, even for `let`.
                    var target = scope.Message is null || IsActorField(name) || scope.Types.ContainsKey(name)
                        ? parser.FreshActorName(name) : name;
                    scope.Bindings[name] = new IdentExpr(target);
                    scope.Types[name] = type;
                    return target;
                }

                switch (stmt)
                {
                    case ActorDo call:
                        if (!actions.TryGetValue(call.Name, out var action))
                            throw Error(call, $"Unknown action '{call.Name}'.");
                        CheckArguments(call, $"Action '{call.Name}'", action.Parameters, call.Args, scope);
                        // Evaluate each argument once in the caller before any state writes in the action.
                        var callee = new Scope(null, [], [], []);
                        foreach (var (p, arg) in action.Parameters.Zip(call.Args))
                        {
                            var local = parser.FreshActorName(p.Name);
                            Add(new AssignStmt(local, Value(arg)));
                            callee.Bindings[p.Name] = new IdentExpr(local);
                            callee.Types[p.Name] = p.TypeName;
                        }
                        Expand(action, callee, output, depth + 1);
                        break;
                    case ActorMatch match:
                        LowerMatch(match, scope, output, depth);
                        break;
                    case ActorLet let when let.Value is CallExpr c && Decision(c, scope) is { } decision:
                        var arguments = Sequence(c.Args, scope, output, stmt, decision.Params.Count);
                        Add(new LetDecideStmt(Bind(let.Name, decision.ReturnType), c.FuncName, arguments));
                        break;
                    case ActorLet let:
                        var value = Value(let.Value);
                        Add(new AssignStmt(Bind(let.Name, TypeOf(let.Value, scope)), value));
                        break;
                    case AssignStmt a:
                        var target = a.TargetField;
                        var targetType = scope.Types.GetValueOrDefault(target) ?? actor.StateFields.FirstOrDefault(f => f.Name == target)?.TypeName;
                        if (spec.Enums.FirstOrDefault(e => e.Name == targetType) is { } domain &&
                            (a.SetAdd || !IsEnumValue(a.Value, domain, scope)))
                            throw Error(a, $"Assignment to '{target}' requires a value of '{domain.Name}'.");
                        var assigned = Value(a.Value);
                        if (scope.Bindings.TryGetValue(target, out var binding))
                        {
                            if (binding is not IdentExpr id) throw Error(a, $"Cannot assign to message binding '{target}'.");
                            target = id.Name;
                        }
                        else if (!actor.StateFields.Any(f => f.Name == target)) target = Bind(target, TypeOf(a.Value, scope));
                        Add(a with { TargetField = target, Value = assigned });
                        break;
                    case LetJudgeStmt j:
                        var evidence = Args(j.Args);
                        Add(j with { Args = evidence, VarName = Bind(j.VarName, $"Judgment<{j.JudgeName}>") });
                        break;
                    case LetExternStmt e:
                        var extArgs = Args(e.Args);
                        var returnType = spec.ExternFunctions.FirstOrDefault(f => f.Name == e.ExternName)?.ReturnType;
                        Add(e with { Args = extArgs, VarName = Bind(e.VarName, returnType) });
                        break;
                    case LetCallStmt t:
                        var toolArgs = Args(t.Args);
                        var op = spec.Tools.FirstOrDefault(d => d.Name == t.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == t.OpName);
                        Add(t with { Args = toolArgs, VarName = t.VarName is null ? null : Bind(t.VarName, op?.ReturnType) });
                        break;
                    case IfStmt i:
                        Add(new IfStmt(Value(i.Condition), Block(i.ThenBranch, scope.Branch(), depth + 1),
                            Block(i.ElseBranch, scope.Branch(), depth + 1)));
                        break;
                    case RequireStmt r: Add(r with { Condition = Value(r.Condition) }); break;
                    case StashUntilStmt s: Add(s with { Condition = Value(s.Condition) }); break;
                    case EmitStmt e:
                        var fields = spec.Messages.FirstOrDefault(m => m.Name == e.MsgType)?.Fields.Count;
                        Add(e with { Args = Sequence(e.Args, scope, output, stmt, fields) });
                        break;
                    case AppendMemoryStmt a: Add(a with { EntryExpr = Value(a.EntryExpr) }); break;
                    case CurateMemoryStmt c: Add(c with { EntryExpr = Value(c.EntryExpr) }); break;
                    case AssignRoleTaskStmt task:
                        if (task.PayloadHashExpr is CallExpr hash && parser._actorOperations.TryGetValue(hash, out var operation))
                            CheckOperation(hash, operation, scope);
                        // Canonicalize a single named role for consumers that inspect approval sets.
                        var roles = task.RolesExpr;
                        if (roles is IdentExpr role && spec.Roles.Any(r => r.Name == role.Name)
                            && !scope.Types.ContainsKey(role.Name) && !IsActorField(role.Name))
                            roles = At(new SetLiteralExpr([role]), role);
                        var inputs = new List<Expr>(task.Args) { roles };
                        if (task.PayloadHashExpr is not null) inputs.Add(task.PayloadHashExpr);
                        var lowered = Args(inputs);
                        Add(task with
                        {
                            Args = lowered[..task.Args.Count],
                            RolesExpr = lowered[task.Args.Count],
                            PayloadHashExpr = task.PayloadHashExpr is null ? null : lowered[^1]
                        });
                        break;
                    default: Add(stmt with { }); break;
                }
            }
            return output;
        }

        private void Expand(ActorAction action, Scope scope, List<ActorStmt> output, int depth = 1)
        {
            if (!_active.Add(action.Name)) throw Error(action, $"Recursive action '{action.Name}'.");
            output.AddRange(Block(action.Body, scope, depth));
            _active.Remove(action.Name);
            _expanded.Add(action.Name);
        }

        private void LowerMatch(ActorMatch match, Scope scope, List<ActorStmt> output, int depth)
        {
            var type = TypeOf(match.Value, scope);
            var domain = spec.Enums.FirstOrDefault(e => e.Name == type)
                ?? throw Error(match, "Expected an enum-valued expression in match.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var arm in match.Arms)
            {
                if (!domain.Values.Contains(arm.Label)) throw Error(arm, $"Unknown '{domain.Name}' case '{arm.Label}'.");
                if (!seen.Add(arm.Label)) throw Error(arm, $"Duplicate match case '{arm.Label}'.");
            }
            if (match.Arms.Count == 0 || domain.Values.Count != seen.Count)
                throw Error(match, $"Non-exhaustive match on '{type}'. Missing: {string.Join(", ", domain.Values.Except(seen))}.");

            var subject = Expression(match.Value, scope, output, match);
            // A malformed runtime value must not silently skip every arm and commit the rest of the turn.
            var branch = new List<ActorStmt> { At(new RequireStmt(new LiteralExpr(false)), match) };
            foreach (var arm in match.Arms.AsEnumerable().Reverse())
            {
                var condition = At(new BinaryExpr("==", subject, new LiteralExpr(arm.Label)), arm);
                branch = [At(new IfStmt(condition, Block(arm.Body, scope.Branch(), depth + 1), branch), arm)];
            }
            output.AddRange(branch);
        }

        private bool IsEnumValue(Expr value, EnumDecl domain, Scope scope) =>
            value is LiteralExpr || value is IdentExpr id && !scope.Types.ContainsKey(id.Name) && !IsActorField(id.Name)
                ? IsEnumLabel(value, domain)
                : TypeOf(value, scope) == domain.Name;

        private DecisionDecl? Decision(CallExpr call, Scope scope)
        {
            var decision = spec.Decisions.FirstOrDefault(d => d.Name == call.FuncName);
            if (decision is null)
            {
                ValidateBuiltin(call);
                return null;
            }
            if (call.Args.Count < decision.Params.Count)
                throw Error(call, $"Decision '{decision.Name}' expects {decision.Params.Count} argument(s), got {call.Args.Count}.");
            foreach (var (param, arg) in decision.Params.Zip(call.Args))
                if (spec.Enums.FirstOrDefault(e => e.Name == param.TypeName) is { } domain && !IsEnumValue(arg, domain, scope))
                    throw Error(call, $"Decision '{decision.Name}' argument '{param.Name}' requires a value of '{domain.Name}'.");
            return decision;
        }

        private Expr Expression(Expr expr, Scope scope, List<ActorStmt> output, object site)
        {
            Expr Visit(Expr e) => Expression(e, scope, output, site);
            switch (expr)
            {
                case IdentExpr id when scope.Bindings.TryGetValue(id.Name, out var binding):
                    return At(binding with { }, id);
                case IdentExpr id when scope.Message is null && !IsActorField(id.Name):
                    // Actions cannot close over a caller's message or locals. A symbolic constant
                    // must stay a constant even if the caller has a local with the same name.
                    if (spec.Enums.Any(e => e.Values.Contains(id.Name)) || spec.Roles.Any(r => r.Name == id.Name))
                        return At(new LiteralExpr(id.Name), id);
                    throw Error(id, $"Unbound name '{id.Name}' in action. Pass it as a parameter.");
                case CallExpr call:
                    var decision = Decision(call, scope);
                    var args = Sequence(call.Args, scope, output, site, decision?.Params.Count);
                    if (decision is null) return At(call with { Args = args }, expr);
                    var temp = parser.FreshActorName("decision");
                    output.Add(At(new LetDecideStmt(temp, call.FuncName, args), call));
                    return At(new IdentExpr(temp), call);
                case MemberExpr m: return At(m with { Target = Visit(m.Target) }, m);
                case UnaryExpr u: return At(u with { Operand = Visit(u.Operand) }, u);
                case SetLiteralExpr s: return At(s with { Elements = Sequence(s.Elements, scope, output, site) }, s);
                case BinaryExpr { Op: "&&" or "||" or "implies" } b:
                    var left = Visit(b.Left);
                    var guarded = new List<ActorStmt>();
                    var right = Expression(b.Right, scope, guarded, site);
                    if (guarded.Count == 0) return At(b with { Left = left, Right = right }, b);
                    // A decision may fail or suspend the kernel. Do not even enter it on a skipped RHS.
                    var name = parser.FreshActorName("condition");
                    var result = new IdentExpr(name);
                    static Expr Bool(Expr e) => new UnaryExpr("!", new UnaryExpr("!", e));
                    output.Add(At(new AssignStmt(name, b.Op == "implies" ? new UnaryExpr("!", left) : Bool(left)), site));
                    guarded.Add(At(new AssignStmt(name, Bool(right)), site));
                    output.Add(At(new IfStmt(b.Op == "&&" ? result : new UnaryExpr("!", result), guarded, []), site));
                    return At(result, site);
                case BinaryExpr b:
                    var pair = Sequence([b.Left, b.Right], scope, output, site);
                    return At(b with { Left = pair[0], Right = pair[1] }, b);
                default: return expr;
            }
        }

        private List<Expr> Sequence(IReadOnlyList<Expr> inputs, Scope scope, List<ActorStmt> output, object site,
            int? arity = null)
        {
            var values = new List<Expr>(inputs.Count);
            int evaluated = 0;
            foreach (var input in inputs)
            {
                // The kernel ignores surplus decision/message arguments. Keep them for diagnostics
                // without hoisting effects from a position the kernel never evaluates.
                if (values.Count >= arity)
                {
                    AorgSyntax.Walk(input, e => { if (e is CallExpr call) Decision(call, scope); });
                    values.Add(input);
                    continue;
                }
                int start = output.Count;
                var value = Expression(input, scope, output, site);
                // Before a later decision runs, evaluate earlier computations that might fail
                // (e.g. checked arithmetic). Identifiers and literals need no evaluation step.
                if (output.Count != start)
                {
                    for (; evaluated < values.Count; evaluated++)
                    {
                        var previous = values[evaluated];
                        if (previous is IdentExpr or LiteralExpr) continue;
                        var local = parser.FreshActorName("arg");
                        output.Insert(start++, At(new AssignStmt(local, previous), site));
                        values[evaluated] = new IdentExpr(local);
                    }
                }
                values.Add(value);
            }
            return values;
        }

        private void CheckOperation(CallExpr hash, string operation, Scope scope)
        {
            int dot = operation.LastIndexOf('.');
            var tool = spec.Tools.FirstOrDefault(t => t.Name == operation[..dot]);
            var ops = tool?.OpDecls.Where(o => o.Name == operation[(dot + 1)..]).ToList();
            if (tool?.Effect != EffectKind.ExternalIrreversible || ops is not [var op])
                throw Error(hash, $"'{operation}' must name a unique irreversible operation.");
            if (op.Params.Select(p => p.Name).Distinct().Count() != op.Params.Count)
                throw Error(hash, $"'{operation}' requires unique parameter names.");
            if (op.Params.Any(p => p.TypeName is not ("Id" or "Str" or "Hash" or "Int" or "Bool")))
                throw Error(hash, $"'{operation}' supports only Id, Str, Hash, Int and Bool arguments.");
            CheckArguments(hash, $"Operation '{operation}'", op.Params, hash.Args.Skip(1).ToList(), scope);
        }

        private void CheckArguments(object site, string subject, IReadOnlyList<FieldDecl> parameters, IReadOnlyList<Expr> args, Scope scope)
        {
            if (parameters.Count != args.Count)
                throw Error(site, $"{subject} expects {parameters.Count} argument(s), got {args.Count}.");
            foreach (var (p, arg) in parameters.Zip(args))
            {
                var actual = TypeOf(arg, scope);
                var expected = p.TypeName;
                if (actual == expected || (actual == "Int" && expected == "Float")
                    || (arg is LiteralExpr { Value: string } && expected is "Id" or "Hash")
                    || (arg is SetLiteralExpr { Elements.Count: 0 } && expected.StartsWith("Set<", StringComparison.Ordinal)))
                    continue;
                throw Error(site, $"{subject} argument '{p.Name}' expects {expected}, got {actual ?? $"unknown type for '{AorgSyntax.Print(arg)}'"}.");
            }
        }

        private string? TypeOf(Expr expr, Scope scope)
        {
            string? Type(Expr e) => TypeOf(e, scope);
            string? MemberType(MemberExpr member)
            {
                var receiver = Type(member.Target);
                if (receiver is null) return null;
                if (OrgFile.IsFileType(receiver) && OrgFile.MemberNames.Contains(member.Member))
                    return member.Member == "size_bytes" ? "Int" : "Str";
                return spec.Messages.FirstOrDefault(msg => msg.Name == receiver)?.Fields
                    .FirstOrDefault(f => f.Name == member.Member)?.TypeName;
            }
            string? Numeric(Expr a, Expr b) => (Type(a), Type(b)) switch
            {
                ("Int", "Int") => "Int",
                ("Int" or "Float", "Int" or "Float") => "Float",
                _ => null
            };
            return expr switch
            {
                IdentExpr i when scope.Types.TryGetValue(i.Name, out var type) => type,
                IdentExpr i when actor.KeyBy?.Name == i.Name => actor.KeyBy.TypeName,
                IdentExpr i => actor.StateFields.FirstOrDefault(f => f.Name == i.Name)?.TypeName
                    ?? spec.Enums.FirstOrDefault(e => e.Values.Contains(i.Name))?.Name
                    ?? (spec.Roles.Any(r => r.Name == i.Name) ? "Str" : null),
                MemberExpr { Target: IdentExpr id } m when id.Name == scope.Message => scope.Fields.GetValueOrDefault(m.Member),
                MemberExpr m => MemberType(m),
                SetLiteralExpr { Elements: [var first, ..] items } when Type(first) is { } itemType &&
                    items.Skip(1).All(el => Type(el) == itemType) => $"Set<{itemType}>",
                UnaryExpr { Op: "!" } => "Bool",
                UnaryExpr u => Type(u.Operand),
                BinaryExpr { Op: "+" or "-" } b => Numeric(b.Left, b.Right),
                BinaryExpr => "Bool",
                TunableExpr => "Float",
                CallExpr c => spec.Decisions.FirstOrDefault(d => d.Name == c.FuncName)?.ReturnType ?? c.FuncName switch
                {
                    "effect_hash" => "Hash",
                    "is_empty" or "non_empty" or "not_empty" => "Bool",
                    "len" or "size" or "count" => "Int",
                    "abs" when c.Args.Count == 1 => Type(c.Args[0]),
                    "min" or "max" when c.Args.Count == 2 => Numeric(c.Args[0], c.Args[1]),
                    _ => null
                },
                _ => ActorLiteralType(expr)
            };
        }
    }
}
