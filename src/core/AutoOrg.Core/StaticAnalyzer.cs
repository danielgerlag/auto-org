namespace AutoOrg.Core;

public sealed record StaticDiagnostic(string Severity, string Code, string Message)
{
    public SourceSpan? Location { get; init; }
}

public static class StaticAnalyzer
{
    public static IReadOnlyList<StaticDiagnostic> Analyze(OrgSpec spec)
    {
        var diags = new List<StaticDiagnostic>();
        var tools = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var skills = spec.SkillDecls.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var memories = spec.Memories.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var groups = spec.MemoryGroups.ToDictionary(g => g.Name, StringComparer.Ordinal);

        // 1. Policy checks: deny agent(*) -> tool(T) and warn on direct irreversible tools on agents
        var deniedAgentTools = spec.Policies
            .SelectMany(p => p.Rules.OfType<DenyAgentToolRule>())
            .Select(r => r.ToolName)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var agent in spec.Agents)
        {
            foreach (var skName in agent.SkillNames)
            {
                if (!skills.ContainsKey(skName))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG015",
                        $"Agent '{agent.Name}' references undeclared skill '{skName}'."));
            }

            foreach (var tb in agent.Tools)
            {
                if (!tools.ContainsKey(tb.ToolName))
                {
                    diags.Add(new StaticDiagnostic("ERROR", "AORG016",
                        $"Agent '{agent.Name}' binds undeclared tool '{tb.ToolName}'."));
                }
                else if (deniedAgentTools.Contains(tb.ToolName))
                {
                    diags.Add(new StaticDiagnostic("ERROR", "AORG001",
                        $"Agent '{agent.Name}' binds tool '{tb.ToolName}', violating organizational policy 'deny agent(*) -> tool({tb.ToolName})'."));
                }
                else if (tools.TryGetValue(tb.ToolName, out var tdecl) && tdecl.Effect == EffectKind.ExternalIrreversible)
                {
                    diags.Add(new StaticDiagnostic("WARNING", "AORG002",
                        $"Agent '{agent.Name}' binds irreversible tool '{tb.ToolName}' directly; interpose a deterministic actor gate."));
                }
            }
        }

        foreach (var sk in spec.SkillDecls)
        {
            if (string.IsNullOrWhiteSpace(sk.ResolvedContent)) continue;
            var lower = sk.ResolvedContent.ToLowerInvariant();
            string[] riskyPatterns = ["ignore previous instructions", "ignore all prior instructions", "exfiltrate", "| sh", "| bash"];
            foreach (var pat in riskyPatterns)
            {
                if (lower.Contains(pat, StringComparison.Ordinal))
                {
                    diags.Add(new StaticDiagnostic("WARNING", "AORG017",
                        $"Skill '{sk.Name}' ({sk.SourcePath}) contains suspicious instruction pattern '{pat}'. Review before sealing OrgBundle."));
                    break;
                }
            }
        }

        // 2. Information-Flow Taint Check: Transitive closure across untrusted agent emits and shared writable memories
        AnalyzeInformationFlowTaint(spec, tools, memories, groups, diags);

        var roleNames = spec.Roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var roleTaskNames = spec.RoleTaskDecls.Select(rt => rt.Name).ToHashSet(StringComparer.Ordinal);
        ValidateActorStatements(spec, tools, memories, groups, roleNames, roleTaskNames, diags);

        // 4. Decision Table Completeness & Unique Overlap Verification (including `tunable` bounds!)
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        foreach (var dec in spec.Decisions)
        {
            if (dec.HitPolicy is "unique" or "first")
                VerifyDecisionTable(dec, enums, diags);
        }

        var declaredTunables = OrgBindingsLoader.ExtractTunableBounds(spec);
        foreach (var role in spec.Roles)
        {
            if (role.TimeoutAction == "escalate")
            {
                if (string.IsNullOrWhiteSpace(role.EscalateTarget) || !roleNames.Contains(role.EscalateTarget))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG032",
                        $"Role '{role.Name}' timeout escalate references undeclared role '{role.EscalateTarget}'."));
            }
            else if (role.TimeoutAction != "expire")
            {
                diags.Add(new StaticDiagnostic("ERROR", "AORG032",
                    $"Role '{role.Name}' has invalid timeout action '{role.TimeoutAction}' (expected 'expire' or 'escalate(Role)')."));
            }
        }
        foreach (var ag in spec.Agents)
        {
            foreach (var em in ag.Emits.Where(e => roleTaskNames.Contains(e.MsgType)))
                diags.Add(new StaticDiagnostic("ERROR", "AORG033",
                    $"Agent '{ag.Name}' cannot emit task '{em.MsgType}'; task responses are reserved for role principals."));
        }
        // 6. Bounded `learn` loop anti-wireheading & tunable checks (`AORG018`-`AORG020`)
        foreach (var learn in spec.LearnLoops)
        {
            if (learn.Targets.Count == 0)
                diags.Add(new StaticDiagnostic("ERROR", "AORG018",
                    $"Learn loop '{learn.Name}' must declare at least one tunable target."));

            foreach (var t in learn.Targets)
            {
                if (!declaredTunables.ContainsKey(t))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG018",
                        $"Learn loop '{learn.Name}' target '{t}' is not a declared tunable(default, min..max) in '{spec.Name}'."));
            }

            if (!learn.EvaluatorIsFrozen || string.IsNullOrWhiteSpace(learn.FrozenEvaluatorPath) || memories.ContainsKey(learn.FrozenEvaluatorPath))
                diags.Add(new StaticDiagnostic("ERROR", "AORG019",
                    $"Learn loop '{learn.Name}' evaluator must use frozen(\"path\") and cannot reference writable org memory (anti-wireheading)."));

            if (double.IsNaN(learn.StepSize) || learn.StepSize <= 0)
                diags.Add(new StaticDiagnostic("ERROR", "AORG020",
                    $"Learn loop '{learn.Name}' step_size must be > 0 (got {learn.StepSize})."));

            if (!string.IsNullOrWhiteSpace(learn.RequireApprovalRole) && !roleNames.Contains(learn.RequireApprovalRole))
                diags.Add(new StaticDiagnostic("ERROR", "AORG020",
                    $"Learn loop '{learn.Name}' references undeclared approval role '{learn.RequireApprovalRole}'."));
        }

        // 7. Phase 3 Budget static rules (AORG022)
        foreach (var b in spec.Budgets)
        {
            bool hasPositiveCap = (b.MaxUsdPerCorrelation is > 0)
                                  || (b.MaxTokensPerCorrelation is > 0)
                                  || (b.MaxLatencyMs is > 0);
            if (!hasPositiveCap)
                diags.Add(new StaticDiagnostic("ERROR", "AORG022",
                    $"Budget '{b.Name}' must declare at least one positive cap (max_usd_per_correlation, max_tokens_per_correlation, or max_latency_ms)."));
            if (b.MaxUsdPerCorrelation is double u && (double.IsNaN(u) || double.IsInfinity(u) || u <= 0))
                diags.Add(new StaticDiagnostic("ERROR", "AORG022", $"Budget '{b.Name}' max_usd_per_correlation must be > 0 (got {u})."));
            if (b.MaxTokensPerCorrelation is int tk && tk <= 0)
                diags.Add(new StaticDiagnostic("ERROR", "AORG022", $"Budget '{b.Name}' max_tokens_per_correlation must be > 0 (got {tk})."));
            if (b.MaxLatencyMs is int lm && lm <= 0)
                diags.Add(new StaticDiagnostic("ERROR", "AORG022", $"Budget '{b.Name}' max_latency_ms must be > 0 (got {lm})."));
            if (string.Equals(b.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(b.EscalateRole) || !roleNames.Contains(b.EscalateRole))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG022",
                        $"Budget '{b.Name}' on_exceeded escalate references undeclared role '{b.EscalateRole}'."));
            }
            else if (!string.Equals(b.OnExceededAction, "halt", StringComparison.OrdinalIgnoreCase))
            {
                diags.Add(new StaticDiagnostic("ERROR", "AORG022",
                    $"Budget '{b.Name}' on_exceeded action '{b.OnExceededAction}' is invalid (expected 'halt' or 'escalate(Role)')."));
            }
        }

        // 8. Phase 3 Multi-Domain Assume-Guarantee & Boundary static rules (AORG023, AORG024)
        if (spec.Domains.Count > 0)
        {
            var msgNames = spec.Messages.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            var memMap = spec.Memories.ToDictionary(m => m.Name, StringComparer.Ordinal);
            var actorNames = spec.Actors.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            var agentNames = spec.Agents.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);

            // AORG023: domain membership (which domain vouches for a sender's emits) is by name, so it must be unambiguous.
            foreach (var name in actorNames.Intersect(agentNames, StringComparer.Ordinal))
                diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                    $"'{name}' is declared as both an actor and an agent; domain membership and message senders would be ambiguous."));

            foreach (var d in spec.Domains)
            {
                foreach (var a in d.Actors.Where(a => !actorNames.Contains(a) && agentNames.Contains(a)))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                        $"Domain '{d.Name}' lists agent '{a}' under `actors:`; list it under `agents:`."));
                foreach (var a in d.Agents.Where(a => !agentNames.Contains(a) && actorNames.Contains(a)))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                        $"Domain '{d.Name}' lists actor '{a}' under `agents:`; list it under `actors:`."));

                // AORG023: every `assume` must be discharged by a peer domain's `guarantee` (never self-discharged)
                var peerGuarantees = spec.Domains.Where(p => p.Name != d.Name).SelectMany(p => p.Guarantees).ToHashSet(StringComparer.Ordinal);
                foreach (var assump in d.Assumes)
                {
                    if (!peerGuarantees.Contains(assump))
                        diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                            $"Domain '{d.Name}' assumes '{assump}', which is not guaranteed by any peer domain."));
                }

                // AORG023: predicate contracts must name a declared message on the right side of the domain interface.
                // (Semantic discharge — guarantee proofs and assumption entailment — is done by `aorg prove`.)
                foreach (var c in d.ContractList)
                {
                    if (!msgNames.Contains(c.MsgType)) continue; // Reported by ProofReferenceBinder.
                    if (c.Kind == DomainContract.GuaranteeKind && !d.ExportsMsgs.Contains(c.MsgType))
                        diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                            $"Domain '{d.Name}' guarantees '{c.Name}' over '{c.MsgType}', which it does not export."));
                    else if (c.Kind == DomainContract.AssumeKind && !d.ImportsMsgs.Contains(c.MsgType))
                        diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                            $"Domain '{d.Name}' assumes '{c.Name}' over '{c.MsgType}', which it does not import."));
                    else if (c.Kind == DomainContract.AssumeKind && !spec.Domains.Any(p => p.Name != d.Name && p.ExportsMsgs.Contains(c.MsgType)
                                 && p.ContractList.Any(g => g.Kind == DomainContract.GuaranteeKind && g.MsgType == c.MsgType)))
                        diags.Add(new StaticDiagnostic("ERROR", "AORG023",
                            $"Domain '{d.Name}' assumes '{c.Name}' over '{c.MsgType}', but no peer domain exporting it declares a predicate guarantee."));
                }

                // AORG024: Restricted memory cannot be exported across domain boundaries
                foreach (var expMem in d.ExportsMemories)
                {
                    if (!memMap.TryGetValue(expMem, out var md))
                        diags.Add(new StaticDiagnostic("ERROR", "AORG024",
                            $"Domain '{d.Name}' exports undeclared memory '{expMem}'."));
                    else if (string.Equals(md.Classification, "Restricted", StringComparison.OrdinalIgnoreCase))
                        diags.Add(new StaticDiagnostic("ERROR", "AORG024",
                            $"Domain '{d.Name}' cannot export Restricted memory '{expMem}' across domain boundaries."));
                }
            }
        }

        // 9. Phase 3 State Migration static rules (AORG025)
        var actorsByName = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var mig in spec.Migrations)
        {
            if (string.IsNullOrWhiteSpace(mig.FromVersion))
                diags.Add(new StaticDiagnostic("ERROR", "AORG025", "migrate block must specify a non-empty `from \"<version>\"`."));
            foreach (var rule in mig.ActorRules)
            {
                if (!actorsByName.TryGetValue(rule.ActorName, out var actDecl))
                {
                    diags.Add(new StaticDiagnostic("ERROR", "AORG025",
                        $"migrate from \"{mig.FromVersion}\" references undeclared actor '{rule.ActorName}'."));
                    continue;
                }
                var declaredFields = actDecl.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var writtenTargets = new HashSet<string>(StringComparer.Ordinal);
                foreach (var op in rule.Ops)
                {
                    if (op.Kind is "map" or "init")
                    {
                        if (!declaredFields.Contains(op.TargetField))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG025",
                                $"migrate actor '{rule.ActorName}' {op.Kind} targets undeclared state field '{op.TargetField}'."));
                        if (!writtenTargets.Add(op.TargetField))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG025",
                                $"migrate actor '{rule.ActorName}' has duplicate migration operation for field '{op.TargetField}'."));
                    }
                    else if (op.Kind == "drop" && declaredFields.Contains(op.TargetField))
                    {
                        diags.Add(new StaticDiagnostic("ERROR", "AORG025",
                            $"migrate actor '{rule.ActorName}' drops field '{op.TargetField}' which still exists in the new actor state."));
                    }
                }
            }
        }

        // AORG026-029: Deterministic actor modifiers (stateless, reentrant) and timers / reminders
        foreach (var actor in spec.Actors)
        {
            var timerHandlers = actor.Handlers
                .Where(h => string.Equals(h.HandlerKind, "timer", StringComparison.Ordinal))
                .Select(h => h.MsgType.StartsWith("__timer__:", StringComparison.Ordinal) ? h.MsgType["__timer__:".Length..] : h.MsgType)
                .ToHashSet(StringComparer.Ordinal);
            var reminderHandlers = actor.Handlers
                .Where(h => string.Equals(h.HandlerKind, "reminder", StringComparison.Ordinal))
                .Select(h => h.MsgType.StartsWith("__reminder__:", StringComparison.Ordinal) ? h.MsgType["__reminder__:".Length..] : h.MsgType)
                .ToHashSet(StringComparer.Ordinal);

            if (actor.IsStateless)
            {
                if (actor.StateFields.Count > 0)
                    diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                        $"stateless actor '{actor.Name}' cannot declare mutable 'state' fields."));
                if (actor.KeyBy is not null)
                    diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                        $"stateless actor '{actor.Name}' cannot declare an actor key (stateless workers have no keyed entity identity)."));
                if (timerHandlers.Count > 0)
                    diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                        $"stateless actor '{actor.Name}' cannot declare 'on timer' handlers."));
                if (reminderHandlers.Count > 0)
                    diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                        $"stateless actor '{actor.Name}' cannot declare durable 'on reminder' handlers."));
            }

            foreach (var h in actor.Handlers)
            {
                bool isTickHandler = h.HandlerKind is "timer" or "reminder";
                foreach (var stmt in FlattenStmts(h.Body))
                {
                    if (actor.IsStateless && stmt is StashUntilStmt)
                        diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                            $"stateless actor '{actor.Name}' cannot use 'stash_until'."));
                    if (actor.IsStateless && stmt is ScheduleTimerStmt or CancelTimerStmt)
                        diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                            $"stateless actor '{actor.Name}' cannot schedule or cancel timers."));
                    if (actor.IsStateless && stmt is ScheduleReminderStmt or CancelReminderStmt)
                        diags.Add(new StaticDiagnostic("ERROR", "AORG026",
                            $"stateless actor '{actor.Name}' cannot schedule or cancel durable reminders."));
                    if (isTickHandler && stmt is StashUntilStmt)
                        diags.Add(new StaticDiagnostic("ERROR", "AORG029",
                            $"Actor '{actor.Name}' {h.HandlerKind} handler '{h.MsgType}' cannot use 'stash_until'."));

                    if (stmt is ScheduleTimerStmt st)
                    {
                        if (!timerHandlers.Contains(st.TimerName))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG027",
                                $"Actor '{actor.Name}' schedules unknown timer '{st.TimerName}' (missing 'on timer {st.TimerName}')."));
                        if (!DurationParser.TryParse(st.AfterDuration, out _))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG027",
                                $"Actor '{actor.Name}' timer '{st.TimerName}' has invalid 'after' duration '{st.AfterDuration}'."));
                        if (st.EveryDuration is not null && !DurationParser.TryParse(st.EveryDuration, out _))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG027",
                                $"Actor '{actor.Name}' timer '{st.TimerName}' has invalid 'every' duration '{st.EveryDuration}'."));
                    }
                    else if (stmt is CancelTimerStmt ctStmt && !timerHandlers.Contains(ctStmt.TimerName))
                    {
                        diags.Add(new StaticDiagnostic("ERROR", "AORG027",
                            $"Actor '{actor.Name}' cancels unknown timer '{ctStmt.TimerName}' (missing 'on timer {ctStmt.TimerName}')."));
                    }
                    else if (stmt is ScheduleReminderStmt sr)
                    {
                        if (!reminderHandlers.Contains(sr.ReminderName))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG028",
                                $"Actor '{actor.Name}' schedules unknown reminder '{sr.ReminderName}' (missing 'on reminder {sr.ReminderName}')."));
                        if (!DurationParser.TryParse(sr.AfterDuration, out _))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG028",
                                $"Actor '{actor.Name}' reminder '{sr.ReminderName}' has invalid 'after' duration '{sr.AfterDuration}'."));
                        if (sr.EveryDuration is not null && !DurationParser.TryParse(sr.EveryDuration, out _))
                            diags.Add(new StaticDiagnostic("ERROR", "AORG028",
                                $"Actor '{actor.Name}' reminder '{sr.ReminderName}' has invalid 'every' duration '{sr.EveryDuration}'."));
                    }
                    else if (stmt is CancelReminderStmt crStmt && !reminderHandlers.Contains(crStmt.ReminderName))
                    {
                        diags.Add(new StaticDiagnostic("ERROR", "AORG028",
                            $"Actor '{actor.Name}' cancels unknown reminder '{crStmt.ReminderName}' (missing 'on reminder {crStmt.ReminderName}')."));
                    }
                }
            }
        }

        // AORG038: `+=` inserts into a set; on any other field it would silently replace the value
        foreach (var actor in spec.Actors)
        {
            var types = actor.StateFields.ToDictionary(f => f.Name, f => f.TypeName, StringComparer.Ordinal);
            foreach (var add in actor.Handlers.SelectMany(h => FlattenStmts(h.Body)).OfType<AssignStmt>().Where(a => a.SetAdd))
                if (types.TryGetValue(add.TargetField, out var type) && !type.StartsWith("Set<", StringComparison.Ordinal))
                    diags.Add(new StaticDiagnostic("ERROR", "AORG038",
                        $"Actor '{actor.Name}' uses `+=` on '{add.TargetField}', which is {type}. `+=` only adds to a Set; write `{add.TargetField} = {add.TargetField} + ...`.")
                        { Location = AorgSourceMap.Get(add) });
        }

        // AORG037: actor invariants over the checker's built-in `escalated` view are not enforced by the live guard
        foreach (var v in spec.Verifications)
            foreach (var inv in v.Invariants)
                if (spec.Actors.FirstOrDefault(a => a.Name == inv.TargetCollection) is { } invActor && OrgStepKernel.ReadsBuiltInEscalated(inv, invActor))
                    diags.Add(new StaticDiagnostic("WARNING", "AORG037",
                        $"Invariant '{v.Name}.{inv.Name}' reads the built-in '{inv.QuantifierVar}.escalated'; it is verified but not enforced by the runtime's live invariant guard."));

        // AORG034: Validate member accesses on File-typed fields/locals
        ValidateFileMemberAccesses(spec, diags);

        diags.AddRange(ProofReferenceBinder.Analyze(spec).Select(e => e.Diagnostic));
        return diags;
    }

    private sealed record TaintNode(string AgentName, string SourceMemory, TaintNode? Parent, string? HopDescription);

    private static void AnalyzeInformationFlowTaint(
        OrgSpec spec,
        IReadOnlyDictionary<string, ToolDecl> tools,
        IReadOnlyDictionary<string, MemoryDecl> memories,
        IReadOnlyDictionary<string, MemoryGroupDecl> groups,
        List<StaticDiagnostic> diags)
    {
        var forbiddenClassifications = spec.Policies
            .SelectMany(p => p.Rules.OfType<DenyClassificationExternalRule>())
            .Select(r => r.Classification)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (forbiddenClassifications.Count == 0 || spec.Agents.Count == 0)
            return;

        var agentsByName = spec.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var readableByAgent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var writableByAgent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var readersByMemory = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var agent in spec.Agents)
        {
            var readable = new List<string>();
            var readableSeen = new HashSet<string>(StringComparer.Ordinal);
            var writable = new List<string>();
            var writableSeen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var mg in agent.MemoryGroups)
            {
                if (!groups.TryGetValue(mg.GroupName, out var group))
                    continue;

                bool canReadBinding = mg.AttenuatedPerms is null || mg.AttenuatedPerms.Contains("read");
                bool canWriteBinding = mg.AttenuatedPerms is null || mg.AttenuatedPerms.Contains("write");
                bool canAppendBinding = mg.AttenuatedPerms is null || mg.AttenuatedPerms.Contains("append");

                foreach (var (memName, modes) in group.Grants)
                {
                    if (!memories.ContainsKey(memName))
                        continue;

                    if (canReadBinding && modes.Contains("read") && readableSeen.Add(memName))
                    {
                        readable.Add(memName);
                        if (!readersByMemory.TryGetValue(memName, out var readers))
                        {
                            readers = [];
                            readersByMemory[memName] = readers;
                        }
                        readers.Add(agent.Name);
                    }

                    // Only direct canonical mutations (`write` / `append`) create an unmediated shared-memory
                    // covert channel. `propose` stages entries into quarantine and cannot be read until
                    // curated by a deterministic actor or curator.
                    bool hasCanonicalWrite =
                        (modes.Contains("write") && (canWriteBinding || canAppendBinding))
                        || (modes.Contains("append") && canAppendBinding);
                    if (hasCanonicalWrite && writableSeen.Add(memName))
                        writable.Add(memName);
                }
            }

            readableByAgent[agent.Name] = readable;
            writableByAgent[agent.Name] = writable;
        }

        foreach (var fc in forbiddenClassifications)
        {
            var tainted = new Dictionary<string, TaintNode>(StringComparer.Ordinal);
            var queue = new Queue<TaintNode>();

            // 1. Seed agents with effective `read` access to any memory of classification `fc`.
            foreach (var agent in spec.Agents)
            {
                var sourceMem = readableByAgent[agent.Name]
                    .FirstOrDefault(m => string.Equals(memories[m].Classification, fc, StringComparison.Ordinal));
                if (sourceMem is not null)
                {
                    var seed = new TaintNode(agent.Name, sourceMem, null, null);
                    tainted[agent.Name] = seed;
                    queue.Enqueue(seed);
                }
            }

            // 2. Propagate taint via BFS across untrusted agent/memory hops only.
            //    Deterministic `actor`s act as declassification/redaction gates and do NOT propagate taint.
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var currentAgent = agentsByName[current.AgentName];

                // Agent-to-agent message relay (only when the recipient's receive ACL accepts the message type)
                foreach (var emit in currentAgent.Emits)
                {
                    foreach (var target in emit.Targets)
                    {
                        if (agentsByName.TryGetValue(target, out var targetAgent)
                            && targetAgent.Receives.Contains(emit.MsgType, StringComparer.Ordinal)
                            && !tainted.ContainsKey(target))
                        {
                            var next = new TaintNode(target, current.SourceMemory, current, $"emits '{emit.MsgType}'");
                            tainted[target] = next;
                            queue.Enqueue(next);
                        }
                    }
                }

                // Shared writable memory covert channel (`write`/`append` -> `read`)
                foreach (var memName in writableByAgent[current.AgentName])
                {
                    if (!readersByMemory.TryGetValue(memName, out var readers))
                        continue;

                    foreach (var reader in readers)
                    {
                        if (!tainted.ContainsKey(reader))
                        {
                            var next = new TaintNode(reader, current.SourceMemory, current, $"via shared memory '{memName}'");
                            tainted[reader] = next;
                            queue.Enqueue(next);
                        }
                    }
                }
            }

            // 3. Report AORG003 for any tainted agent with direct external egress (External emit or ExternalIrreversible tool).
            foreach (var agent in spec.Agents)
            {
                if (!tainted.TryGetValue(agent.Name, out var node))
                    continue;

                bool emitsToExternal = agent.Emits.Any(e => e.Targets.Any(t => t == ExternalIngressGuard.ExternalTarget));
                if (emitsToExternal)
                {
                    var message = node.Parent is null
                        ? $"Information-flow violation: Agent '{agent.Name}' reads '{fc}' memory '{node.SourceMemory}' and emits directly to External without declassification."
                        : $"Information-flow violation: '{fc}' data can reach External via untrusted path without actor declassification: {FormatTaintWitness(node, fc)} -> External.";
                    diags.Add(new StaticDiagnostic("ERROR", "AORG003", message));
                }

                foreach (var toolName in agent.Tools.Select(tb => tb.ToolName).Distinct(StringComparer.Ordinal))
                {
                    if (tools.TryGetValue(toolName, out var tdecl) && tdecl.Effect == EffectKind.ExternalIrreversible)
                    {
                        var message = node.Parent is null
                            ? $"Information-flow violation: Agent '{agent.Name}' reads '{fc}' memory '{node.SourceMemory}' and binds external irreversible tool '{toolName}' without declassification."
                            : $"Information-flow violation: '{fc}' data can reach external irreversible tool '{toolName}' via untrusted path without actor declassification: {FormatTaintWitness(node, fc)} -> tool '{toolName}'.";
                        diags.Add(new StaticDiagnostic("ERROR", "AORG003", message));
                    }
                }
            }
        }
    }

    private static string FormatTaintWitness(TaintNode leaf, string classification)
    {
        var chain = new Stack<TaintNode>();
        for (var cur = leaf; cur is not null; cur = cur.Parent)
            chain.Push(cur);

        var root = chain.Pop();
        var sb = new System.Text.StringBuilder();
        sb.Append($"Agent '{root.AgentName}' (reads '{classification}' memory '{root.SourceMemory}')");
        while (chain.Count > 0)
        {
            var step = chain.Pop();
            sb.Append($" --[{step.HopDescription}]--> Agent '{step.AgentName}'");
        }
        return sb.ToString();
    }

    private static void ValidateActorStatements(
        OrgSpec spec,
        IReadOnlyDictionary<string, ToolDecl> tools,
        IReadOnlyDictionary<string, MemoryDecl> memories,
        IReadOnlyDictionary<string, MemoryGroupDecl> groups,
        IReadOnlySet<string> roles,
        IReadOnlySet<string> roleTasks,
        List<StaticDiagnostic> diags)
    {
        var messages = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var targets = spec.Actors.Select(a => a.Name).Concat(spec.Agents.Select(a => a.Name))
            .Append(ExternalIngressGuard.ExternalTarget).ToHashSet(StringComparer.Ordinal);

        foreach (var actor in spec.Actors)
        foreach (var stmt in actor.Handlers.SelectMany(h => FlattenStmts(h.Body)))
        {
            void Error(string code, string detail)
            {
                var span = AorgSourceMap.Get(stmt);
                var message = $"Actor '{actor.Name}' {detail}";
                diags.Add(new("ERROR", code, span is null ? message : $"{span}: {message}") { Location = span });
            }

            switch (stmt)
            {
                case LetCallStmt call:
                    if (!tools.TryGetValue(call.ToolName, out var tool))
                    {
                        Error("AORG016", $"calls undeclared tool '{call.ToolName}'.");
                        break;
                    }
                    if (tool.Effect == EffectKind.ExternalIrreversible && call.VarName is not null)
                        Error("AORG012", $"binds return value '{call.VarName}' from irreversible tool '{call.ToolName}.{call.OpName}'. " +
                            "Irreversible calls must run in the post-commit durable Outbox without pre-commit return reads.");
                    var op = tool.OpDecls.FirstOrDefault(o => o.Name == call.OpName);
                    if (op is null)
                        Error("AORG013", $"calls undeclared op '{call.OpName}' on tool '{call.ToolName}'.");
                    else if (call.Args.Count != op.Params.Count)
                        Error("AORG014", $"calls '{call.ToolName}.{call.OpName}' with {call.Args.Count} arg(s), expected {op.Params.Count}.");
                    break;
                case EmitStmt emit:
                    if (roleTasks.Contains(emit.MsgType))
                        Error("AORG033", $"cannot emit task '{emit.MsgType}'; use `assign {emit.MsgType}(...) -> {{Role}}`.");
                    else if (!messages.TryGetValue(emit.MsgType, out var msg))
                        Error("AORG035", $"emits undeclared message '{emit.MsgType}'.");
                    else if (emit.Args.Count != msg.Fields.Count)
                        Error("AORG035", $"emits '{emit.MsgType}' with {emit.Args.Count} arg(s), expected {msg.Fields.Count}.");
                    foreach (var target in emit.Targets.Where(t => !targets.Contains(t)))
                        Error("AORG035", $"emits '{emit.MsgType}' to undeclared target '{target}'.");
                    break;
                case EscalateStmt escalate when !roles.Contains(escalate.RoleName):
                    Error("AORG032", $"escalates to undeclared role '{escalate.RoleName}'.");
                    break;
                case AppendMemoryStmt append when !memories.ContainsKey(append.MemoryName):
                    Error("AORG036", $"appends to undeclared memory '{append.MemoryName}'.");
                    break;
                case CurateMemoryStmt curate:
                    if (!memories.ContainsKey(curate.MemoryName))
                        Error("AORG036", $"curates undeclared memory '{curate.MemoryName}'.");
                    else if (!actor.MemoryGroups.Any(group => groups.TryGetValue(group, out var declaration)
                        && declaration.Grants.TryGetValue(curate.MemoryName, out var modes) && modes.Contains("curate")))
                        Error("AORG021", $"executes 'curate {curate.MemoryName}(...)' without a 'curate' grant in its memory groups.");
                    break;
            }
        }
    }

    private static void ValidateFileMemberAccesses(OrgSpec spec, List<StaticDiagnostic> diags)
    {
        var msgsByName = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var roleTasksByName = spec.RoleTaskDecls.ToDictionary(rt => rt.Name, StringComparer.Ordinal);
        var toolsByName = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var externsByName = spec.ExternFunctions.ToDictionary(e => e.Name, StringComparer.Ordinal);

        foreach (var actor in spec.Actors)
        {
            var stateFileFields = actor.StateFields
                .Where(sf => OrgFile.IsFileType(sf.TypeName))
                .Select(sf => sf.Name)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var h in actor.Handlers)
            {
                var fileVars = new HashSet<string>(stateFileFields, StringComparer.Ordinal);
                var msgFileFields = new HashSet<string>(StringComparer.Ordinal);
                if (msgsByName.TryGetValue(h.MsgType, out var mdecl))
                {
                    foreach (var f in mdecl.Fields)
                        if (OrgFile.IsFileType(f.TypeName)) msgFileFields.Add(f.Name);
                }
                else if (roleTasksByName.TryGetValue(h.MsgType, out var rtDecl))
                {
                    foreach (var rf in rtDecl.ResponseFields)
                        if (OrgFile.IsFileType(rf.TypeName)) msgFileFields.Add(rf.Name);
                }

                void CheckExpr(Expr? expr)
                {
                    if (expr is null) return;
                    switch (expr)
                    {
                        case MemberExpr mem:
                            bool isFileTarget =
                                (mem.Target is IdentExpr id && fileVars.Contains(id.Name))
                                || (mem.Target is MemberExpr inner
                                    && inner.Target is IdentExpr root
                                    && root.Name == h.ParamName
                                    && msgFileFields.Contains(inner.Member));
                            if (isFileTarget && !OrgFile.MemberNames.Contains(mem.Member))
                            {
                                diags.Add(new StaticDiagnostic("ERROR", "AORG034",
                                    $"Actor '{actor.Name}' accesses unknown File member '.{mem.Member}'. " +
                                    $"Valid File members are: {string.Join(", ", OrgFile.MemberNames.OrderBy(x => x, StringComparer.Ordinal))}."));
                            }
                            CheckExpr(mem.Target);
                            break;
                        case UnaryExpr u: CheckExpr(u.Operand); break;
                        case BinaryExpr b: CheckExpr(b.Left); CheckExpr(b.Right); break;
                        case CallExpr c: foreach (var a in c.Args) CheckExpr(a); break;
                        case SetLiteralExpr s: foreach (var e in s.Elements) CheckExpr(e); break;
                    }
                }

                foreach (var stmt in FlattenStmts(h.Body))
                {
                    switch (stmt)
                    {
                        case RequireStmt r: CheckExpr(r.Condition); break;
                        case StashUntilStmt su: CheckExpr(su.Condition); break;
                        case AssignStmt a: CheckExpr(a.Value); break;
                        case IfStmt ifs: CheckExpr(ifs.Condition); break;
                        case EmitStmt em: foreach (var a in em.Args) CheckExpr(a); break;
                        case AppendMemoryStmt am: CheckExpr(am.EntryExpr); break;
                        case CurateMemoryStmt cm: CheckExpr(cm.EntryExpr); break;
                        case AssignRoleTaskStmt art:
                            foreach (var a in art.Args) CheckExpr(a);
                            CheckExpr(art.RolesExpr);
                            CheckExpr(art.PayloadHashExpr);
                            break;
                        case LetCallStmt lc:
                            foreach (var a in lc.Args) CheckExpr(a);
                            if (lc.VarName is not null && toolsByName.TryGetValue(lc.ToolName, out var td)
                                && td.OpDecls.FirstOrDefault(o => o.Name == lc.OpName) is { } op
                                && OrgFile.IsFileType(op.ReturnType))
                                fileVars.Add(lc.VarName);
                            break;
                        case LetExternStmt le:
                            foreach (var a in le.Args) CheckExpr(a);
                            if (externsByName.TryGetValue(le.ExternName, out var ex) && OrgFile.IsFileType(ex.ReturnType))
                                fileVars.Add(le.VarName);
                            break;
                        case LetDecideStmt ld:
                            foreach (var a in ld.Args) CheckExpr(a);
                            break;
                        case LetJudgeStmt lj:
                            foreach (var a in lj.Args) CheckExpr(a);
                            break;
                    }
                }
            }
        }
    }

    public static IEnumerable<ActorStmt> FlattenStmts(IEnumerable<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            yield return s;
            if (s is IfStmt ifs)
            {
                foreach (var t in FlattenStmts(ifs.ThenBranch)) yield return t;
                foreach (var f in FlattenStmts(ifs.ElseBranch)) yield return f;
            }
        }
    }

    private static void VerifyDecisionTable(
        DecisionDecl dec,
        Dictionary<string, IReadOnlyList<string>> enums,
        List<StaticDiagnostic> diags)
    {
        if (dec.Params.Any(p => p.TypeName is "Int" or "Float")
            || dec.Rows.Any(r => ExprEvaluator.TunablesInEvaluationOrder(r.Condition).Any()))
        {
            var analysis = DecisionTableAnalysis.Check(dec, enums);
            if (analysis.Gap is { } gap)
                diags.Add(new StaticDiagnostic("ERROR", "AORG010",
                    $"Decision '{dec.Name}' ({dec.HitPolicy}) is incomplete: 0 rows match input {gap}."));
            if (analysis.Overlap is { } overlap)
                diags.Add(new StaticDiagnostic("ERROR", "AORG011",
                    $"Decision '{dec.Name}' (unique) has overlapping rules: {analysis.OverlapCount} rows match input {overlap}."));
            return;
        }

        // Finite, untuned tables can use the full expression evaluator, including calls.
        var paramDomains = new List<(string Name, List<object?> Values)>();
        foreach (var p in dec.Params)
        {
            if (p.TypeName == "Bool")
                paramDomains.Add((p.Name, [false, true]));
            else if (enums.TryGetValue(p.TypeName, out var evals))
                paramDomains.Add((p.Name, evals.Cast<object?>().ToList()));
            else
                return; // Structured Judgment<J> tables are verified via threshold-interval partitioning in AutoOrg.Verify
        }

        foreach (var env in CartesianEnvs(paramDomains))
        {
            int matchCount = dec.Rows.Count(row => ExprEvaluator.ToBool(ExprEvaluator.Evaluate(row.Condition, env)));
            if (matchCount == 0)
            {
                var inputs = string.Join(", ", env.Select(kv => $"{kv.Key}={kv.Value}"));
                diags.Add(new StaticDiagnostic("ERROR", "AORG010",
                    $"Decision '{dec.Name}' ({dec.HitPolicy}) is incomplete: 0 rows match input ({inputs})."));
                return;
            }
            if (dec.HitPolicy == "unique" && matchCount > 1)
            {
                var inputs = string.Join(", ", env.Select(kv => $"{kv.Key}={kv.Value}"));
                diags.Add(new StaticDiagnostic("ERROR", "AORG011",
                    $"Decision '{dec.Name}' (unique) has overlapping rules: {matchCount} rows match input ({inputs})."));
                return;
            }
        }
    }

    private static IEnumerable<Dictionary<string, object?>> CartesianEnvs(List<(string Name, List<object?> Values)> domains)
    {
        var current = new List<Dictionary<string, object?>> { new(StringComparer.Ordinal) };
        foreach (var (name, vals) in domains)
        {
            var next = new List<Dictionary<string, object?>>();
            foreach (var env in current)
            {
                foreach (var v in vals)
                {
                    var copy = new Dictionary<string, object?>(env, StringComparer.Ordinal) { [name] = v };
                    next.Add(copy);
                }
            }
            current = next;
        }
        return current;
    }
}
