using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Counterexample enrichment for <see cref="VerificationStep"/>: structured post-state, field-level diff against the
/// previous state, consumed/sent messages, the guards that let the step through, and the `.aorg` source location of the
/// handler that ran. All of it is computed lazily from a lightweight context captured by the model checker, so
/// exploring millions of states pays nothing for it; only steps of a reported trace are ever materialized.
/// TLC-mapped steps (see <see cref="TlcTraceParser"/>) set the same properties explicitly.
/// </summary>
public sealed partial record VerificationStep
{
    private TraceState? _state;
    private TraceState? _previousState;
    private IReadOnlyList<StateChange>? _changes;
    private IReadOnlyList<GuardEvaluation>? _guards;
    private string? _node;
    private bool _nodeResolved;
    private SourceSpan? _location;
    private bool _locationResolved;

    [JsonIgnore]
    internal StepTraceContext? Context { get; init; }

    /// <summary>Structured state after this step.</summary>
    public TraceState? State { get => _state ??= Context?.After(); init => _state = value; }

    /// <summary>Structured state before this step (the initial state for step 1).</summary>
    [JsonIgnore]
    public TraceState? PreviousState { get => _previousState ??= Context?.Before(); init => _previousState = value; }

    /// <summary>Field-level changes made by this step.</summary>
    public IReadOnlyList<StateChange>? Changes
    {
        get => _changes ??= State is { } after ? TraceDiff.Compute(PreviousState, after) : null;
        init => _changes = value;
    }

    /// <summary>The mailbox message this step consumed, if any.</summary>
    public MailboxEntry? Consumed => State is { } after ? TraceDiff.MailboxDelta(PreviousState, after).Consumed.FirstOrDefault() : null;

    /// <summary>Messages this step put into the mailbox.</summary>
    public IReadOnlyList<MailboxEntry>? Sent => State is { } after ? TraceDiff.MailboxDelta(PreviousState, after).Sent : null;

    /// <summary>Guards (<c>require</c>/<c>stash_until</c>/<c>if</c>) evaluated by the handler in this step, in order.</summary>
    public IReadOnlyList<GuardEvaluation>? Guards { get => _guards ??= Context?.Guards(); init => _guards = value; }

    /// <summary>The org entity (actor/agent/role/external) that acted in this step — a node id in `aorg viz`.</summary>
    public string? Node
    {
        get
        {
            if (!_nodeResolved) { _node = TraceLocator.ResolveNode(this); _nodeResolved = true; }
            return _node;
        }
        init { _node = value; _nodeResolved = true; }
    }

    /// <summary>`.aorg` span of the handler / declaration responsible for this step.</summary>
    public SourceSpan? Location
    {
        get
        {
            if (!_locationResolved) { _location = Context?.Locate(this); _locationResolved = true; }
            return _location;
        }
        init { _location = value; _locationResolved = true; }
    }

    public bool Equals(VerificationStep? other) =>
        other is not null
        && string.Equals(Principal, other.Principal, StringComparison.Ordinal)
        && string.Equals(Action, other.Action, StringComparison.Ordinal)
        && string.Equals(StateSummary, other.StateSummary, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Principal, Action, StateSummary);
}

internal abstract class StepTraceContext
{
    public abstract TraceState? Before();
    public abstract TraceState After();
    public abstract IReadOnlyList<GuardEvaluation> Guards();
    public abstract SourceSpan? Locate(VerificationStep step);
}

/// <summary>Maps trace steps back to org entities and `.aorg` declarations. Shared by BFS and TLC traces.</summary>
public static partial class TraceLocator
{
    [GeneratedRegex(@"^on (timer|reminder) (\S+)")]
    private static partial Regex TickActionRegex();

    [GeneratedRegex(@"^resume reentrant (\S+)")]
    private static partial Regex ResumeActionRegex();

    public static string? ResolveNode(VerificationStep step)
    {
        var consumed = step.Consumed;
        if (consumed is not null && !step.Principal.StartsWith("World:", StringComparison.Ordinal))
            return consumed.Target;
        var p = step.Principal;
        var colon = p.IndexOf(':');
        if (colon >= 0) p = p[(colon + 1)..];
        var bracket = p.IndexOf('[');
        if (bracket >= 0) p = p[..bracket];
        return string.IsNullOrWhiteSpace(p) ? null : p;
    }

    public static SourceSpan? Locate(OrgSpec spec, VerifyDecl verify, VerificationStep step)
    {
        var node = step.Node;
        if (node is null) return null;

        var actor = spec.Actors.FirstOrDefault(a => a.Name == node);
        if (actor is not null)
        {
            string? msgType = step.Consumed?.Type;
            var tick = TickActionRegex().Match(step.Action);
            var resume = ResumeActionRegex().Match(step.Action);
            if (tick.Success)
                msgType = tick.Groups[1].Value == "timer" ? OrgStepKernel.TimerMsgType(tick.Groups[2].Value) : OrgStepKernel.ReminderMsgType(tick.Groups[2].Value);
            else if (resume.Success)
                msgType = resume.Groups[1].Value;
            // Several handlers may share a message type with different `from` lists; pick the one the sender routes to.
            var sender = tick.Success || resume.Success ? null : step.Consumed?.Sender;
            var handler = msgType is null ? null
                : actor.Handlers.FirstOrDefault(h => h.MsgType == msgType && sender is not null && (h.AllowedSources.Contains(sender) || h.AllowedSources.Contains("*")))
                  ?? actor.Handlers.FirstOrDefault(h => h.MsgType == msgType);
            return AorgSourceMap.Get(handler) ?? AorgSourceMap.Get(actor);
        }

        if (step.Principal.StartsWith("World:", StringComparison.Ordinal))
        {
            var sentType = step.Sent?.FirstOrDefault()?.Type;
            var ext = verify.ExternalEmits.FirstOrDefault(e => e.ExternalName == node && (sentType is null || e.MsgType == sentType));
            return AorgSourceMap.Get(ext);
        }

        return AorgSourceMap.Get(spec.Agents.FirstOrDefault(a => a.Name == node))
            ?? AorgSourceMap.Get(spec.Roles.FirstOrDefault(r => r.Name == node));
    }

    /// <summary>Source span of a named property of a verify block.</summary>
    public static SourceSpan? LocateProperty(VerifyDecl verify, string? propertyName)
    {
        if (propertyName is null) return null;
        var prop = verify.Invariants.Concat(verify.Temporals).FirstOrDefault(p => p.Name == propertyName);
        return AorgSourceMap.Get(prop)
            ?? AorgSourceMap.Get(verify.EffectList.FirstOrDefault(e => e.Name == propertyName))
            ?? AorgSourceMap.Get(verify.Responses?.FirstOrDefault(p => p.Name == propertyName))
            ?? AorgSourceMap.Get(verify.Precedences?.FirstOrDefault(p => p.Name == propertyName));
    }
}

public static partial class OrgModelChecker
{
    private sealed class BfsStepContext(WorldState prev, WorldState next, IReadOnlyList<GuardEvaluation> guards, OrgSpec spec, VerifyDecl verify) : StepTraceContext
    {
        public WorldState Prev => prev;
        public WorldState Next => next;
        public override TraceState? Before() => ToTraceState(prev);
        public override TraceState After() => ToTraceState(next);
        public override SourceSpan? Locate(VerificationStep step) => TraceLocator.Locate(spec, verify, step);
        public override IReadOnlyList<GuardEvaluation> Guards() => guards;
    }

    /// <summary>Attaches lazily computed explanation context to a step of a reported trace (called once per trace step).</summary>
    private static VerificationStep AttachTraceContext(VerificationStep step, WorldState prev, WorldState next, IReadOnlyList<GuardEvaluation>? guards, OrgSpec spec, VerifyDecl verify) =>
        step with { Context = new BfsStepContext(prev, next, guards ?? [], spec, verify) };

    /// <summary>Renders a guard the kernel evaluated; bindings are formatted now because the environment's values may be live.</summary>
    private static GuardEvaluation DescribeGuard(ActorStmt stmt, bool held, IReadOnlyDictionary<string, object?> env)
    {
        var (kind, condition) = stmt switch
        {
            RequireStmt r => ("require", r.Condition),
            StashUntilStmt su => ("stash_until", su.Condition),
            IfStmt ifs => ("if", ifs.Condition),
            _ => throw new ArgumentException($"Unexpected guard statement {stmt.GetType().Name}.", nameof(stmt))
        };
        return new GuardEvaluation(kind, AorgSyntax.Print(condition), held, Bindings(condition, env), AorgSourceMap.Get(stmt));
    }

    private static IReadOnlyDictionary<string, string> Bindings(Expr condition, IReadOnlyDictionary<string, object?> env)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in AorgSyntax.ReferencedPaths(condition))
        {
            var root = path;
            while (root is MemberExpr m) root = m.Target;
            if (root is not IdentExpr id || !env.ContainsKey(id.Name)) continue;
            object? value;
            try { value = ExprEvaluator.Evaluate(path, env); }
            catch { continue; }
            if (value is IReadOnlyDictionary<string, object?> or IDictionary<string, object?> && path is IdentExpr) continue;
            result[AorgSyntax.Print(path)] = TraceValue.Format(value);
        }
        return result;
    }

    private static TraceState ToTraceState(WorldState ws)
    {
        var actors = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>(StringComparer.Ordinal);
        var ledger = new List<string>();
        foreach (var (an, byKey) in ws.ActorStates.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var keys = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
            foreach (var (k, inst) in byKey.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                keys[k] = inst.Fields.ToDictionary(f => f.Key, f => TraceValue.Format(f.Value), StringComparer.Ordinal);
                if (inst.EffectLedger is not null)
                    foreach (var entry in inst.EffectLedger) ledger.Add($"{an}[{k}]:{entry}");
            }
            actors[an] = keys;
        }

        // An agent activation that is still emitting (AgentTurn > 0) is internal bookkeeping, not a pending message.
        var mailbox = ws.Mailbox
            .Where(m => m.AgentTurn == 0)
            .Select(m => new MailboxEntry(m.Sender, m.Target, m.MsgType,
                m.Payload.ToDictionary(p => p.Key, p => TraceValue.Format(p.Value), StringComparer.Ordinal)))
            .ToList();

        static string Set(IEnumerable<string> items) => "{" + string.Join(", ", items.OrderBy(x => x, StringComparer.Ordinal)) + "}";
        var globals = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["roleTasks"] = Set(ws.RoleTasks.Select(a => $"{a.RoleName}@{a.ActorName}[{a.Key}].{a.TaskName}#{a.BoundHash}")),
            ["escalated"] = Set(ws.Escalations.Select(e => $"{e.Role}:{e.Key}")),
            ["timers"] = Set(ws.ActiveTimers.Select(t => $"{t.ActorName}[{t.Key}].{t.Name}{(t.IsRepeating ? "*" : "")}")),
            ["reminders"] = Set(ws.ActiveReminders.Select(t => $"{t.ActorName}[{t.Key}].{t.Name}{(t.IsRepeating ? "*" : "")}")),
            ["suspended"] = Set(ws.SuspendedTurns.Select(s => $"{s.Session.Actor.Name}[{s.Session.EntityKey}].{s.Session.Envelope.MsgType}@{s.PendingKind}:{s.PendingName}")),
            ["agentSteps"] = TraceValue.Format(ws.AgentStepCount),
            ["costUsd"] = TraceValue.Format(ws.CorrelationCostUsd),
            ["tokens"] = TraceValue.Format(ws.CorrelationTokens)
        };
        if (ws.Stash.Count > 0)
            globals["stashed"] = Set(ws.Stash.Select(s => $"{s.Message.Target}[{s.Key}] {s.Message.RenderedCore}"));
        if (ledger.Count > 0) globals["effectLedger"] = Set(ledger);
        return new TraceState(actors, mailbox, globals);
    }

    /// <summary>Structured initial state of a verify block (frame 0 of a counterexample animation).</summary>
    public static TraceState InitialTraceState(OrgSpec spec, VerifyDecl verify) =>
        ToTraceState(BuildInitialState(spec, verify, spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal)));

    /// <summary>
    /// Explains a failed report: the violated property's `.aorg` location and, for actor-scoped properties, which
    /// instance violated it in the final state and the values of the fields the predicate referenced. Uses the same
    /// evaluation as the checker's assertion check (<see cref="FindAssertionViolation"/>).
    /// Returns null for passing reports or failures that are not property violations (state/mailbox limits).
    /// </summary>
    public static ViolationExplanation? ExplainViolation(OrgSpec spec, VerifyDecl verify, VerificationReport report)
    {
        if (report.Passed) return null;
        if (report.MonitorViolation is { } monitor) return monitor;
        if (report.FailureKind == "EffectViolation")
        {
            var effect = report.ViolatedPropertyIndex is { } effectIndex
                ? verify.EffectList.ElementAtOrDefault(effectIndex)
                : verify.EffectList.FirstOrDefault(e => e.Name == report.ViolatedProperty);
            if (effect is null) return null;
            var rule = effect.Predicate is { } predicate ? AorgSyntax.Print(predicate) : $"at_most_once by {effect.KeyArgument}";
            return new ViolationExplanation(effect.Name, $"{effect.ToolName}.{effect.OpName}: {rule}", AorgSourceMap.Get(effect),
                report.CounterexampleTrace?.LastOrDefault()?.Principal, new Dictionary<string, string>());
        }
        if (report.FailureKind is not ("SafetyInvariant" or "TemporalLiveness")) return null;
        var declarations = report.FailureKind == "SafetyInvariant" ? verify.Invariants : verify.Temporals;
        var prop = report.ViolatedPropertyIndex is { } index
            ? declarations.ElementAtOrDefault(index)
            : declarations.FirstOrDefault(p => p.Name == report.ViolatedProperty);
        if (prop is null) return null;

        var final = report.CounterexampleTrace is { Count: > 0 } trace && trace[^1].Context is BfsStepContext ctx
            ? ctx.Next
            : BuildInitialState(spec, verify, spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal));

        var expression = AorgSyntax.Print(prop.Predicate);
        var location = AorgSourceMap.Get(prop);
        if (FindAssertionViolation(final, prop) is { } v)
            return new ViolationExplanation(prop.Name, expression, location,
                v.Key is null ? null : $"{prop.TargetCollection}[{v.Key}]", Bindings(prop.Predicate, v.Env));
        return new ViolationExplanation(prop.Name, expression, location, null, new Dictionary<string, string>());
    }
}
