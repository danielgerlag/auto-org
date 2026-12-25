namespace AutoOrg.Core;

/// <summary>
/// The fragment of `.aorg` that the differential soundness fuzzer for the induction prover
/// (tests/AutoOrg.Tests/Fuzz/InductionFuzzer.cs) exercises, as an allow-list mirroring its generator: keyed or
/// singleton actors (optionally reentrant), optional agents as senders, enums, any number of `verify` blocks and
/// domains (including multi-domain assume/guarantee contracts and inferred actor-to-actor sender contracts), message
/// handlers with non-overlapping explicit senders (world senders, roles, actors, or agents) plus `timer` and
/// `reminder` handlers, state of type Int/Float/Double/Bool/Str/Hash/Set&lt;Str&gt;/Set&lt;Role&gt; or an enum,
/// scalar or enum message fields (including Double/Decimal/Int64/Hash), first/unique/utility/collect/protocol
/// decisions, and only these statements: `require`, assignment (and `+=`), `if`, decision calls, `judge`, `extern`, `call`,
/// `emit`, `stash_until`, `assign`, `timer`, `cancel timer`, `reminder`, `cancel reminder`,
/// `append`, `curate` and `escalate`.
/// <para>
/// Membership is decided per obligation over its <see cref="Cone">cone of influence</see>: the actors whose encoding
/// the proof reads (the obligation's own actors, then, transitively, every actor that emits a message one of them
/// handles, since sender contracts, domain guarantees and emit type checks come from those producers), the messages
/// they handle or emit, and the decisions and externs they reach. Constructs outside the cone cannot change the proof.
/// </para>
/// <para>
/// Proof certificates only let an unbounded (induction) proof count toward `strict_formal` when its cone lies in
/// this fragment. This is a structural coverage check, not evidence that a particular program was fuzzed. Widen the
/// generator and exercise proved claims on the runtime kernel before widening this list. Outbox-only statements are
/// covered for actor-state preservation, not the behavior of downstream services.
/// </para>
/// </summary>
public static class InductionFragment
{
    private static readonly HashSet<string> StateTypes = new(StringComparer.Ordinal) { "Int", "Float", "Double", "Bool", "Str", "Hash", "Set<Str>", "Set<Role>" };
    private static readonly HashSet<string> MessageFieldTypes = new(StringComparer.Ordinal) { "Id", "Int", "Float", "Double", "Decimal", "Int64", "Bool", "Str", "Hash" };
    private static readonly HashSet<string> HitPolicies = new(StringComparer.Ordinal) { "first", "unique", "utility", "collect", "protocol" };

    /// <summary>Why some obligation of <paramref name="spec"/> may lie outside the fragment: the reasons over every actor's cone.</summary>
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec) => OutsideReasons(spec, spec.Actors.Select(a => a.Name));

    /// <summary>Why an obligation whose proof starts from <paramref name="rootActors"/> lies outside the fragment (empty when inside).</summary>
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec, IEnumerable<string> rootActors)
    {
        var reasons = new List<string>();
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            reasons.Add("conservation claims");
        if (spec.Actors.Count == 0)
            reasons.Add("0 actors (the fuzzer covers specs with at least one actor)");

        var cone = Cone(spec, rootActors);
        var actors = spec.Actors.Where(a => cone.Contains(a.Name)).ToList();
        var enums = spec.Enums.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var decisions = ReachedDecisions(spec, actors);

        if (spec.Verifications.Any(v => v.EffectList.Any(e => cone.Contains(e.ActorName))))
            reasons.Add("irreversible effect contracts");
        var externs = actors.SelectMany(a => a.Handlers).SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body))
            .OfType<LetExternStmt>().Select(e => e.ExternName).ToHashSet(StringComparer.Ordinal);
        var expressions = actors.SelectMany(AorgSyntax.ActorExpressions)
            .Concat(decisions.SelectMany(AorgSyntax.DecisionExpressions))
            .Concat(spec.ExternFunctions.Where(f => externs.Contains(f.Name) && f.Ensures is not null).Select(f => f.Ensures!));
        if (expressions.Any(e => CallsFunction(e, "effect_hash")))
            reasons.Add("effect_hash");
        foreach (var d in decisions.Where(d => !HitPolicies.Contains(d.HitPolicy)))
            reasons.Add($"decision {d.Name} uses `{d.HitPolicy}`");

        var messages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var actor in actors)
        {
            messages.UnionWith(actor.Handlers.Where(h => h.HandlerKind == "message").Select(h => h.MsgType));
            messages.UnionWith(actor.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<EmitStmt>().Select(e => e.MsgType));
        }
        foreach (var m in spec.Messages.Where(m => messages.Contains(m.Name)))
            foreach (var f in m.Fields.Where(f => !MessageFieldTypes.Contains(f.TypeName) && !enums.Contains(f.TypeName)))
                reasons.Add($"message field {m.Name}.{f.Name} has type {f.TypeName}");

        foreach (var actor in actors)
        {
            if (actor.KeyBy is { TypeName: not ("Id" or "Str") } key &&
                actor.Handlers.Any(h => h.HandlerKind == "role_task_timeout" || spec.RoleTaskDecls.Any(t => t.Name == h.MsgType)))
                reasons.Add($"actor {actor.Name} has a {key.TypeName} key in role-task deliveries");
            foreach (var f in actor.StateFields.Where(f => !StateTypes.Contains(f.TypeName) && !enums.Contains(f.TypeName)))
                reasons.Add($"state field {actor.Name}.{f.Name} has type {f.TypeName}");
            foreach (var group in actor.Handlers.Where(h => h.HandlerKind == "message").GroupBy(h => h.MsgType))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var src in group.SelectMany(h => h.AllowedSources))
                    if (!seen.Add(src))
                        reasons.Add($"actor {actor.Name} has overlapping handlers for {group.Key} from {src}");
            }
            foreach (var h in actor.Handlers)
            {
                if (h.HandlerKind is not ("message" or "timer" or "reminder"))
                    reasons.Add($"actor {actor.Name} has a `{h.HandlerKind}` handler");
                if (h.HandlerKind == "message" && (h.AllowedSources.Count == 0 || h.AllowedSources.Contains("*")))
                    reasons.Add($"{actor.Name}.on {h.MsgType} accepts messages from {string.Join("|", h.AllowedSources)} (wildcard/empty sources are not fuzzed)");
                foreach (var stmt in UnsupportedStatements(h.Body))
                    reasons.Add($"{actor.Name}.on {h.MsgType} uses {stmt}");
            }
        }
        return reasons.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The actors whose encoding a proof starting from <paramref name="rootActors"/> reads: the roots and, transitively,
    /// every actor that emits a message type some actor in the cone handles.
    /// </summary>
    public static IReadOnlySet<string> Cone(OrgSpec spec, IEnumerable<string> rootActors)
    {
        var byName = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var emitters = spec.Actors
            .SelectMany(a => a.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<EmitStmt>().Select(e => (e.MsgType, a.Name)))
            .ToLookup(x => x.MsgType, x => x.Name, StringComparer.Ordinal);
        var cone = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var root in rootActors)
            if (byName.ContainsKey(root) && cone.Add(root)) queue.Enqueue(root);
        while (queue.Count > 0)
            foreach (var h in byName[queue.Dequeue()].Handlers.Where(h => h.HandlerKind == "message"))
                foreach (var producer in emitters[h.MsgType])
                    if (cone.Add(producer)) queue.Enqueue(producer);
        return cone;
    }

    /// <summary>
    /// The actors an unbounded obligation's proof starts from: the target actor of an invariant, the member actors of
    /// the domain that emit a guaranteed message, or every actor that emits an assumed message. Null when the subject
    /// does not name a declaration of <paramref name="spec"/>.
    /// </summary>
    public static IReadOnlyList<string>? Roots(OrgSpec spec, string kind, string verify, string name)
    {
        switch (kind)
        {
            case "invariant" or "inductive_invariant":
                var invariant = spec.Verifications.Where(v => v.Name == verify).SelectMany(v => v.Invariants).FirstOrDefault(i => i.Name == name);
                return invariant is null || invariant.TargetCollection == "__global__" ? null : [invariant.TargetCollection];
            case "guarantee":
                foreach (var d in spec.Domains)
                    if (d.ContractList.FirstOrDefault(c => c.Kind == DomainContract.GuaranteeKind && $"{d.Name}.{c.Name}" == name) is { } g)
                    {
                        var members = d.Actors.Concat(d.Agents).ToHashSet(StringComparer.Ordinal);
                        return Emitters(spec, g.MsgType).Where(members.Contains).ToList();
                    }
                return null;
            case "assumption":
                foreach (var d in spec.Domains)
                {
                    if (d.ContractList.FirstOrDefault(c => c.Kind == DomainContract.AssumeKind && $"{d.Name}.{c.Name}" == name) is { } a)
                        return Emitters(spec, a.MsgType);
                    foreach (var tag in d.Assumes.Where(t => $"{d.Name}.{t}" == name))
                        if (spec.Domains.Where(p => p.Name != d.Name).SelectMany(p => p.ContractList)
                                .FirstOrDefault(c => c.Kind == DomainContract.GuaranteeKind && c.Name == tag) is { } peer)
                            return Emitters(spec, peer.MsgType);
                }
                return null;
            default:
                return null;
        }
    }

    private static List<string> Emitters(OrgSpec spec, string msgType) => spec.Actors
        .Where(a => a.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<EmitStmt>().Any(e => e.MsgType == msgType))
        .Select(a => a.Name).ToList();

    private static List<DecisionDecl> ReachedDecisions(OrgSpec spec, IEnumerable<ActorDecl> actors)
    {
        var byName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(actors.SelectMany(a => a.Handlers).SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body))
            .OfType<LetDecideStmt>().Select(d => d.DecisionName));
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!byName.TryGetValue(name, out var d) || !reached.Add(name)) continue;
            if (d.Protocol?.ApproversDecisionName is { } inner) queue.Enqueue(inner);
        }
        return spec.Decisions.Where(d => reached.Contains(d.Name)).ToList();
    }

    private static bool CallsFunction(Expr expression, string name)
    {
        bool found = false;
        AorgSyntax.Walk(expression, e => found |= e is CallExpr call && call.FuncName == name);
        return found;
    }

    private static IEnumerable<string> UnsupportedStatements(IReadOnlyList<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt or AssignStmt or LetDecideStmt or LetJudgeStmt or LetExternStmt or LetCallStmt
                    or EmitStmt or StashUntilStmt or AssignRoleTaskStmt or AppendMemoryStmt or CurateMemoryStmt or EscalateStmt
                    or ScheduleTimerStmt or CancelTimerStmt or ScheduleReminderStmt or CancelReminderStmt:
                    break;
                case IfStmt i:
                    foreach (var inner in UnsupportedStatements(i.ThenBranch).Concat(UnsupportedStatements(i.ElseBranch)))
                        yield return inner;
                    break;
                default:
                    yield return $"`{s.GetType().Name.Replace("Stmt", "", StringComparison.Ordinal)}` statements";
                    break;
            }
        }
    }
}
