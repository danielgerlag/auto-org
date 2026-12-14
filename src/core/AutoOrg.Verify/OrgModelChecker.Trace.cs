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
    public TraceMessage? Consumed => State is { } after ? TraceDiff.MailboxDelta(PreviousState, after).Consumed.FirstOrDefault() : null;

    /// <summary>Messages this step put into the mailbox.</summary>
    public IReadOnlyList<TraceMessage>? Sent => State is { } after ? TraceDiff.MailboxDelta(PreviousState, after).Sent : null;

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
            var handler = msgType is null ? null : actor.Handlers.FirstOrDefault(h => h.MsgType == msgType);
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

    /// <summary>Source span of a named invariant / temporal property of a verify block.</summary>
    public static SourceSpan? LocateProperty(VerifyDecl verify, string? propertyName)
    {
        if (propertyName is null) return null;
        var prop = verify.Invariants.Concat(verify.Temporals).FirstOrDefault(p => p.Name == propertyName);
        return AorgSourceMap.Get(prop);
    }
}

public static partial class OrgModelChecker
{
    /// <summary>Immutable cons-list of guard evaluations made along the current handler path (not part of the state fingerprint).</summary>
    private sealed record GuardLogEntry(
        ActorStmt Stmt,
        Expr Condition,
        string Kind,
        bool Passed,
        Dictionary<string, object?> Env,
        GuardLogEntry? Prev);

    private sealed partial class WorldState
    {
        public GuardLogEntry? GuardLog { get; set; }
    }

    private sealed class BfsStepContext(WorldState prev, WorldState next, GuardLogEntry? guards, OrgSpec spec, VerifyDecl verify) : StepTraceContext
    {
        public WorldState Next => next;
        public override TraceState? Before() => ToTraceState(prev);
        public override TraceState After() => ToTraceState(next);
        public override SourceSpan? Locate(VerificationStep step) => TraceLocator.Locate(spec, verify, step);

        public override IReadOnlyList<GuardEvaluation> Guards()
        {
            var list = new List<GuardEvaluation>();
            for (var g = guards; g is not null; g = g.Prev)
                list.Add(new GuardEvaluation(g.Kind, AorgSyntax.Print(g.Condition), g.Passed, Bindings(g.Condition, g.Env), AorgSourceMap.Get(g.Stmt)));
            list.Reverse();
            return list;
        }
    }

    private static VerificationStep AttachTraceContext(VerificationStep step, WorldState prev, WorldState next, OrgSpec spec, VerifyDecl verify)
    {
        var guards = next.GuardLog;
        next.GuardLog = null;
        return step with { Context = new BfsStepContext(prev, next, guards, spec, verify) };
    }

    private static IReadOnlyDictionary<string, string> Bindings(Expr condition, Dictionary<string, object?> env)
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
        foreach (var (an, byKey) in ws.ActorStates.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var keys = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
            foreach (var (k, fields) in byKey.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                keys[k] = fields.ToDictionary(f => f.Key, f => TraceValue.Format(f.Value), StringComparer.Ordinal);
            actors[an] = keys;
        }

        var mailbox = ws.Mailbox
            .Select(m => new TraceMessage(m.Sender, m.Target, m.MsgType,
                m.Payload.ToDictionary(p => p.Key, p => TraceValue.Format(p.Value), StringComparer.Ordinal)))
            .ToList();

        static string Set(IEnumerable<string> items) => "{" + string.Join(", ", items.OrderBy(x => x, StringComparer.Ordinal)) + "}";
        var globals = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["approvals"] = Set(ws.Approvals.Select(a => $"{a.RoleName}@{a.ActorName}[{a.Key}]#{a.BoundHash}")),
            ["escalated"] = Set(ws.EscalatedKeys),
            ["timers"] = Set(ws.ActiveTimers.Select(t => $"{t.ActorName}[{t.Key}].{t.Name}{(t.IsRepeating ? "*" : "")}")),
            ["reminders"] = Set(ws.ActiveReminders.Select(t => $"{t.ActorName}[{t.Key}].{t.Name}{(t.IsRepeating ? "*" : "")}")),
            ["suspended"] = Set(ws.SuspendedTurns.Select(s => $"{s.ActorName}[{s.Key}].{s.MsgType}@{s.PendingKind}:{s.PendingTargetName}")),
            ["agentSteps"] = TraceValue.Format(ws.AgentStepCount),
            ["costUsd"] = TraceValue.Format(ws.CorrelationCostUsd),
            ["tokens"] = TraceValue.Format(ws.CorrelationTokens)
        };
        return new TraceState(actors, mailbox, globals);
    }

    /// <summary>Structured initial state of a verify block (frame 0 of a counterexample animation).</summary>
    public static TraceState InitialTraceState(OrgSpec spec, VerifyDecl verify) =>
        ToTraceState(BuildInitialState(spec, verify, spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal)));

    /// <summary>
    /// Explains a failed report: the violated property's `.aorg` location and, for actor-scoped properties, which
    /// instance violated it in the final state and the values of the fields the predicate referenced.
    /// Returns null for passing reports or failures that are not property violations (state/mailbox limits).
    /// </summary>
    public static ViolationExplanation? ExplainViolation(OrgSpec spec, VerifyDecl verify, VerificationReport report)
    {
        if (report.Passed || report.FailureKind is not ("SafetyInvariant" or "TemporalLiveness")) return null;
        var prop = verify.Invariants.Concat(verify.Temporals).FirstOrDefault(p => p.Name == report.ViolatedProperty);
        if (prop is null) return null;

        var final = report.CounterexampleTrace is { Count: > 0 } trace && trace[^1].Context is BfsStepContext ctx
            ? ctx.Next
            : BuildInitialState(spec, verify, spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal));

        var expression = AorgSyntax.Print(prop.Predicate);
        var location = AorgSourceMap.Get(prop);
        if (prop.TargetCollection == "__global__")
        {
            var gEnv = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["correlation_cost"] = final.CorrelationCostUsd,
                ["correlation_tokens"] = final.CorrelationTokens,
                ["agent_steps"] = final.AgentStepCount
            };
            return new ViolationExplanation(prop.Name, expression, location, null, Bindings(prop.Predicate, gEnv));
        }

        if (final.ActorStates.TryGetValue(prop.TargetCollection, out var instances))
        {
            foreach (var (key, fields) in instances.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var view = new Dictionary<string, object?>(fields, StringComparer.Ordinal);
                if (!view.ContainsKey("escalated"))
                    view["escalated"] = final.EscalatedKeys.Any(e => e.EndsWith($":{key}", StringComparison.Ordinal));
                var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [prop.QuantifierVar] = view };
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(prop.Predicate, env)))
                    return new ViolationExplanation(prop.Name, expression, location, $"{prop.TargetCollection}[{key}]", Bindings(prop.Predicate, env));
            }
        }
        return new ViolationExplanation(prop.Name, expression, location, null, new Dictionary<string, string>());
    }
}
