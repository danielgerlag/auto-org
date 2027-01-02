namespace AutoOrg.Core;

public sealed record OrgEnvelope(
    string EnvelopeId,
    string CorrelationId,
    string Sender,
    string Target,
    string MsgType,
    IReadOnlyDictionary<string, object?> Payload,
    string? RootEnvelopeId = null);

public sealed class ActorInstanceState
{
    public Dictionary<string, object?> Fields { get; }
    public HashSet<string> ProcessedEnvelopeIds { get; }
    public List<OrgEnvelope> StashedEnvelopes { get; }
    public HashSet<string> EffectLedger { get; }
    public string? ActorVersion { get; set; }

    public ActorInstanceState(
        Dictionary<string, object?> fields,
        HashSet<string>? processedEnvelopeIds = null,
        List<OrgEnvelope>? stashedEnvelopes = null,
        HashSet<string>? effectLedger = null)
    {
        Fields = fields;
        ProcessedEnvelopeIds = processedEnvelopeIds ?? new HashSet<string>(StringComparer.Ordinal);
        StashedEnvelopes = stashedEnvelopes ?? [];
        EffectLedger = effectLedger ?? new HashSet<string>(StringComparer.Ordinal);
    }

    public static ActorInstanceState CreateInitial(ActorDecl actor)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var empty = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var sf in actor.StateFields)
        {
            var val = ExprEvaluator.Evaluate(sf.DefaultValue, empty);
            fields[sf.Name] = OrgValueTypes.CoerceState(val, sf.TypeName);
        }
        return new ActorInstanceState(fields);
    }

    public ActorInstanceState Clone()
    {
        var fieldsCopy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in Fields)
            fieldsCopy[k] = SnapshotValue(v);
        return new ActorInstanceState(
            fieldsCopy,
            new HashSet<string>(ProcessedEnvelopeIds, StringComparer.Ordinal),
            new List<OrgEnvelope>(StashedEnvelopes),
            new HashSet<string>(EffectLedger, StringComparer.Ordinal)) { ActorVersion = ActorVersion };
    }

    internal static object? SnapshotValue(object? value) => value switch
    {
        HashSet<string> strings => new HashSet<string>(strings, strings.Comparer),
        HashSet<object?> items => new HashSet<object?>(items, items.Comparer),
        _ => value
    };

    public Dictionary<string, object?> SnapshotForSerialization()
        => Fields.ToDictionary(
            kv => kv.Key,
            kv => kv.Value switch
            {
                IEnumerable<string> strings => (object?)strings.ToArray(),
                HashSet<object?> members => members.ToArray(),
                _ => kv.Value
            },
            StringComparer.Ordinal);
}

// --- Phase 1 Pre-Commit Effects (Safe to discard draft on rollback) ---
public abstract record PreCommitEffect;
public sealed record EvalJudgeEffect(string JudgeName, IReadOnlyList<object?> Evidence, JudgeDecl? JudgeDecl = null) : PreCommitEffect;
public sealed record InvokePreCommitToolEffect(string ToolName, string OpName, IReadOnlyDictionary<string, object?> NamedArgs) : PreCommitEffect;
public sealed record InvokeExternFnEffect(ExternFnDecl ExternDecl, IReadOnlyDictionary<string, object?> NamedArgs) : PreCommitEffect;
/// <summary>
/// Only requested by kernels built with <c>decisionsAsEffects</c> (model checkers that branch on a decision's outputs
/// across its tunable envelope); the runtime evaluates decisions inline.
/// </summary>
public sealed record EvalDecisionEffect(DecisionDecl Decision, IReadOnlyDictionary<string, object?> Args) : PreCommitEffect;

// --- Phase 2 Post-Commit Durable Outbox Effects (Committed atomically with state) ---
public abstract record OutboxEffect;
public sealed record InvokeIrreversibleToolOutbox(string IdempotencyKey, string ToolName, string OpName, IReadOnlyDictionary<string, object?> NamedArgs) : OutboxEffect;
public sealed record EmitMessageOutbox(string Target, string MsgType, Dictionary<string, object?> Payload) : OutboxEffect;
public sealed record RoleTaskOutbox(string RoleName, string TaskName, Dictionary<string, object?> ContextArgs, string BoundHash) : OutboxEffect;
public sealed record EscalateOutbox(string RoleName, string Reason) : OutboxEffect;
public sealed record AppendMemoryOutbox(string MemoryName, string Entry) : OutboxEffect;
public sealed record CurateMemoryOutbox(string MemoryName, string Entry) : OutboxEffect;
public sealed record ScheduleTimerOutbox(string TimerName, string AfterDuration, string? EveryDuration = null) : OutboxEffect;
public sealed record CancelTimerOutbox(string TimerName) : OutboxEffect;
public sealed record ScheduleReminderOutbox(string ReminderName, string AfterDuration, string? EveryDuration = null) : OutboxEffect;
public sealed record CancelReminderOutbox(string ReminderName) : OutboxEffect;

public sealed record KernelDecisionTrace(string DecisionName, string ResultSummary);

// --- Step Machine Outcomes ---
public abstract record StepOutcome;
public sealed record DuplicateEnvelopeIgnored(string EnvelopeId) : StepOutcome;
public sealed record NeedPreCommitEffect(int ContinuationId, PreCommitEffect Effect) : StepOutcome;
public sealed record GuardBlocked(string Detail) : StepOutcome;
public sealed record Stashed(ActorInstanceState UpdatedState, OrgEnvelope Envelope, string Detail) : StepOutcome;
public sealed record ContractViolation(string Code, string Detail) : StepOutcome
{
    public string? EffectName { get; init; }
}
public sealed record Committed(
    ActorInstanceState NewState,
    IReadOnlyList<OutboxEffect> Outbox,
    IReadOnlyList<KernelDecisionTrace> DecisionsEvaluated,
    IReadOnlyList<OrgEnvelope> UnstashedToReplay) : StepOutcome;

public sealed class OrgAclDeniedException(string message) : Exception(message);

/// <summary>
/// Pure, Sans-I/O, transactional Two-Phase Actor Step Kernel (Plane 1 TCB).
/// Zero async I/O, zero Foundry/Orleans/LangGraph SDK dependencies.
/// </summary>
public sealed class OrgStepKernel
{
    /// <summary>One part of a tool call's idempotency key, whose parts are separated by colons.</summary>
    public static string EscapeKeyPart(string part) => part.Replace("%", "%25").Replace(":", "%3A");

    public const string TimerSender = "__timer__";
    public const string ReminderSender = "__reminder__";
    public const string RoleTaskTimeoutSender = "__role_task_timeout__";
    public const string SingletonKey = "__singleton__";
    public const string StatelessKey = "__stateless__";
    public static string TimerMsgType(string timerName) => $"__timer__:{timerName}";
    public static string ReminderMsgType(string reminderName) => $"__reminder__:{reminderName}";
    public static string RoleTaskTimeoutMsgType(string taskName) => $"__role_task_timeout__:{taskName}";

    /// <summary>The canonical actor instance key an envelope addresses: <see cref="IngressLane.CanonicalKey"/> of its actor key field, else the singleton instance.</summary>
    public static string ResolveEntityKey(ActorDecl actor, IReadOnlyDictionary<string, object?> payload)
        => actor.KeyBy is not null && payload.TryGetValue(actor.KeyBy.Name, out var kv)
            ? IngressLane.CanonicalKey(kv) ?? SingletonKey
            : SingletonKey;

    /// <summary>The canonical actor instance key for an already-extracted key value, else the singleton instance.</summary>
    public static string ResolveEntityKeyFromValue(ActorDecl actor, object? value)
        => actor.KeyBy is not null
            ? IngressLane.CanonicalKey(value) ?? SingletonKey
            : SingletonKey;

    public const string GlobalCorrelationKey = "global";

    public static string? CorrelationKeyField(MsgDecl? message) =>
        message?.Fields.FirstOrDefault(f => f.TypeName == "Id")?.Name;

    /// <summary>Infers a correlation key when there is no runtime correlation ID to use.</summary>
    public static string InferCorrelationKey(MsgDecl? message, IReadOnlyDictionary<string, object?> payload) =>
        CorrelationKeyField(message) is { } field && payload.GetValueOrDefault(field) is string { Length: > 0 } key
            ? key
            : GlobalCorrelationKey;

    private readonly OrgSpec _spec;
    private readonly Dictionary<string, ToolDecl> _tools;
    private readonly Dictionary<string, ExternFnDecl> _externs;
    private readonly Dictionary<string, DecisionDecl> _decisions;
    private readonly Dictionary<string, JudgeDecl> _judges;
    private readonly Dictionary<string, MsgDecl> _messages;
    private readonly Dictionary<string, RoleTaskDecl> _roleTasks;
    private readonly IReadOnlyDictionary<string, double>? _tunableOverrides;
    private readonly bool _decisionsAsEffects;
    private readonly bool _enforceLocalInvariants;
    private readonly EffectContracts? _effects;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _enums;

    /// <param name="decisionsAsEffects">Yield <see cref="EvalDecisionEffect"/> instead of evaluating `let x = Decision(...)` inline.</param>
    /// <param name="enforceLocalInvariants">
    /// Roll back turns that would violate an actor-scoped `invariant`. Model checkers turn this off so they can report the
    /// violating state as a counterexample instead.
    /// </param>
    public OrgStepKernel(
        OrgSpec spec,
        IReadOnlyDictionary<string, double>? tunableOverrides = null,
        bool decisionsAsEffects = false,
        bool enforceLocalInvariants = true)
    {
        _spec = spec;
        _tools = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _externs = spec.ExternFunctions.ToDictionary(f => f.Name, StringComparer.Ordinal);
        _decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        _judges = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        _messages = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        _roleTasks = spec.RoleTaskDecls.ToDictionary(rt => rt.Name, StringComparer.Ordinal);
        _enums = OrgValueTypes.EnumValues(spec);
        _tunableOverrides = tunableOverrides;
        _decisionsAsEffects = decisionsAsEffects;
        _enforceLocalInvariants = enforceLocalInvariants;
        if (spec.Verifications.Any(v => v.EffectList.Count > 0)) _effects = new EffectContracts(spec);
    }

    public ActorHandler AuthorizeInboundRoute(ActorDecl actor, OrgEnvelope env)
    {
        var handler = actor.Handlers.FirstOrDefault(h =>
            h.MsgType == env.MsgType && (h.AllowedSources.Contains(env.Sender) || h.AllowedSources.Contains("*")));

        if (handler is null)
            throw new OrgAclDeniedException(
                $"OrgFabric Routing ACL Deny: '{env.Sender}' is not permitted to send '{env.MsgType}' to actor '{actor.Name}'.");

        return handler;
    }

    public TurnSession BeginTurn(ActorDecl actor, string entityKey, ActorInstanceState committedState, OrgEnvelope env)
    {
        var handler = AuthorizeInboundRoute(actor, env);
        if (actor.KeyBy is { } key && (handler.HandlerKind == "role_task_timeout" || _roleTasks.ContainsKey(env.MsgType))
            && env.Payload.TryGetValue(key.Name, out var rawKey))
        {
            var typedKey = RoleTaskCodec.DecodeActorKey(key, rawKey);
            if (!Equals(rawKey, typedKey))
                env = env with { Payload = new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal) { [key.Name] = typedKey } };
        }
        return new TurnSession(this, actor, entityKey, handler, committedState, env);
    }

    public string? CheckLocalInvariants(ActorDecl actor, ActorInstanceState candidateState)
    {
        foreach (var v in _spec.Verifications)
        {
            foreach (var inv in v.Invariants)
            {
                if (!string.Equals(inv.TargetCollection, actor.Name, StringComparison.Ordinal))
                    continue;
                if (ReadsBuiltInEscalated(inv, actor))
                    continue;
                var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [inv.QuantifierVar] = candidateState.Fields };
                bool holds;
                try { holds = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(inv.Predicate, env, _tunableOverrides)); }
                // An invariant that cannot be evaluated on the candidate state (e.g. a non-finite operand) does not hold.
                catch (Exception ex) when (ex is InvalidOperationException or OverflowException) { holds = false; }
                if (!holds)
                    return inv.Name;
            }
        }
        return null;
    }

    /// <summary>
    /// Whether an actor invariant reads the checker's built-in <c>&lt;var&gt;.escalated</c> view, which is not part of the
    /// actor's stored state. The live guard cannot evaluate such an invariant, so it is verified but not enforced at
    /// runtime. An actor that declares its own <c>escalated</c> state field is unaffected.
    /// </summary>
    public static bool ReadsBuiltInEscalated(NamedAssertion invariant, ActorDecl actor)
    {
        if (actor.StateFields.Any(f => f.Name == "escalated")) return false;
        bool found = false;
        AorgSyntax.Walk(invariant.Predicate, e => found |= e is MemberExpr { Member: "escalated", Target: IdentExpr id } && id.Name == invariant.QuantifierVar);
        return found;
    }

    public sealed class TurnSession
    {
        private readonly OrgStepKernel _kernel;
        private readonly ActorDecl _actor;
        private readonly string _entityKey;
        private readonly ActorHandler _handler;
        private readonly OrgEnvelope _env;
        private ActorInstanceState _committedSnapshot;
        private ActorInstanceState _draft;
        private Dictionary<string, object?> _committedFieldsSnapshot() => _committedSnapshot.Clone().Fields;
        private readonly Dictionary<string, object?> _locals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, object?> _preSuspendFieldWrites = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<object?>> _preSuspendSetAdds = new(StringComparer.Ordinal);
        private readonly List<OutboxEffect> _outbox = [];
        private readonly List<KernelDecisionTrace> _decisionTraces = [];
        private readonly Stack<(IReadOnlyList<ActorStmt> Stmts, int Index)> _frames = new();

        private bool _isDuplicate;
        private int _continuationSeq;
        private int? _pendingContinuationId;
        private string? _pendingTargetVar;
        private ExternFnDecl? _pendingExternCheck;
        private IReadOnlyDictionary<string, object?>? _pendingExternArgs;
        private (string ToolName, ToolOpDecl Op)? _pendingToolCheck;
        private DecisionDecl? _pendingDecision;
        private int _outboxOpSeq;
        private StepOutcome? _terminalOutcome;

        /// <summary>
        /// Called with every `require`, `stash_until` and `if` statement, whether its condition held, and the environment
        /// it was evaluated in (state fields, message parameter, key and locals; values may be live, so copy what you keep).
        /// Lets model checkers record branch coverage and guard explanations without a second interpreter.
        /// </summary>
        public Action<ActorStmt, bool, IReadOnlyDictionary<string, object?>>? ConditionObserver { get; set; }
        public Action<EffectAssertion, bool>? EffectObserver { get; set; }

        public ActorDecl Actor => _actor;
        public ActorHandler Handler => _handler;
        public string EntityKey => _entityKey;
        public OrgEnvelope Envelope => _env;

        /// <summary>Whether the pending effect's result is bound to a variable (a `call` without `let` discards it).</summary>
        public bool PendingResultIsBound => _pendingTargetVar is not null;

        /// <summary>
        /// A stand-in result of the pending call's declared type. Text and `Int` results keep
        /// <paramref name="fallback"/>, the value stand-ins used before other types were checked.
        /// </summary>
        public object? SamplePendingResult(object fallback)
        {
            var type = _pendingExternCheck?.ReturnType ?? _pendingToolCheck?.Op.ReturnType;
            var baseType = OrgFile.UnwrapOptionalType(type);
            if (baseType is "Int" or "Str" or "Id" or "Hash" or "Role" || OrgFile.ContainsFileType(baseType)) return fallback;
            var sample = OrgValueTypes.SampleValue(baseType, _kernel._spec.Enums);
            return sample is "Passed" ? fallback : sample;
        }

        /// <summary>
        /// Everything a suspended turn carries into its continuation (rebase writes, locals, staged outbox, remaining
        /// statements), for checkers that need to tell two suspended turns apart. Statement blocks are passed to
        /// <paramref name="blockId"/> so the caller can name them stably.
        /// </summary>
        public void DescribeContinuation(System.Text.StringBuilder sb, Func<IReadOnlyList<ActorStmt>, int> blockId, Action<System.Text.StringBuilder, object?> formatValue)
        {
            sb.Append("F[");
            foreach (var (stmts, idx) in _frames) sb.Append(blockId(stmts)).Append('@').Append(idx).Append(',');
            sb.Append("]L[");
            foreach (var kv in _locals.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
            sb.Append("]W[");
            foreach (var kv in _preSuspendFieldWrites.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
            sb.Append("]S[");
            foreach (var kv in _preSuspendSetAdds.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
            sb.Append("]O[");
            foreach (var o in _outbox)
            {
                switch (o)
                {
                    case EmitMessageOutbox em:
                        sb.Append("emit:").Append(em.Target).Append(':').Append(em.MsgType).Append('(');
                        foreach (var kv in em.Payload.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
                        sb.Append(')');
                        break;
                    case InvokeIrreversibleToolOutbox t:
                        sb.Append("call:").Append(t.ToolName).Append('.').Append(t.OpName).Append('(');
                        foreach (var kv in t.NamedArgs.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
                        sb.Append(')');
                        break;
                    case RoleTaskOutbox rt:
                        sb.Append("role_task:").Append(rt.RoleName).Append(':').Append(rt.TaskName).Append('(');
                        foreach (var kv in rt.ContextArgs.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
                        sb.Append("):");
                        formatValue(sb, rt.BoundHash);
                        break;
                    default: sb.Append(o); break;
                }
                sb.Append(';');
            }
            sb.Append("]P:").Append(_pendingTargetVar);
            if (_pendingExternArgs is not null)
                foreach (var kv in _pendingExternArgs.OrderBy(k => k.Key, StringComparer.Ordinal)) { sb.Append(kv.Key).Append('='); formatValue(sb, kv.Value); sb.Append(','); }
        }

        /// <summary>
        /// An independent copy of this turn at its current point, so a checker can resume it once per possible effect
        /// result (or park it while other turns interleave) without re-running the statements before it.
        /// </summary>
        public TurnSession Fork() => new(this);

        private TurnSession(TurnSession other)
        {
            _kernel = other._kernel;
            _actor = other._actor;
            _entityKey = other._entityKey;
            _handler = other._handler;
            _env = other._env;
            _committedSnapshot = other._committedSnapshot;
            _draft = other._draft.Clone();
            _locals = new Dictionary<string, object?>(other._locals, StringComparer.Ordinal);
            _preSuspendFieldWrites = new Dictionary<string, object?>(other._preSuspendFieldWrites, StringComparer.Ordinal);
            foreach (var (k, v) in other._preSuspendSetAdds) _preSuspendSetAdds[k] = new(v);
            _outbox = new List<OutboxEffect>(other._outbox);
            _decisionTraces = new List<KernelDecisionTrace>(other._decisionTraces);
            _frames = new Stack<(IReadOnlyList<ActorStmt> Stmts, int Index)>(other._frames.Reverse());
            _isDuplicate = other._isDuplicate;
            _continuationSeq = other._continuationSeq;
            _pendingContinuationId = other._pendingContinuationId;
            _pendingTargetVar = other._pendingTargetVar;
            _pendingExternCheck = other._pendingExternCheck;
            _pendingExternArgs = other._pendingExternArgs;
            _pendingToolCheck = other._pendingToolCheck;
            _pendingDecision = other._pendingDecision;
            _outboxOpSeq = other._outboxOpSeq;
            _terminalOutcome = other._terminalOutcome;
            ConditionObserver = other.ConditionObserver;
            EffectObserver = other.EffectObserver;
        }

        /// <summary>
        /// Rebases a suspended reentrant turn onto the latest committed actor state after re-acquiring
        /// the actor lock, preserving interleaved turns' field writes, ProcessedEnvelopeIds, and StashedEnvelopes.
        /// </summary>
        public void RebaseState(ActorInstanceState freshCommitted)
        {
            _committedSnapshot = freshCommitted;
            if (freshCommitted.ProcessedEnvelopeIds.Contains(_env.EnvelopeId))
            {
                _isDuplicate = true;
                _draft = freshCommitted;
                return;
            }

            try
            {
                var rebased = freshCommitted.Clone();
                foreach (var field in _actor.StateFields)
                    if (rebased.Fields.TryGetValue(field.Name, out var raw))
                        rebased.Fields[field.Name] = OrgValueTypes.CoerceState(raw, field.TypeName);
                foreach (var (field, value) in _preSuspendFieldWrites)
                    rebased.Fields[field] = SnapshotValue(value);
                foreach (var (field, added) in _preSuspendSetAdds)
                    foreach (var elem in added) AddMember(rebased.Fields.GetValueOrDefault(field), elem);
                _draft = rebased;
            }
            catch (InvalidOperationException ex)
            {
                _terminalOutcome = new ContractViolation("EVAL_ERROR", ex.Message);
            }
        }

        private static void AddMember(object? set, object? item)
        {
            if (set is HashSet<object?> members) members.Add(item);
            else if (set is HashSet<string?> strings)
                strings.Add(item is null ? null : Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture));
            else throw new InvalidOperationException("Cannot add a member to a missing set.");
        }

        internal TurnSession(
            OrgStepKernel kernel,
            ActorDecl actor,
            string entityKey,
            ActorHandler handler,
            ActorInstanceState committedState,
            OrgEnvelope env)
        {
            _kernel = kernel;
            _actor = actor;
            _entityKey = actor.IsStateless ? StatelessKey : entityKey;
            _handler = handler;
            _env = env;
            _committedSnapshot = committedState;

            if (committedState.ProcessedEnvelopeIds.Contains(env.EnvelopeId))
            {
                _isDuplicate = true;
                _draft = committedState;
                return;
            }

            _draft = committedState.Clone();
            _frames.Push((handler.Body, 0));
        }

        public StepOutcome Advance()
        {
            if (_terminalOutcome is not null)
                return _terminalOutcome;

            if (_isDuplicate)
                return _terminalOutcome = new DuplicateEnvelopeIgnored(_env.EnvelopeId);

            if (_pendingContinuationId is not null)
                throw new InvalidOperationException("Cannot call Advance() before Resume() satisfies the pending PreCommitEffect.");

            try
            {
                while (_frames.Count > 0)
                {
                var (stmts, idx) = _frames.Pop();
                if (idx >= stmts.Count) continue;

                // Push remainder of current block
                if (idx + 1 < stmts.Count)
                    _frames.Push((stmts, idx + 1));

                var stmt = stmts[idx];
                var evalEnv = BuildEvalEnv();

                switch (stmt)
                {
                    case RequireStmt req:
                    {
                        bool held = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(req.Condition, evalEnv, _kernel._tunableOverrides));
                        ConditionObserver?.Invoke(req, held, evalEnv);
                        if (!held)
                            return _terminalOutcome = new GuardBlocked($"require failed in {_actor.Name}[{_entityKey}] on {_env.MsgType}");
                        break;
                    }

                    case StashUntilStmt su:
                    {
                        bool ready = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(su.Condition, evalEnv, _kernel._tunableOverrides));
                        ConditionObserver?.Invoke(su, ready, evalEnv);
                        if (!ready)
                        {
                            // Preserve original committed fields (undo any mutations before stash_until) and queue envelope
                            var cleanStash = new ActorInstanceState(
                                _committedFieldsSnapshot(),
                                new HashSet<string>(_draft.ProcessedEnvelopeIds, StringComparer.Ordinal),
                                new List<OrgEnvelope>(_draft.StashedEnvelopes) { _env },
                                new HashSet<string>(_draft.EffectLedger, StringComparer.Ordinal)) { ActorVersion = _draft.ActorVersion };
                            return _terminalOutcome = new Stashed(cleanStash, _env, $"stash_until deferred {_env.MsgType} on {_actor.Name}[{_entityKey}]");
                        }
                        break;
                    }

                    case AssignStmt assign:
                        var val = ExprEvaluator.Evaluate(assign.Value, evalEnv, _kernel._tunableOverrides);
                        if (_draft.Fields.ContainsKey(assign.TargetField))
                        {
                            var type = _actor.StateFields.First(f => f.Name == assign.TargetField).TypeName;
                            if (assign.SetAdd)
                            {
                                var item = OrgValueTypes.CoerceSetMember(val, type);
                                AddMember(_draft.Fields[assign.TargetField], item);
                                if (!_preSuspendSetAdds.TryGetValue(assign.TargetField, out var trackedSet))
                                    _preSuspendSetAdds[assign.TargetField] = trackedSet = [];
                                trackedSet.Add(item);
                            }
                            else
                            {
                                var stored = OrgValueTypes.CoerceState(val, type);
                                _draft.Fields[assign.TargetField] = stored;
                                _preSuspendFieldWrites[assign.TargetField] = SnapshotValue(stored);
                                _preSuspendSetAdds.Remove(assign.TargetField);
                            }
                        }
                        else
                        {
                            _locals[assign.TargetField] = SnapshotValue(val);
                        }
                        break;

                    case LetJudgeStmt lj:
                        var evidence = lj.Args.Select(a => SnapshotValue(ExprEvaluator.Evaluate(a, evalEnv, _kernel._tunableOverrides))).ToList();
                        var cidJ = ++_continuationSeq;
                        _pendingContinuationId = cidJ;
                        _pendingTargetVar = lj.VarName;
                        _kernel._judges.TryGetValue(lj.JudgeName, out var jdecl);
                        return new NeedPreCommitEffect(cidJ, new EvalJudgeEffect(lj.JudgeName, evidence, jdecl));

                    case LetDecideStmt ld:
                        var dec = _kernel._decisions[ld.DecisionName];
                        var dEnv = new Dictionary<string, object?>(StringComparer.Ordinal);
                        for (int i = 0; i < dec.Params.Count && i < ld.Args.Count; i++)
                            dEnv[dec.Params[i].Name] = SnapshotValue(ExprEvaluator.Evaluate(ld.Args[i], evalEnv, _kernel._tunableOverrides));
                        if (_kernel._decisionsAsEffects)
                        {
                            var cidD = ++_continuationSeq;
                            _pendingContinuationId = cidD;
                            _pendingTargetVar = ld.VarName;
                            _pendingDecision = dec;
                            return new NeedPreCommitEffect(cidD, new EvalDecisionEffect(dec, dEnv));
                        }
                        var dVal = ExprEvaluator.EvaluateDecision(dec, dEnv, _kernel._tunableOverrides, _kernel._decisions);
                        _locals[ld.VarName] = SnapshotValue(dVal);
                        _decisionTraces.Add(new KernelDecisionTrace(dec.Name, SummarizeDecision(dVal)));
                        break;

                    case LetExternStmt le:
                        var extDecl = _kernel._externs[le.ExternName];
                        var extArgs = BindNamedArgs(extDecl.Params, le.Args, evalEnv);
                        var cidE = ++_continuationSeq;
                        _pendingContinuationId = cidE;
                        _pendingTargetVar = le.VarName;
                        _pendingExternCheck = extDecl;
                        _pendingExternArgs = extArgs;
                        return new NeedPreCommitEffect(cidE, new InvokeExternFnEffect(extDecl, extArgs));

                    case LetCallStmt lc:
                        var tdecl = _kernel._tools[lc.ToolName];
                        var opDecl = tdecl.OpDecls.First(o => o.Name == lc.OpName);
                        var namedArgs = BindNamedArgs(opDecl.Params, lc.Args, evalEnv);

                        // TWO-PHASE EFFECT SPLIT:
                        // ExternalIrreversible calls NEVER run pre-commit; they commit into the durable Outbox with an idempotency key!
                        if (tdecl.Effect == EffectKind.ExternalIrreversible)
                        {
                            if (lc.VarName is not null)
                                return _terminalOutcome = new ContractViolation("AORG012",
                                    $"ExternalIrreversible call '{lc.ToolName}.{lc.OpName}' cannot bind pre-commit return variable '{lc.VarName}'.");

                            var idemKey = $"{EscapeKeyPart(_kernel._spec.Name)}:{EscapeKeyPart(_actor.Name)}:{EscapeKeyPart(_entityKey)}:{EscapeKeyPart(_env.EnvelopeId)}:{++_outboxOpSeq}";
                            _outbox.Add(new InvokeIrreversibleToolOutbox(idemKey, lc.ToolName, lc.OpName, namedArgs));
                            break;
                        }

                        var cidT = ++_continuationSeq;
                        _pendingContinuationId = cidT;
                        _pendingTargetVar = lc.VarName;
                        _pendingToolCheck = (lc.ToolName, opDecl);
                        return new NeedPreCommitEffect(cidT, new InvokePreCommitToolEffect(lc.ToolName, lc.OpName, namedArgs));

                    case AppendMemoryStmt am:
                        var entry = ExprEvaluator.Evaluate(am.EntryExpr, evalEnv, _kernel._tunableOverrides)?.ToString() ?? "";
                        _outbox.Add(new AppendMemoryOutbox(am.MemoryName, entry));
                        break;

                    case CurateMemoryStmt cm:
                        var curateEntry = ExprEvaluator.Evaluate(cm.EntryExpr, evalEnv, _kernel._tunableOverrides)?.ToString() ?? "";
                        _outbox.Add(new CurateMemoryOutbox(cm.MemoryName, curateEntry));
                        break;

                    case EmitStmt em:
                        var mdecl = _kernel._messages[em.MsgType];
                        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                        for (int i = 0; i < mdecl.Fields.Count && i < em.Args.Count; i++)
                            payload[mdecl.Fields[i].Name] = ExprEvaluator.Evaluate(em.Args[i], evalEnv, _kernel._tunableOverrides);
                        foreach (var tgt in em.Targets)
                            _outbox.Add(new EmitMessageOutbox(tgt, em.MsgType, SnapshotPayload(payload)));
                        break;

                    case AssignRoleTaskStmt rt:
                        var rtDecl = _kernel._roleTasks[rt.TaskName];
                        var ctxArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
                        for (int i = 0; i < rtDecl.Params.Count && i < rt.Args.Count; i++)
                            ctxArgs[rtDecl.Params[i].Name] = OrgValueTypes.CoerceState(
                                ExprEvaluator.Evaluate(rt.Args[i], evalEnv, _kernel._tunableOverrides), rtDecl.Params[i].TypeName);
                        var rolesObj = ExprEvaluator.Evaluate(rt.RolesExpr, evalEnv, _kernel._tunableOverrides);
                        var boundHash = rt.PayloadHashExpr is null
                            ? ""
                            : ExprEvaluator.Evaluate(rt.PayloadHashExpr, evalEnv, _kernel._tunableOverrides)?.ToString() ?? "";
                        // The ordinal determines the durable effect identity. Only sets lack a declared order.
                        IEnumerable<string> reqRoles = rolesObj switch
                        {
                            ISet<string> roles => roles.Order(StringComparer.Ordinal),
                            IEnumerable<string> ordered => ordered,
                            null => [],
                            _ => [rolesObj.ToString()!]
                        };
                        foreach (var roleName in reqRoles)
                            _outbox.Add(new RoleTaskOutbox(roleName, rt.TaskName, SnapshotPayload(ctxArgs), boundHash));
                        break;

                    case EscalateStmt esc:
                        _outbox.Add(new EscalateOutbox(esc.RoleName, esc.Reason));
                        break;

                    case ScheduleTimerStmt st:
                        _outbox.Add(new ScheduleTimerOutbox(st.TimerName, st.AfterDuration, st.EveryDuration));
                        break;

                    case CancelTimerStmt ctStmt:
                        _outbox.Add(new CancelTimerOutbox(ctStmt.TimerName));
                        break;

                    case ScheduleReminderStmt sr:
                        _outbox.Add(new ScheduleReminderOutbox(sr.ReminderName, sr.AfterDuration, sr.EveryDuration));
                        break;

                    case CancelReminderStmt crStmt:
                        _outbox.Add(new CancelReminderOutbox(crStmt.ReminderName));
                        break;

                    case IfStmt ifs:
                        bool taken = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(ifs.Condition, evalEnv, _kernel._tunableOverrides));
                        ConditionObserver?.Invoke(ifs, taken, evalEnv);
                        var branch = taken ? ifs.ThenBranch : ifs.ElseBranch;
                        if (branch.Count > 0)
                            _frames.Push((branch, 0));
                        break;
                }
            }
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                return _terminalOutcome = new ContractViolation("EVAL_ERROR",
                    $"Expression evaluation failed on {_actor.Name}[{_entityKey}] (envelope={_env.EnvelopeId}): {ex.Message}");
            }

            // Pre-commit local invariant check on candidate NewState before committing state or flushing Outbox!
            var violated = _kernel._enforceLocalInvariants ? _kernel.CheckLocalInvariants(_actor, _draft) : null;
            if (violated is not null)
                return _terminalOutcome = new ContractViolation("INVARIANT_VIOLATION",
                    $"Live local invariant '{violated}' violated on {_actor.Name}[{_entityKey}] (envelope={_env.EnvelopeId}); turn rolled back.");

            if (_kernel._effects?.Check(_actor, _entityKey, _env, _draft, _outbox, EffectObserver) is { } failure)
                return _terminalOutcome = failure;

            _draft.ProcessedEnvelopeIds.Add(_env.EnvelopeId);
            var toReplay = _draft.StashedEnvelopes.ToList();
            _draft.StashedEnvelopes.Clear();
            return _terminalOutcome = new Committed(_draft, _outbox, _decisionTraces, toReplay);
        }

        internal ContractViolation? CheckExternResult(ExternFnDecl decl, ref object? result)
        {
            try
            {
                result = OrgValueTypes.ValidateReturnValue($"extern fn '{decl.Name}'", decl.ReturnType, result, _kernel._enums);
                if (decl.Ensures is null) return null;
                var env = new Dictionary<string, object?>(_pendingExternArgs!, StringComparer.Ordinal) { ["result"] = result };
                return ExprEvaluator.ToBool(ExprEvaluator.Evaluate(decl.Ensures, env, _kernel._tunableOverrides))
                    ? null
                    : new ContractViolation("ENSURES_VIOLATION",
                        $"extern fn '{decl.Name}' violated ensures postcondition with result='{result}'; draft state rolled back.");
            }
            catch (OrgValueTypeException ex)
            {
                return new ContractViolation("RETURN_TYPE_VIOLATION", ex.Message);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                return new ContractViolation("EVAL_ERROR", $"Error evaluating `ensures` for extern fn '{decl.Name}': {ex.Message}");
            }
        }

        public StepOutcome Resume(int continuationId, object? effectResult)
        {
            if (_pendingContinuationId != continuationId)
                throw new InvalidOperationException($"Continuation mismatch: expected {_pendingContinuationId}, got {continuationId}.");

            if (_pendingExternCheck is { } extDecl)
            {
                if (CheckExternResult(extDecl, ref effectResult) is { } failure)
                {
                    ClearPending();
                    return _terminalOutcome = failure;
                }
            }
            else if (_pendingToolCheck is { } toolCheck)
            {
                try
                {
                    var subject = $"tool '{toolCheck.ToolName}.{toolCheck.Op.Name}'";
                    // A discarded result is never read, so it keeps only the checks it always had.
                    effectResult = _pendingTargetVar is null
                        ? OrgValueTypes.CoerceReturnValue(subject, toolCheck.Op.ReturnType, effectResult)
                        : OrgValueTypes.ValidateReturnValue(subject, toolCheck.Op.ReturnType, effectResult, _kernel._enums);
                }
                catch (OrgValueTypeException ex)
                {
                    ClearPending();
                    return _terminalOutcome = new ContractViolation("RETURN_TYPE_VIOLATION", ex.Message);
                }
            }

            if (_pendingTargetVar is not null)
                _locals[_pendingTargetVar] = _pendingDecision is not null ? SnapshotValue(effectResult) : effectResult;
            if (_pendingDecision is not null)
                _decisionTraces.Add(new KernelDecisionTrace(_pendingDecision.Name, SummarizeDecision(effectResult)));

            ClearPending();

            return Advance();
        }

        private void ClearPending()
        {
            _pendingContinuationId = null;
            _pendingTargetVar = null;
            _pendingExternCheck = null;
            _pendingExternArgs = null;
            _pendingToolCheck = null;
            _pendingDecision = null;
        }

        private static string SummarizeDecision(object? value) => value is IEnumerable<object?> set
            ? "{" + string.Join(",", set.Select(OrgValueTypes.MemberText).Order(StringComparer.Ordinal)) + "}"
            : value?.ToString() ?? "null";

        private Dictionary<string, object?> BuildEvalEnv()
        {
            var env = new Dictionary<string, object?>(_draft.Fields, StringComparer.Ordinal)
            {
                [_handler.ParamName] = _env.Payload
            };
            if (_actor.KeyBy is not null) env[_actor.KeyBy.Name] = _entityKey;
            foreach (var (k, v) in _locals) env[k] = v;
            return env;
        }

        private Dictionary<string, object?> BindNamedArgs(
            IReadOnlyList<FieldDecl> paramDecls,
            IReadOnlyList<Expr> argExprs,
            Dictionary<string, object?> evalEnv)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < argExprs.Count; i++)
            {
                var key = i < paramDecls.Count ? paramDecls[i].Name : $"arg{i}";
                map[key] = SnapshotValue(ExprEvaluator.Evaluate(argExprs[i], evalEnv, _kernel._tunableOverrides));
            }
            return map;
        }

        // Evaluated values can be the live HashSet instance held in actor state; anything that escapes into
        // locals, effects, or the outbox must be an independent copy so later `field += x` cannot mutate it.
        private static object? SnapshotValue(object? value)
            => ActorInstanceState.SnapshotValue(value);

        private static Dictionary<string, object?> SnapshotPayload(Dictionary<string, object?> payload)
        {
            var copy = new Dictionary<string, object?>(payload.Count, StringComparer.Ordinal);
            foreach (var (k, v) in payload) copy[k] = SnapshotValue(v);
            return copy;
        }
    }
}
