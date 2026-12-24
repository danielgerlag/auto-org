using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Cli;

public enum ReplayVerdict { Reproduced, NotReproduced, Inconclusive }

/// <summary>One line of a replay: <c>TraceStep</c> is the 1-based counterexample step it corresponds to, or null for runtime work the trace doesn't have.</summary>
public sealed record ReplayLogEntry(int Seq, int? TraceStep, string Kind, string Detail)
{
    public override string ToString() =>
        $"#{Seq,-3} {(TraceStep is int s ? $"step {s}" : "runtime"),-8} {Kind,-10} {Detail}";
}

public sealed record CounterexampleReplayResult(
    ReplayVerdict Verdict,
    string OrgName,
    string VerifyName,
    string Property,
    string FailureKind,
    string Explanation,
    int TraceSteps,
    IReadOnlyList<int> UnmatchedTraceSteps,
    IReadOnlyList<string> Divergences,
    IReadOnlyList<ReplayLogEntry> Log)
{
    public bool Reproduced => Verdict == ReplayVerdict.Reproduced;

    public string Describe()
    {
        var sb = new StringBuilder();
        var head = Verdict switch
        {
            ReplayVerdict.Reproduced => "REPRODUCED",
            ReplayVerdict.NotReproduced => "NOT REPRODUCED",
            _ => "INCONCLUSIVE"
        };
        sb.AppendLine($"{head}: {Explanation}");
        sb.AppendLine($"Property: {Property} [{FailureKind}] in {OrgName}/{VerifyName}");
        sb.Append($"Trace steps replayed on the runtime: {TraceSteps - UnmatchedTraceSteps.Count}/{TraceSteps}");
        sb.AppendLine(UnmatchedTraceSteps.Count > 0 ? $" (not reached: {string.Join(", ", UnmatchedTraceSteps)})" : "");
        if (Divergences.Count > 0)
        {
            sb.AppendLine("Checker/runtime divergences:");
            foreach (var d in Divergences) sb.AppendLine($"  - {d}");
        }
        sb.AppendLine("Replay log:");
        foreach (var e in Log) sb.AppendLine($"  {e}");
        return sb.ToString();
    }
}

/// <summary>
/// Replays a model-checker counterexample against the real <see cref="OrgFabricEngine"/>. Agents, tools, judges,
/// externs and human roles are scripted from the trace's <see cref="TraceEvent"/>s: agents run through the runtime's
/// harness and call their real <c>emit_*</c> capability tools, actor pre-commit effects return the recorded values,
/// and approvals follow the recorded decisions. An engine delivery scheduler hook holds outbound envelopes so replay
/// delivers every message, tick, and approval in the checker's exact trace order; lasso (liveness) traces replay the
/// loop for two iterations. The verdict says whether the violated property also fails on the runtime.
/// </summary>
public static class CounterexampleReplayer
{
    /// <summary>The single correlation the replay runs in (the checker models one correlation).</summary>
    public const string CorrelationId = "aorg-counterexample";
    /// <summary>Model provider name the replay binds every model and decision tier to.</summary>
    public const string ScriptedProvider = "aorg-replay";

    public static async Task<CounterexampleReplayResult> ReplayFileAsync(string scenarioPath, CancellationToken ct = default)
    {
        var scenario = CounterexampleScenario.Load(scenarioPath);
        var (spec, note) = scenario.LoadSpec();
        return await new ReplaySession(spec, scenario, ct).RunAsync(note).ConfigureAwait(false);
    }

    public static Task<CounterexampleReplayResult> ReplayAsync(OrgSpec spec, CounterexampleScenario scenario, CancellationToken ct = default)
        => new ReplaySession(spec, scenario, ct).RunAsync(null);
}

internal sealed partial class ReplaySession
{
    private const string IdleFunctionName = "__aorg_replay_idle__";
    private const int MaxIdleCalls = 1000;
    private const int LassoLoopIterations = 2;
    private const int MaxPostTraceDrains = 64;

    private readonly OrgSpec _spec;
    private readonly CounterexampleScenario _scenario;
    private readonly CancellationToken _ct;
    private readonly NamedAssertion? _property;
    private readonly bool _propertyIsTemporal;
    private readonly double _stepCostUsd;
    private readonly int _stepTokens;
    private readonly int _maxAgentSteps;
    private readonly bool _pinAgentKeys;

    private readonly object _gate = new();
    private readonly List<ReplayLogEntry> _log = [];
    private readonly List<string> _divergences = [];
    private readonly HashSet<int> _matched = [];
    private readonly HashSet<int> _matchedExec = [];
    private readonly List<ExecStep> _execSteps = [];
    private readonly List<PendingDelivery> _pendingDeliveries = [];
    private readonly List<RoleTaskRequest> _parkedRoleTasks = [];
    private readonly List<TurnScript> _turns = [];
    private readonly List<ActivationScript> _activations = [];
    private readonly List<DispatchedEscalation> _dispatchedEscalations = [];
    private readonly Dictionary<string, double> _tunables = new(StringComparer.Ordinal);
    private readonly List<ScriptedAgentClient> _clients = [];
    private OrgFabricEngine? _engine;
    private int _agentSteps;
    private bool _inLassoLoop;
    private bool _temporalHeldInLoop;
    private string? _violation;
    // The first time the safety property could not be evaluated on runtime state (so the replay can't vouch it held).
    private string? _evaluationFailure;

    private sealed class ReplayTurnAbandonedException : Exception;

    private sealed record ExecStep(int ExecIndex, int TraceIndex, int Iteration, TraceEvent Event);

    private sealed class PendingDelivery(string target, TraceMessage message, Func<CancellationToken, Task> dispatch, bool fromRuntime)
    {
        public string Target { get; } = target;
        public TraceMessage Message { get; } = message;
        public Func<CancellationToken, Task> Dispatch { get; } = dispatch;
        public bool FromRuntime { get; } = fromRuntime;
    }

    private sealed record DispatchedEscalation(string AgentName, string? InboundKey, string? ExpectedRole, string Reason, int ExecIndex, int TraceIndex);

    public ReplaySession(OrgSpec spec, CounterexampleScenario scenario, CancellationToken ct)
    {
        _spec = spec;
        _scenario = scenario;
        _ct = ct;
        if (scenario.Tunables is { Count: > 0 })
            foreach (var (k, v) in scenario.Tunables)
                _tunables[k] = v;
        var verify = spec.Verifications.FirstOrDefault(v => v.Name == scenario.VerifyName);
        var searchOrder = verify is null ? spec.Verifications : [verify, .. spec.Verifications.Where(v => v != verify)];
        foreach (var v in searchOrder)
        {
            if (v.Responses?.Any(r => r.Name == scenario.ViolatedProperty) == true ||
                v.Precedences?.Any(p => p.Name == scenario.ViolatedProperty) == true)
            {
                _unsupportedMonitor = true;
                break;
            }
            if (v.Invariants.FirstOrDefault(i => i.Name == scenario.ViolatedProperty) is { } inv) { _property = inv; break; }
            if (v.Temporals.FirstOrDefault(i => i.Name == scenario.ViolatedProperty) is { } tmp) { _property = tmp; _propertyIsTemporal = true; break; }
        }
        _stepCostUsd = DoubleBound(verify, "AgentStepCostUsd", 0.25);
        _stepTokens = (int)DoubleBound(verify, "AgentStepTokens", 1000);
        _maxAgentSteps = (int)DoubleBound(verify, "MaxAgentSteps", VerificationDefaults.MaxAgentSteps);
        _pinAgentKeys = !(verify is not null
            && verify.Bounds.TryGetValue(OrgModelChecker.AgentKeyPinningBound, out var akp) && akp.Count > 0 && !ExprEvaluator.ToBool(akp[0]));
    }

    private static double DoubleBound(VerifyDecl? verify, string name, double fallback) =>
        verify is not null && verify.Bounds.TryGetValue(name, out var vals) && vals.Count > 0
            ? Convert.ToDouble(vals[0], CultureInfo.InvariantCulture)
            : fallback;

    private readonly bool _unsupportedMonitor;

    public async Task<CounterexampleReplayResult> RunAsync(string? specNote)
    {
        if (_unsupportedMonitor)
            return Finish(ReplayVerdict.Inconclusive, "Runtime replay does not support recurring response or precedence; use the BFS witness.");
        if (specNote is not null) Log(null, "spec", specNote);
        if (_scenario.Steps.Count == 0)
            return Finish(ReplayVerdict.Inconclusive, "The counterexample has no steps to replay.");
        if (_scenario.StepsWithoutEvent is int missing and > 0)
            return Finish(ReplayVerdict.Inconclusive,
                $"{missing} of {_scenario.Steps.Count} counterexample steps carry no replayable event; re-run `aorg verify --emit-test` with a checker that records trace events.");
        // Replay shares one correlation's budget, step cap and spend between requests; that only matters when one of
        // them is observed or the trace has more agent steps than one correlation's cap allows.
        int traceAgentSteps = _scenario.Steps.Count(s => s.Event is AgentEmitEvent or AgentEscalateEvent { Reason: "voluntary" });
        if ((_spec.Budgets.Count > 0 || _property?.TargetCollection == "__global__" || traceAgentSteps > _maxAgentSteps)
            && _scenario.Steps.Select((s, i) => (s.Event, Index: i)).FirstOrDefault(s => s.Event is AgentEmitEvent { OtherRequestsSpent: true } or AgentEscalateEvent { OtherRequestsSpent: true }) is { Event: not null } separate)
            return Finish(ReplayVerdict.Inconclusive,
                $"step {separate.Index + 1} runs an agent after another request has spent. Budgets, spend and `max_agent_steps` are per request (correlation), but replay runs every input in one correlation, so it cannot reproduce this counterexample.");

        BuildScripts();

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == OrgTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);

        var bundle = OrgBundle.Build(_spec, _scenario.SpecSource ?? "");
        var tools = _spec.Tools.Select(t => (IOrgToolAdapter)new ScriptedToolAdapter(this, t)).ToList();
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.UnsafeUnverified, BuildConfig(), tools, new ScriptedRoleTaskHandler(this),
            new ScriptedExternDispatcher(this, new ContractSatisfyingMockExternDispatcher(_spec)),
            timeProvider: new FrozenTimeProvider(),
            modelDrivers: [new ScriptedModelDriver(this)]);
        _engine = engine;
        engine.MaxAgentStepsPerCorrelation = _maxAgentSteps;
        engine.ProjectedAgentStepTokens = _stepTokens;
        engine.ProjectedAgentStepCostUsd = _stepCostUsd;
        engine.OnEnvelopeScheduled = OnEnvelopeScheduled;
        engine.OnActorTurnExecuted = OnActorTurnExecuted;
        engine.OnSignal += sig =>
        {
            if (sig.Type == "actor_state")
            {
                CheckSafety();
                CheckTemporal();
            }
        };

        for (int i = 0; i < _execSteps.Count; i++)
            await ExecuteStepAsync(_execSteps[i]).ConfigureAwait(false);
        await FinishSuspendedAsync().ConfigureAwait(false);
        if (_scenario.LoopStartIndex is null && _violation is null)
            await DrainRuntimePendingAsync().ConfigureAwait(false);
        CheckSafety();
        CheckTemporal();

        MatchAgentEscalations();
        return Conclude();
    }

    private void OnEnvelopeScheduled(OrgEnvelope env, Func<CancellationToken, Task> dispatch)
    {
        var msg = new TraceMessage(env.Sender, env.Target, env.MsgType,
            new Dictionary<string, object?>(env.Payload, StringComparer.Ordinal));
        lock (_gate)
            _pendingDeliveries.Add(new PendingDelivery(env.Target, msg, dispatch, fromRuntime: true));
    }

    private sealed class TurnScript(int execIndex, int traceIndex, string actor, string key, TraceMessage message, TurnOutcome expected)
    {
        public int ExecIndex { get; } = execIndex;
        public int TraceIndex { get; } = traceIndex;
        public List<int> ExecIndices { get; } = [execIndex];
        public List<int> TraceIndices { get; } = [traceIndex];
        public string Actor { get; } = actor;
        public string Key { get; } = key;
        public TraceMessage Message { get; } = message;
        public List<EffectResult> Effects { get; } = [];
        public List<(int EffectIndex, int SuspendedAtExec, int ResumedAtExec)> ResumePoints { get; } = [];
        public TurnOutcome Expected { get; set; } = expected;
        public int Cursor { get; set; }
        public bool Executed { get; set; }
        public string? Envelope { get; set; }
        public Task? InFlightTask { get; set; }
        public TaskCompletionSource<bool>? PausedSignal { get; set; }
        public TaskCompletionSource<bool>? ResumeGate { get; set; }
        public int? WaitingForResumeExec { get; set; }
        public string? WaitingEffectDesc { get; set; }
        public string Label => $"{Actor}[{Key}] on {Message.MsgType} from {Message.Sender}";
    }

    private sealed class ActivationScript(string agent, TraceMessage inbound)
    {
        public string Agent { get; } = agent;
        public TraceMessage Inbound { get; } = inbound;
        public List<(int ExecIndex, int TraceIndex, AgentEmitEvent Event)> Emits { get; } = [];
        public (int ExecIndex, int TraceIndex, AgentEscalateEvent Event)? Escalation { get; set; }
        public bool Open { get; set; }
        public bool Claimed { get; set; }
        public bool IsMultiStep => Emits.Count + (Escalation is not null ? 1 : 0) > 1;
        public Task? InFlightTask { get; set; }
        public TaskCompletionSource<bool>? StepDoneSignal { get; set; }
        public TaskCompletionSource<bool>? NextStepGate { get; set; }
        public int? WaitingForExec { get; set; }
    }

    private void BuildScripts()
    {
        if (_scenario.LoopStartIndex is int loopStart && loopStart >= 0 && loopStart < _scenario.Steps.Count)
        {
            for (int i = 0; i < loopStart; i++)
                _execSteps.Add(new ExecStep(_execSteps.Count, i, 0, _scenario.Steps[i].Event!));
            for (int iter = 1; iter <= LassoLoopIterations; iter++)
                for (int i = loopStart; i < _scenario.Steps.Count; i++)
                    _execSteps.Add(new ExecStep(_execSteps.Count, i, iter, _scenario.Steps[i].Event!));
        }
        else
        {
            for (int i = 0; i < _scenario.Steps.Count; i++)
                _execSteps.Add(new ExecStep(_execSteps.Count, i, 0, _scenario.Steps[i].Event!));
        }

        for (int e = 0; e < _execSteps.Count; e++)
        {
            var step = _execSteps[e];
            switch (step.Event)
            {
                case TickEvent tk:
                    if (!tk.Lost) AddTurn(e, step.TraceIndex, tk.Actor, tk.Key, TickMessage(tk), tk.Effects, tk.Outcome);
                    break;
                case ActorTurnEvent t:
                    AddTurn(e, step.TraceIndex, t.Actor, t.Key, t.Message, t.Effects, t.Outcome);
                    break;
                case ActorResumeEvent r:
                    // A resumed turn that yields again goes to the back of the checker's suspended list.
                    var parked = _turns.Where(s => s.Expected == TurnOutcome.Suspended);
                    if (r.SuspendedIndex is int index)
                        parked = parked.OrderBy(s => s.ExecIndices[^1]).Where((_, i) => i == index);
                    var suspended = parked.LastOrDefault(s => s.Actor == r.Actor && s.Key == r.Key && SameMessage(s.Message, r.Message));
                    if (suspended is null)
                    {
                        Divergence(step.TraceIndex + 1, $"resume of {r.Actor}[{r.Key}] on {r.Message.MsgType} has no suspended turn before it; replaying it as a fresh turn");
                        AddTurn(e, step.TraceIndex, r.Actor, r.Key, r.Message, r.Effects, r.Outcome);
                        break;
                    }
                    suspended.ResumePoints.Add((suspended.Effects.Count, suspended.ExecIndices[^1], e));
                    suspended.ExecIndices.Add(e);
                    suspended.TraceIndices.Add(step.TraceIndex);
                    AppendEffects(step.TraceIndex, suspended, r.Effects);
                    suspended.Expected = r.Outcome;
                    break;
                case AgentEmitEvent em:
                    var open = em.Turn > 0 ? FindOpenActivation(em.Agent, em.Inbound, em.Turn) : null;
                    if (open is null)
                    {
                        open = new ActivationScript(em.Agent, em.Inbound);
                        _activations.Add(open);
                    }
                    open.Emits.Add((e, step.TraceIndex, em));
                    open.Open = em.ActivationContinues;
                    break;
                case AgentEscalateEvent x:
                    var act = x.Turn > 0 ? FindOpenActivation(x.Agent, x.Inbound, x.Turn) : null;
                    if (act is null)
                    {
                        act = new ActivationScript(x.Agent, x.Inbound);
                        _activations.Add(act);
                    }
                    act.Escalation = (e, step.TraceIndex, x);
                    act.Open = false;
                    break;
            }
        }

        foreach (var turn in _turns)
        {
            if (turn.ResumePoints.Count == 0) continue;
            if (!IsReentrantTurn(turn))
                Divergence(turn.TraceIndex + 1, $"{turn.Label} suspends in the counterexample but is not reentrant in this spec; inputs the checker interleaved are submitted afterwards");
        }
    }

    private bool IsReentrantTurn(TurnScript turn)
    {
        var actorDecl = _spec.Actors.FirstOrDefault(a => a.Name == turn.Actor);
        return actorDecl is not null && (actorDecl.IsReentrant
            || actorDecl.Handlers.Any(h => h.MsgType == turn.Message.MsgType && h.IsReentrant));
    }

    private async Task ExecuteStepAsync(ExecStep step)
    {
        var traceStep = step.TraceIndex + 1;
        var engine = _engine!;
        if (step.Iteration >= 1) _inLassoLoop = true;
        if (step.Iteration > 1 && _scenario.LoopStartIndex == step.TraceIndex)
            Log(traceStep, "lasso", $"replaying loop steps {traceStep}..{_scenario.Steps.Count} (iteration {step.Iteration}/{LassoLoopIterations})");

        string? parkedNote = null;
        lock (_gate)
        {
            var parked = _turns.FirstOrDefault(t => t.WaitingForResumeExec is not null && t.WaitingForResumeExec != step.ExecIndex);
            if (parked is not null)
                parkedNote = $"injected while {parked.Label} waits on {parked.WaitingEffectDesc}";
        }
        if (parkedNote is not null)
            Log(traceStep, "interleave", parkedNote);

        switch (step.Event)
        {
            case WorldInputEvent w:
                lock (_gate)
                {
                    _matched.Add(step.TraceIndex);
                    _matchedExec.Add(step.ExecIndex);
                    _pendingDeliveries.Add(new PendingDelivery(
                        w.Message.Target,
                        w.Message,
                        c => engine.SubmitExternalAsync(
                            CounterexampleReplayer.CorrelationId, w.ExternalName, w.Message.Target, w.Message.MsgType,
                            new Dictionary<string, object?>(w.Message.Payload, StringComparer.Ordinal), $"replay-{step.ExecIndex + 1}", c),
                        fromRuntime: false));
                }
                Log(traceStep, "world", $"{w.ExternalName} -> {w.Message.Target}: {w.Message.MsgType}({ReplayValues.Format(w.Message.Payload)})");
                break;

            case TickEvent { Lost: true } lost:
                lock (_gate)
                {
                    _matched.Add(step.TraceIndex);
                    _matchedExec.Add(step.ExecIndex);
                }
                Log(traceStep, "tick", $"{lost.Actor}[{lost.Key}] ephemeral timer {lost.Name} lost (not fired)");
                break;

            case TickEvent tk:
                lock (_gate)
                {
                    _matched.Add(step.TraceIndex);
                    _matchedExec.Add(step.ExecIndex);
                }
                var tickMsg = TickMessage(tk);
                Log(traceStep, "tick", $"{tk.Actor}[{tk.Key}] {(tk.IsReminder ? "reminder" : "timer")} {tk.Name} fires");
                await DispatchTurnStepAsync(traceStep, step.ExecIndex, c => engine.SubmitExternalAsync(
                    CounterexampleReplayer.CorrelationId, tickMsg.Sender, tk.Actor, tickMsg.MsgType,
                    new Dictionary<string, object?>(tickMsg.Payload, StringComparer.Ordinal), $"replay-{step.ExecIndex + 1}", c)).ConfigureAwait(false);
                break;

            case ActorTurnEvent t:
                if (TakePendingDelivery(t.Actor, t.Message) is { } actorDelivery)
                    await DispatchTurnStepAsync(traceStep, step.ExecIndex, actorDelivery.Dispatch).ConfigureAwait(false);
                else
                    Divergence(traceStep, $"missing expected delivery {t.Message.MsgType} from {t.Message.Sender} to {t.Actor}[{t.Key}]");
                break;

            case ActorResumeEvent r:
                await ResumeTurnStepAsync(traceStep, step.ExecIndex, r).ConfigureAwait(false);
                break;

            case AgentEmitEvent { Turn: 0 } em:
                if (TakePendingDelivery(em.Agent, em.Inbound) is { } agentDelivery)
                    await DispatchAgentStepAsync(traceStep, step.ExecIndex, agentDelivery.Dispatch).ConfigureAwait(false);
                else
                    Divergence(traceStep, $"missing expected delivery {em.Inbound.MsgType} from {em.Inbound.Sender} to agent {em.Agent}");
                break;

            case AgentEmitEvent em:
                await AdvanceAgentStepAsync(traceStep, step.ExecIndex, em.Agent).ConfigureAwait(false);
                break;

            case AgentEscalateEvent { Turn: 0 } ex:
                if (TakePendingDelivery(ex.Agent, ex.Inbound) is { } escDelivery)
                {
                    var inboundKey = OrgStepKernel.InferCorrelationKey(
                        _spec.Messages.FirstOrDefault(m => m.Name == ex.Inbound.MsgType), ex.Inbound.Payload);
                    lock (_gate)
                        _dispatchedEscalations.Add(new DispatchedEscalation(ex.Agent, inboundKey, ex.Role, ex.Reason, step.ExecIndex, step.TraceIndex));
                    await DispatchAgentStepAsync(traceStep, step.ExecIndex, escDelivery.Dispatch).ConfigureAwait(false);
                }
                else
                {
                    Divergence(traceStep, $"missing expected delivery {ex.Inbound.MsgType} from {ex.Inbound.Sender} to agent {ex.Agent}");
                }
                break;

            case AgentEscalateEvent ex:
                await AdvanceAgentStepAsync(traceStep, step.ExecIndex, ex.Agent).ConfigureAwait(false);
                break;

            case RoleTaskEvent rt:
                HandleRoleTaskStep(step, rt);
                break;
        }

        CheckSafety();
        CheckTemporal();
        if (_propertyIsTemporal && _scenario.LoopStartIndex is not null && step.Iteration >= 1 && step.TraceIndex == _scenario.Steps.Count - 1)
        {
            if (_property is not null)
            {
                try
                {
                    var (holds, detail) = Evaluate(_property);
                    Log(null, "lasso", $"end of loop iteration {step.Iteration}/{LassoLoopIterations}: {_property.Name} is {(holds ? "true" : "false")} ({detail})");
                    if (holds) _temporalHeldInLoop = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidCastException)
                {
                    lock (_gate) _evaluationFailure ??= ex.Message;
                }
            }
        }
    }

    private async Task DispatchTurnStepAsync(int traceStep, int execIndex, Func<CancellationToken, Task> dispatch)
    {
        TurnScript? turn;
        lock (_gate) turn = _turns.FirstOrDefault(t => t.ExecIndex == execIndex);
        if (turn is not null && (turn.ResumePoints.Count > 0 || turn.Expected == TurnOutcome.Suspended) && IsReentrantTurn(turn))
        {
            var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) turn.PausedSignal = paused;
            var task = RunTurnTaskAsync(traceStep, execIndex, dispatch, turn);
            lock (_gate) turn.InFlightTask = task;
            await Task.WhenAny(paused.Task, task).WaitAsync(_ct).ConfigureAwait(false);
            if (task.IsCompleted) await task.ConfigureAwait(false);
        }
        else
        {
            await GuardedAsync(traceStep, execIndex, () => dispatch(_ct)).ConfigureAwait(false);
        }
    }

    private async Task RunTurnTaskAsync(int traceStep, int execIndex, Func<CancellationToken, Task> dispatch, TurnScript turn)
    {
        try
        {
            await GuardedAsync(traceStep, execIndex, () => dispatch(_ct)).ConfigureAwait(false);
        }
        finally
        {
            TaskCompletionSource<bool>? paused;
            lock (_gate)
            {
                paused = turn.PausedSignal;
                turn.PausedSignal = null;
            }
            paused?.TrySetResult(true);
        }
    }

    private async Task ResumeTurnStepAsync(int traceStep, int execIndex, ActorResumeEvent r)
    {
        TurnScript? suspended;
        TaskCompletionSource<bool>? gate = null;
        Task? inFlight = null;
        TaskCompletionSource<bool>? nextPaused = null;
        bool isOrphan = false;
        lock (_gate)
        {
            suspended = _turns.FirstOrDefault(t => t.WaitingForResumeExec == execIndex);
            if (suspended is not null)
            {
                gate = suspended.ResumeGate;
                suspended.ResumeGate = null;
                suspended.WaitingForResumeExec = null;
                suspended.WaitingEffectDesc = null;
                inFlight = suspended.InFlightTask;
                nextPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                suspended.PausedSignal = nextPaused;
            }
            else
            {
                isOrphan = _turns.Any(t => !t.Executed && t.ExecIndex == execIndex);
            }
        }
        if (gate is not null && inFlight is not null && nextPaused is not null)
        {
            gate.TrySetResult(true);
            await Task.WhenAny(nextPaused.Task, inFlight).WaitAsync(_ct).ConfigureAwait(false);
            if (inFlight.IsCompleted) await inFlight.ConfigureAwait(false);
            return;
        }
        if (isOrphan)
        {
            if (TakePendingDelivery(r.Actor, r.Message) is { } resumeDelivery)
                await DispatchTurnStepAsync(traceStep, execIndex, resumeDelivery.Dispatch).ConfigureAwait(false);
            else
                Divergence(traceStep, $"missing expected delivery {r.Message.MsgType} from {r.Message.Sender} to {r.Actor}[{r.Key}]");
        }
    }

    private async Task DispatchAgentStepAsync(int traceStep, int execIndex, Func<CancellationToken, Task> dispatch)
    {
        ActivationScript? act;
        lock (_gate)
            act = _activations.FirstOrDefault(a =>
                (a.Emits.Count > 0 && a.Emits[0].ExecIndex == execIndex)
                || (a.Emits.Count == 0 && a.Escalation?.ExecIndex == execIndex));
        if (act is { IsMultiStep: true })
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) act.StepDoneSignal = done;
            var task = RunActivationTaskAsync(traceStep, execIndex, dispatch, act);
            lock (_gate) act.InFlightTask = task;
            await Task.WhenAny(done.Task, task).WaitAsync(_ct).ConfigureAwait(false);
            if (task.IsCompleted) await task.ConfigureAwait(false);
        }
        else
        {
            await GuardedAsync(traceStep, execIndex, () => dispatch(_ct)).ConfigureAwait(false);
        }
    }

    private async Task RunActivationTaskAsync(int traceStep, int execIndex, Func<CancellationToken, Task> dispatch, ActivationScript act)
    {
        try
        {
            await GuardedAsync(traceStep, execIndex, () => dispatch(_ct)).ConfigureAwait(false);
        }
        finally
        {
            TaskCompletionSource<bool>? done;
            lock (_gate)
            {
                done = act.StepDoneSignal;
                act.StepDoneSignal = null;
            }
            done?.TrySetResult(true);
        }
    }

    private async Task AdvanceAgentStepAsync(int traceStep, int execIndex, string agentName)
    {
        TaskCompletionSource<bool>? gate = null;
        Task? inFlight = null;
        TaskCompletionSource<bool>? nextDone = null;
        lock (_gate)
        {
            var act = _activations.FirstOrDefault(a => a.WaitingForExec == execIndex);
            if (act is not null)
            {
                gate = act.NextStepGate;
                act.NextStepGate = null;
                act.WaitingForExec = null;
                inFlight = act.InFlightTask;
                nextDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                act.StepDoneSignal = nextDone;
            }
        }
        if (gate is not null && inFlight is not null && nextDone is not null)
        {
            gate.TrySetResult(true);
            await Task.WhenAny(nextDone.Task, inFlight).WaitAsync(_ct).ConfigureAwait(false);
            if (inFlight.IsCompleted) await inFlight.ConfigureAwait(false);
        }
        else
        {
            Divergence(traceStep, $"agent {agentName} continuation at step {traceStep} has no active suspended activation");
        }
    }

    private async Task FinishSuspendedAsync()
    {
        List<Task> tasks = [];
        lock (_gate)
        {
            foreach (var turn in _turns)
            {
                if (turn.ResumeGate is { } gate)
                {
                    turn.ResumeGate = null;
                    turn.WaitingForResumeExec = null;
                    gate.TrySetResult(false);
                }
                if (turn.InFlightTask is { IsCompleted: false } t) tasks.Add(t);
            }
            foreach (var act in _activations)
            {
                if (act.NextStepGate is { } gate)
                {
                    act.NextStepGate = null;
                    act.WaitingForExec = null;
                    gate.TrySetResult(false);
                }
                if (act.InFlightTask is { IsCompleted: false } t) tasks.Add(t);
            }
        }
        if (tasks.Count > 0)
            await Task.WhenAll(tasks).WaitAsync(_ct).ConfigureAwait(false);
    }

    private void HandleRoleTaskStep(ExecStep step, RoleTaskEvent a)
    {
        var traceStep = step.TraceIndex + 1;
        RoleTaskRequest? req;
        bool hashMismatch = false;
        lock (_gate)
        {
            int at = _parkedRoleTasks.FindIndex(p => p.ActorName == a.Actor && p.ActorKey == a.Key && p.RoleName == a.Role && p.TaskName == a.TaskName && p.BoundHash == a.BoundHash);
            if (at < 0)
            {
                at = _parkedRoleTasks.FindIndex(p => p.ActorName == a.Actor && p.ActorKey == a.Key && p.RoleName == a.Role && p.TaskName == a.TaskName);
                hashMismatch = at >= 0;
            }
            if (at < 0)
            {
                Divergence(traceStep, $"missing expected role task {a.TaskName} for {a.Role} on {a.Actor}[{a.Key}]");
                return;
            }
            req = _parkedRoleTasks[at];
            if (a.Decision == "escalate" && a.EscalatedTo is not null)
                _parkedRoleTasks[at] = req with { RoleName = a.EscalatedTo };
            else
                _parkedRoleTasks.RemoveAt(at);
            _matched.Add(step.TraceIndex);
            _matchedExec.Add(step.ExecIndex);
        }
        if (hashMismatch)
            Divergence(traceStep, $"role task {req.TaskName} for {req.RoleName} on {req.ActorName}[{req.ActorKey}] hash={req.BoundHash}: the checker bound hash {a.BoundHash}");
        Log(traceStep, "role_task", $"{a.Role} {a.Decision} {a.TaskName}{(a.EscalatedTo is null ? "" : $" -> {a.EscalatedTo}")} on {a.Actor}[{a.Key}]");
        if (a.Decision == "respond")
        {
            var actorDecl = _spec.Actors.FirstOrDefault(x => x.Name == req.ActorName);
            var payload = RoleTaskCodec.MaterializeResponsePayload(
                actorDecl, req.ActorKey, req.RoleName, $"role:{req.RoleName}", req.BoundHash,
                a.Response ?? new Dictionary<string, object?>(StringComparer.Ordinal));
            var msg = new TraceMessage(req.RoleName, req.ActorName, req.TaskName, payload);
            var engine = _engine!;
            lock (_gate)
            {
                _pendingDeliveries.Add(new PendingDelivery(
                    req.ActorName,
                    msg,
                    c => engine.SubmitExternalAsync(
                        CounterexampleReplayer.CorrelationId, req.RoleName, req.ActorName, req.TaskName,
                        payload, $"replay-{step.ExecIndex + 1}", c),
                    fromRuntime: false));
            }
        }
        else if (a.Decision == "expire")
        {
            var actorDecl = _spec.Actors.FirstOrDefault(x => x.Name == req.ActorName);
            var timeoutMsgType = OrgStepKernel.RoleTaskTimeoutMsgType(req.TaskName);
            if (actorDecl is not null && actorDecl.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutMsgType))
            {
                var tp = RoleTaskCodec.MaterializeTimeoutPayload(actorDecl, req.ActorKey, req.RoleName, req.TaskName, req.BoundHash);
                var msg = new TraceMessage(OrgStepKernel.RoleTaskTimeoutSender, req.ActorName, timeoutMsgType, tp);
                var engine = _engine!;
                lock (_gate)
                {
                    _pendingDeliveries.Add(new PendingDelivery(
                        req.ActorName,
                        msg,
                        c => engine.SubmitExternalAsync(
                            CounterexampleReplayer.CorrelationId, OrgStepKernel.RoleTaskTimeoutSender, req.ActorName, timeoutMsgType,
                            tp, $"replay-to-{step.ExecIndex + 1}", c),
                        fromRuntime: false));
                }
            }
            else
            {
                _engine!.RecordRoleTaskSlaTimeoutAsync(
                    CounterexampleReplayer.CorrelationId, req.ActorName, req.ActorKey, req.RoleName, req.TaskName, req.BoundHash, null).GetAwaiter().GetResult();
            }
        }
    }

    private PendingDelivery? TakePendingDelivery(string target, TraceMessage expected)
    {
        lock (_gate)
        {
            int idx = _pendingDeliveries.FindIndex(p => p.Target == target && SameMessage(p.Message, expected));
            if (idx < 0)
                idx = _pendingDeliveries.FindIndex(p => p.Target == target && p.Message.MsgType == expected.MsgType && p.Message.Sender == expected.Sender);
            if (idx < 0) return null;
            var picked = _pendingDeliveries[idx];
            _pendingDeliveries.RemoveAt(idx);
            return picked;
        }
    }

    private async Task DrainRuntimePendingAsync()
    {
        for (int n = 0; n < MaxPostTraceDrains && _violation is null; n++)
        {
            PendingDelivery? next;
            lock (_gate)
            {
                int idx = _pendingDeliveries.FindIndex(p => p.FromRuntime);
                if (idx < 0) break;
                next = _pendingDeliveries[idx];
                _pendingDeliveries.RemoveAt(idx);
            }
            await GuardedAsync(0, -1, () => next.Dispatch(_ct)).ConfigureAwait(false);
            CheckSafety();
        }
    }

    private ActivationScript? FindOpenActivation(string agent, TraceMessage inbound, int turn) =>
        _activations.LastOrDefault(a => a.Open && a.Emits.Count == turn && a.Agent == agent && SameMessage(a.Inbound, inbound));

    private void AddTurn(int execIndex, int traceIndex, string actor, string key, TraceMessage msg, IReadOnlyList<EffectResult> effects, TurnOutcome outcome)
    {
        var turn = new TurnScript(execIndex, traceIndex, actor, key, msg, outcome);
        AppendEffects(traceIndex, turn, effects);
        _turns.Add(turn);
    }

    private void AppendEffects(int index, TurnScript turn, IReadOnlyList<EffectResult> effects)
    {
        foreach (var e in effects)
        {
            if (e.Kind != "decision")
            {
                turn.Effects.Add(e);
                continue;
            }
            foreach (var (k, v) in e.Tunables ?? new Dictionary<string, double>())
            {
                if (_tunables.TryGetValue(k, out var prev) && prev != v)
                    Divergence(index, $"tunable {k} is {v.ToString(CultureInfo.InvariantCulture)} here but {prev.ToString(CultureInfo.InvariantCulture)} earlier; the runtime has one tunable assignment, keeping the first");
                else
                    _tunables[k] = v;
            }
        }
    }

    private TraceMessage TickMessage(TickEvent tk)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_spec.Actors.FirstOrDefault(a => a.Name == tk.Actor)?.KeyBy is { } keyField && tk.Key != OrgStepKernel.SingletonKey)
            payload[keyField.Name] = tk.Key;
        return tk.IsReminder
            ? new TraceMessage(OrgStepKernel.ReminderSender, tk.Actor, OrgStepKernel.ReminderMsgType(tk.Name), payload)
            : new TraceMessage(OrgStepKernel.TimerSender, tk.Actor, OrgStepKernel.TimerMsgType(tk.Name), payload);
    }

    private static bool SameMessage(TraceMessage a, TraceMessage b) =>
        a.MsgType == b.MsgType && a.Sender == b.Sender && ReplayValues.Canonical(a.Payload) == ReplayValues.Canonical(b.Payload);

    private OrgRuntimeConfig BuildConfig()
    {
        // The checker charges each agent emit AgentStepCostUsd for AgentStepTokens; price the scripted tiers to match.
        double inputUsdPer1M = _stepTokens > 0 ? _stepCostUsd / _stepTokens * 1_000_000.0 : 0.0;
        var modelTiers = _spec.Agents.Select(a => a.ModelTier).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal)
            .ToDictionary(t => t, _ => new ModelTierBinding("scripted", Provider: CounterexampleReplayer.ScriptedProvider, InputUsdPer1M: inputUsdPer1M), StringComparer.Ordinal);
        var decisionTiers = _spec.Judges.Select(j => j.DecisionTier).Distinct(StringComparer.Ordinal)
            .ToDictionary(t => t, _ => new DecisionTierBinding("scripted", "", CounterexampleReplayer.ScriptedProvider), StringComparer.Ordinal);
        if (_tunables.Count > 0)
            Log(null, "tunables", string.Join(", ", _tunables.Select(kv => $"{kv.Key}={kv.Value.ToString(CultureInfo.InvariantCulture)}")));
        return new OrgRuntimeConfig(modelTiers, decisionTiers, TunableOverrides: _tunables.Count > 0 ? _tunables : null)
        {
            PinAgentCorrelationKeys = _pinAgentKeys
        };
    }

    private async Task GuardedAsync(int step, int execIndex, Func<Task> submit)
    {
        try
        {
            await submit().ConfigureAwait(false);
        }
        catch (ReplayTurnAbandonedException)
        {
            // A reentrant turn that suspended in the trace and never resumed: remaining steps already ran while it waited.
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
        {
            if (ex is OrgSecurityViolationException && IsLiveGuardFor(_property, ex.Message))
            {
                RecordViolation($"the runtime's live invariant guard rolled back the violating turn ({ex.Message}); the rest of the cascade started by step {step} was abandoned");
                return;
            }
            if (ex is OrgSecurityViolationException && ex.Message.Contains("ACL Deny", StringComparison.Ordinal))
            {
                TurnScript? dropped;
                lock (_gate)
                {
                    dropped = _turns.FirstOrDefault(t => !t.Executed && t.Expected == TurnOutcome.Dropped && t.ExecIndex == execIndex)
                        ?? _turns.FirstOrDefault(t => !t.Executed && t.Expected == TurnOutcome.Dropped
                            && ex.Message.Contains($"'{t.Actor}'", StringComparison.Ordinal) && ex.Message.Contains($"'{t.Message.MsgType}'", StringComparison.Ordinal));
                    if (dropped is not null)
                    {
                        dropped.Executed = true;
                        _matched.UnionWith(dropped.TraceIndices);
                        _matchedExec.UnionWith(dropped.ExecIndices);
                    }
                }
                if (dropped is not null)
                {
                    Log(dropped.TraceIndex + 1, "actor", $"{dropped.Actor}[{dropped.Key}] on {dropped.Message.MsgType} from {dropped.Message.Sender} -> Dropped (ACL deny)");
                    return;
                }
            }
            Divergence(step > 0 ? step : null, $"runtime raised {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnActorTurnExecuted(string corrId, string actor, string key, string msgType, string outcome)
    {
        var id = TurnIdentity.Current();
        TurnScript? turn;
        string? mismatch = null;
        lock (_gate)
        {
            turn = id.Envelope is not null ? _turns.FirstOrDefault(t => !t.Executed && t.Envelope == id.Envelope) : null;
            turn ??= _turns
                .Where(t => !t.Executed && t.Envelope is null && t.Actor == actor && KeyMatches(t, key) && t.Message.MsgType == msgType
                    && (id.Sender is null || t.Message.Sender == id.Sender))
                .OrderBy(t => t.Effects.Count == 0 ? 0 : 1)
                .ThenBy(t => t.ExecIndex)
                .FirstOrDefault();
            if (turn is not null)
            {
                turn.Executed = true;
                _matched.UnionWith(turn.TraceIndices);
                _matchedExec.UnionWith(turn.ExecIndices);
                var expected = turn.Expected switch
                {
                    TurnOutcome.Committed => nameof(Committed),
                    TurnOutcome.GuardBlocked => nameof(GuardBlocked),
                    _ => turn.Expected.ToString()
                };
                if (expected != outcome && outcome != nameof(ContractViolation))
                    mismatch = $"{turn.Label}: checker outcome {turn.Expected}, runtime outcome {outcome}";
                else if (turn.Cursor < turn.Effects.Count)
                    mismatch = $"{turn.Label}: runtime asked for {turn.Cursor} of the {turn.Effects.Count} recorded pre-commit effects";
            }
        }
        var sender = id.Sender is null ? "" : $" from {id.Sender}";
        if (turn is null)
        {
            Log(null, "actor", $"{actor}[{key}] on {msgType}{sender} -> {outcome} (not in the counterexample)");
            return;
        }
        Log(turn.TraceIndex + 1, "actor", $"{actor}[{key}] on {msgType}{sender} -> {outcome}");
        if (mismatch is not null) Divergence(turn.TraceIndex + 1, mismatch);
    }

    private bool KeyMatches(TurnScript turn, string runtimeKey) =>
        turn.Key == runtimeKey
        || (_spec.Actors.FirstOrDefault(a => a.Name == turn.Actor)?.IsStateless ?? false);

    /// <summary>Answers a pre-commit effect for the actor turn running on this async flow with the value the trace recorded.</summary>
    internal async Task<object?> ServeEffectAsync(string kind, string name, string? callerActor, Func<Task<object?>> fallback)
    {
        var id = TurnIdentity.Current();
        TurnScript? turn;
        EffectResult? effect = null;
        TaskCompletionSource<bool>? pauseSignal = null;
        TaskCompletionSource<bool>? resumeGate = null;
        bool abandonAfterWait = false;
        string? mismatch = null;
        lock (_gate)
        {
            turn = id.Envelope is not null ? _turns.FirstOrDefault(t => !t.Executed && t.Envelope == id.Envelope) : null;
            if (turn is null)
            {
                var actor = id.Actor ?? callerActor;
                turn = _turns
                    .Where(t => !t.Executed && t.Envelope is null
                        && ((t.Cursor < t.Effects.Count && EffectMatches(t.Effects[t.Cursor], kind, name))
                            || (t.Expected == TurnOutcome.Suspended && t.ResumePoints.Count == 0 && t.Cursor == t.Effects.Count))
                        && (actor is null || t.Actor == actor)
                        && (id.Key is null || KeyMatches(t, id.Key))
                        && (id.MsgType is null || t.Message.MsgType == id.MsgType)
                        && (id.Sender is null || t.Message.Sender == id.Sender))
                    .OrderBy(t => t.Cursor > 0 ? 0 : 1)
                    .ThenBy(t => t.ExecIndex)
                    .FirstOrDefault();
                if (turn is not null && id.Envelope is not null) turn.Envelope = id.Envelope;
            }
            if (turn is not null && turn.Expected == TurnOutcome.Suspended && turn.ResumePoints.Count == 0 && turn.Cursor == turn.Effects.Count)
            {
                turn.Executed = true;
                _matched.UnionWith(turn.TraceIndices);
                _matchedExec.UnionWith(turn.ExecIndices);
                abandonAfterWait = true;
                if (IsReentrantTurn(turn))
                {
                    resumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    turn.ResumeGate = resumeGate;
                    turn.WaitingForResumeExec = -1;
                    turn.WaitingEffectDesc = $"{kind} {name}";
                    pauseSignal = turn.PausedSignal;
                    turn.PausedSignal = null;
                }
            }
            else if (turn is not null && turn.Cursor < turn.Effects.Count && EffectMatches(turn.Effects[turn.Cursor], kind, name))
            {
                var at = turn.Cursor++;
                effect = turn.Effects[at];
                int rpIdx = turn.ResumePoints.FindIndex(rp => rp.EffectIndex == at);
                if (rpIdx >= 0)
                {
                    var rp = turn.ResumePoints[rpIdx];
                    turn.ResumePoints.RemoveAt(rpIdx);
                    if (IsReentrantTurn(turn))
                    {
                        resumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        turn.ResumeGate = resumeGate;
                        turn.WaitingForResumeExec = rp.ResumedAtExec;
                        turn.WaitingEffectDesc = $"{kind} {name}";
                        pauseSignal = turn.PausedSignal;
                        turn.PausedSignal = null;
                    }
                }
            }
            else if (turn is not null)
            {
                mismatch = turn.Cursor < turn.Effects.Count
                    ? $"{turn.Label}: runtime asked for {kind} {name}, the checker recorded {turn.Effects[turn.Cursor].Kind} {turn.Effects[turn.Cursor].Name}"
                    : $"{turn.Label}: runtime asked for {kind} {name} after all {turn.Effects.Count} recorded effects";
            }
        }

        var where = id.Actor is not null ? $"{id.Actor}[{id.Key}] on {id.MsgType}" : callerActor ?? "?";
        if (abandonAfterWait)
        {
            pauseSignal?.TrySetResult(true);
            if (resumeGate is not null)
                await resumeGate.Task.WaitAsync(_ct).ConfigureAwait(false);
            CheckSafety();
            CheckTemporal();
            throw new ReplayTurnAbandonedException();
        }
        if (effect is null)
        {
            if (mismatch is not null) Divergence(turn!.TraceIndex + 1, mismatch);
            var value = await fallback().ConfigureAwait(false);
            Log(turn is null ? null : turn.TraceIndex + 1, "effect", $"{where}: {kind} {name} => {ReplayValues.FormatValue(value)} (not recorded; runtime default)");
            return value;
        }

        if (resumeGate is not null)
        {
            pauseSignal?.TrySetResult(true);
            bool shouldResume = await resumeGate.Task.WaitAsync(_ct).ConfigureAwait(false);
            if (!shouldResume) throw new ReplayTurnAbandonedException();
        }
        Log(turn!.TraceIndex + 1, "effect", $"{where}: {kind} {name} => {ReplayValues.FormatValue(effect.Value)}");
        return effect.Value;
    }

    private static bool EffectMatches(EffectResult e, string kind, string name) =>
        string.Equals(e.Kind, kind, StringComparison.Ordinal) && string.Equals(e.Name, name, StringComparison.Ordinal);

    internal RoleTaskResponse ParkRoleTask(RoleTaskRequest req)
    {
        lock (_gate) _parkedRoleTasks.Add(req);
        return new RoleTaskResponse(new Dictionary<string, object?>(StringComparer.Ordinal), "aorg-replay", TimedOut: false, Reason: "parked for trace-ordered role task") { Parked = true };
    }

    private sealed record AgentAction(string Kind, string? Function = null, IDictionary<string, object?>? Args = null, int ExecIndex = -1, int TraceIndex = -1, AgentEmitEvent? Emit = null);

    private ActivationScript? ClaimActivation(AgentDecl agent, string? msgType, IReadOnlyDictionary<string, object?>? payload)
    {
        ActivationScript? chosen;
        bool approximate;
        lock (_gate)
        {
            var candidates = _activations.Where(a => !a.Claimed && a.Agent == agent.Name && (msgType is null || a.Inbound.MsgType == msgType)).ToList();
            var exact = payload is null ? null
                : candidates.FirstOrDefault(a => ReplayValues.Canonical(a.Inbound.Payload) == ReplayValues.Canonical(payload));
            chosen = exact ?? candidates.FirstOrDefault();
            approximate = chosen is not null && exact is null;
            if (chosen is not null) chosen.Claimed = true;
        }
        var inbound = $"{agent.Name} on {msgType ?? "?"}({(payload is null ? "?" : ReplayValues.Format(payload))})";
        if (chosen is null)
            Log(null, "agent", $"{inbound}: activation not in the counterexample, scripted agent ends without emitting");
        else if (approximate)
            Divergence(StartIndex(chosen) + 1, $"{inbound}: the checker's activation saw {chosen.Inbound.MsgType}({ReplayValues.Format(chosen.Inbound.Payload)}); following its script anyway");
        return chosen;
    }

    private static int StartIndex(ActivationScript a) =>
        a.Emits.Count > 0 ? a.Emits[0].TraceIndex : a.Escalation?.TraceIndex ?? -1;

    private List<AgentAction> PlanActivation(AgentDecl agent, ActivationScript? script)
    {
        var plan = new List<AgentAction>();
        if (script is null) return plan;
        foreach (var (execIndex, traceIndex, emit) in script.Emits.OrderBy(e => e.Event.Turn))
        {
            plan.AddRange(ToolSpend(agent, execIndex, traceIndex, emit.ToolSpendUsd));
            var args = emit.Emitted.Payload.ToDictionary(kv => kv.Key, kv => (object?)ToJsonArgument(kv.Value), StringComparer.Ordinal);
            plan.Add(new AgentAction("emit", $"emit_{emit.Emitted.MsgType}_to_{emit.Emitted.Target}", args, execIndex, traceIndex, emit));
        }
        if (script.Escalation is { } esc)
        {
            if (script.Emits.Count > 0 && esc.Event.Reason == "voluntary")
                Divergence(esc.TraceIndex + 1, $"{agent.Name} escalates after emitting; the runtime only escalates an activation that never emitted");
            var reason = esc.Event.Reason;
            if (reason == "voluntary" && script.Emits.Count == 0)
            {
                // The activation's model calls are paid even though it ends without emitting. If its tool calls use every
                // turn, the last one carries the step's usage and the harness's turn cap ends the activation.
                var spends = ToolSpend(agent, esc.ExecIndex, esc.TraceIndex, esc.Event.ToolSpendUsd, escalation: true).ToList();
                if (spends.Count >= agent.MaxTurns)
                    spends[^1] = spends[^1] with { Kind = "paid_spend" };
                else
                    spends.Add(new AgentAction("paid_end", ExecIndex: esc.ExecIndex, TraceIndex: esc.TraceIndex));
                plan.AddRange(spends);
                return plan;
            }
            plan.Add(reason switch
            {
                "max_agent_steps" when script.Emits.Count > 0 => new AgentAction("step_cap_continuation", ExecIndex: esc.ExecIndex, TraceIndex: esc.TraceIndex),
                "max_agent_steps" => new AgentAction("idle", ExecIndex: esc.ExecIndex, TraceIndex: esc.TraceIndex),
                _ when reason.StartsWith("budget:", StringComparison.Ordinal) => new AgentAction("budget_continuation", ExecIndex: esc.ExecIndex, TraceIndex: esc.TraceIndex),
                _ => new AgentAction("end", ExecIndex: esc.ExecIndex, TraceIndex: esc.TraceIndex)
            });
        }
        return plan;
    }

    private IEnumerable<AgentAction> ToolSpend(AgentDecl agent, int execIndex, int traceIndex, double spendUsd, bool escalation = false)
    {
        if (spendUsd == 0) yield break;
        var calls = OrgModelChecker.ResolveAgentToolSpend(agent, _spec, spendUsd, escalation);
        if (calls is null)
        {
            Divergence(traceIndex + 1, $"{agent.Name} cannot reproduce ${spendUsd.ToString(CultureInfo.InvariantCulture)} with its allowed priced tools within max_turns");
            yield break;
        }
        foreach (var (tool, op) in calls)
        {
            var args = op.Params.ToDictionary(p => p.Name, p => (object?)ToJsonArgument(p.TypeName switch
            {
                "Int" => 0,
                "Float" => 0.0,
                "Bool" => false,
                _ => ""
            }), StringComparer.Ordinal);
            yield return new AgentAction("spend", $"{tool.Replace('.', '_')}_{op.Name}", args, execIndex, traceIndex);
        }
    }

    private static JsonElement ToJsonArgument(object? value) => value switch
    {
        ISet<string> set => JsonSerializer.SerializeToElement(set.Order(StringComparer.Ordinal).ToArray()),
        _ => JsonSerializer.SerializeToElement(value)
    };

    /// <summary>A voluntary escalation is a paid agent step, like an emit.</summary>
    private void OnPaidEscalationStep()
    {
        lock (_gate) _agentSteps++;
    }

    private void OnAgentEmitResult(ScriptedAgentClient client, AgentAction action, object? result)
    {
        var text = result?.ToString() ?? "";
        if (text.StartsWith("Queued", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                _agentSteps++;
                _matched.Add(action.TraceIndex);
                if (action.ExecIndex >= 0) _matchedExec.Add(action.ExecIndex);
            }
            var e = action.Emit!;
            Log(action.TraceIndex + 1, "agent", $"{e.Agent} emits {e.Emitted.MsgType}({ReplayValues.Format(e.Emitted.Payload)}) -> {e.Emitted.Target}");
            CheckSafety();
            CheckTemporal();
        }
        else
        {
            if (text.StartsWith("MAX_AGENT_STEPS", StringComparison.Ordinal) || text.StartsWith("BUDGET_EXCEEDED", StringComparison.Ordinal))
                client.HitRuntimeCap = true;
            Divergence(action.TraceIndex + 1, $"{client.Agent.Name}: runtime refused {action.Function}: {text}");
        }
    }

    /// <summary>
    /// Marks scripted agent escalations as reproduced when the runtime escalated that activation (either via
    /// pre-dispatch <c>MaxAgentSteps</c>/budget checks or via the harness).
    /// </summary>
    private void MatchAgentEscalations()
    {
        var corrEscalations = RuntimeEscalations().Where(e => e.Scope == CounterexampleReplayer.CorrelationId).ToList();
        var budget = _engine!.Budgets.GetSnapshot(CounterexampleReplayer.CorrelationId);
        var checkedExecs = new HashSet<int>();

        void CheckEscalation(string agentName, int execIndex, int traceIndex, string? expectedRole, string reason)
        {
            if (!checkedExecs.Add(execIndex)) return;
            var agent = _spec.Agents.FirstOrDefault(a => a.Name == agentName);
            var role = expectedRole ?? (reason.StartsWith("budget:", StringComparison.Ordinal) ? null : agent?.EscalatesToRole);
            var seen = role is null ? null : corrEscalations.FirstOrDefault(e => e.Role == role);
            bool happened = role is null ? budget.Breached : seen is not null;
            if (happened)
            {
                lock (_gate)
                {
                    _matched.Add(traceIndex);
                    _matchedExec.Add(execIndex);
                }
                var how = seen is { } s ? $"runtime escalated to {s.Role} ({s.Reason})" : $"runtime halted on budget {budget.BreachedBudgetName}";
                Log(traceIndex + 1, "agent", $"{agentName} escalation ({reason}) reproduced: {how}");
            }
            else
            {
                Divergence(traceIndex + 1, $"{agentName} should escalate ({reason}{(role is null ? "" : $" -> {role}")}) but the runtime recorded no such escalation");
            }
        }

        foreach (var esc in _dispatchedEscalations)
            CheckEscalation(esc.AgentName, esc.ExecIndex, esc.TraceIndex, esc.ExpectedRole, esc.Reason);

        foreach (var client in _clients)
        {
            if (client.Script?.Escalation is not { } esc) continue;
            if (client.EmitsAccepted > 0 && esc.Event.Reason == "voluntary") continue;
            CheckEscalation(client.Agent.Name, esc.ExecIndex, esc.TraceIndex, esc.Event.Role, esc.Event.Reason);
        }
    }

    private sealed record RuntimeEscalation(string Role, string Scope, string Reason);

    private List<RuntimeEscalation> RuntimeEscalations() => _engine!.Escalations
        .Select(e => e.Split(':', 3))
        .Where(p => p.Length >= 2)
        .Select(p => new RuntimeEscalation(p[0], p[1], p.Length > 2 ? p[2] : ""))
        .ToList();

    /// <summary>
    /// Actor escalations and rejections carry the actor key. Agent and budget escalations carry replay's synthetic
    /// correlation ID, so use the checker's inbound key inference to recover the instance key.
    /// </summary>
    private HashSet<string> EscalatedKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var escalations = RuntimeEscalations();
        foreach (var e in escalations.Where(e => e.Scope != CounterexampleReplayer.CorrelationId))
            keys.Add(e.Scope);
        var corrRoles = escalations.Where(e => e.Scope == CounterexampleReplayer.CorrelationId).Select(e => e.Role).ToHashSet(StringComparer.Ordinal);
        if (corrRoles.Count == 0) return keys;
        lock (_gate)
        {
            foreach (var esc in _dispatchedEscalations)
            {
                if (esc.InboundKey is not { } key) continue;
                var agentRole = _spec.Agents.FirstOrDefault(a => a.Name == esc.AgentName)?.EscalatesToRole;
                if ((agentRole is not null && corrRoles.Contains(agentRole))
                    || (esc.ExpectedRole is not null && corrRoles.Contains(esc.ExpectedRole)))
                    keys.Add(key);
            }
            foreach (var client in _clients)
            {
                if (client.InboundKey is not { } key) continue;
                var esc = client.Script?.Escalation;
                if (client.EmitsAccepted != 0 && esc is null && !client.HitRuntimeCap) continue;
                var budgetRole = esc?.Event.Role;
                if (corrRoles.Contains(client.Agent.EscalatesToRole) || (budgetRole is not null && corrRoles.Contains(budgetRole)))
                    keys.Add(key);
            }
        }
        return keys;
    }

    private (bool Holds, string Detail) Evaluate(NamedAssertion a)
    {
        var engine = _engine!;
        if (a.TargetCollection == "__global__")
        {
            var snap = engine.Budgets.GetSnapshot(CounterexampleReplayer.CorrelationId);
            int steps;
            lock (_gate) steps = _agentSteps;
            var genv = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["correlation_cost"] = snap.TotalUsd,
                ["correlation_tokens"] = snap.TotalTokens,
                ["agent_steps"] = steps
            };
            return (ExprEvaluator.ToBool(ExprEvaluator.Evaluate(a.Predicate, genv)), $"correlation_cost={snap.TotalUsd.ToString(CultureInfo.InvariantCulture)}, correlation_tokens={snap.TotalTokens}, agent_steps={steps}");
        }
        if (!engine.GetAllActorStates().TryGetValue(a.TargetCollection, out var instances) || instances.Count == 0)
            return (true, $"no {a.TargetCollection} instances");
        var escalated = EscalatedKeys();
        foreach (var (key, fields) in instances)
        {
            var view = fields.ToDictionary(
                kv => kv.Key,
                kv => kv.Value is string[] set ? new HashSet<string>(set, StringComparer.Ordinal) : kv.Value,
                StringComparer.Ordinal);
            view.TryAdd("escalated", escalated.Contains(key));
            var env = new Dictionary<string, object?>(StringComparer.Ordinal) { [a.QuantifierVar] = view };
            if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(a.Predicate, env)))
                return (false, $"{a.TargetCollection}[{key}] {{{ReplayValues.Format(view)}}}");
        }
        return (true, $"all {instances.Count} {a.TargetCollection} instance(s) satisfy it");
    }

    /// <summary>
    /// The kernel re-checks every actor invariant before committing a turn and rejects the turn with
    /// <c>INVARIANT_VIOLATION</c> naming the invariant; on the runtime that rejection is how the violation shows up.
    /// </summary>
    private static bool IsLiveGuardFor(NamedAssertion? property, string message) =>
        property is not null
        && message.StartsWith("INVARIANT_VIOLATION:", StringComparison.Ordinal)
        && message.Contains($"'{property.Name}'", StringComparison.Ordinal);

    private void RecordViolation(string detail)
    {
        lock (_gate)
        {
            if (_violation is not null) return;
            _violation = detail;
        }
        Log(null, "VIOLATION", $"{_property!.Name}: {detail}");
    }

    private void CheckSafety()
    {
        if (_property is null || _propertyIsTemporal || _engine is null) return;
        lock (_gate)
            if (_violation is not null) return;
        (bool Holds, string Detail) result;
        try { result = Evaluate(_property); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidCastException)
        {
            lock (_gate) _evaluationFailure ??= ex.Message;
            Divergence(null, $"could not evaluate {_property.Name} on runtime state: {ex.Message}");
            return;
        }
        if (!result.Holds) RecordViolation($"runtime state {result.Detail}");
    }

    private void CheckTemporal()
    {
        if (!_propertyIsTemporal || _property is null || _engine is null || !_inLassoLoop) return;
        lock (_gate)
            if (_temporalHeldInLoop) return;
        try
        {
            var (holds, detail) = Evaluate(_property);
            if (holds)
            {
                lock (_gate) _temporalHeldInLoop = true;
                Log(null, "lasso", $"{_property.Name} held during loop ({detail})");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidCastException)
        {
            lock (_gate) _evaluationFailure ??= ex.Message;
        }
    }

    private CounterexampleReplayResult Conclude()
    {
        int matched;
        lock (_gate) matched = _matched.Count;
        var progress = $"{matched}/{_scenario.Steps.Count} trace steps replayed";
        if (_property is null)
        {
            return _scenario.FailureKind is "SafetyInvariant" or "TemporalLiveness"
                ? Finish(ReplayVerdict.Inconclusive, $"`{_scenario.ViolatedProperty}` is no longer declared in verify `{_scenario.VerifyName}`, so there is nothing to check ({progress}).")
                : Finish(ReplayVerdict.Inconclusive, $"{_scenario.FailureKind} is a bound of the model checker, not a runtime property; nothing to check on the runtime ({progress}).");
        }

        if (!_propertyIsTemporal)
        {
            if (_violation is not null)
                return Finish(ReplayVerdict.Reproduced, $"invariant `{_property.Name}` fails on the runtime: {_violation} ({progress}).");
            return _evaluationFailure is not null
                ? Finish(ReplayVerdict.Inconclusive, $"could not evaluate `{_property.Name}` on runtime state: {_evaluationFailure} ({progress}).")
                : Finish(ReplayVerdict.NotReproduced, $"invariant `{_property.Name}` held in every runtime state observed during the replay ({progress}).");
        }

        (bool Holds, string Detail) end;
        try { end = Evaluate(_property); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidCastException)
        {
            return Finish(ReplayVerdict.Inconclusive, $"could not evaluate `{_property.Name}` on runtime state: {ex.Message} ({progress}).");
        }
        int completedLassoIterations = 0;
        if (_scenario.LoopStartIndex is not null)
        {
            lock (_gate)
            {
                for (int iter = 1; iter <= LassoLoopIterations; iter++)
                {
                    var iterSteps = _execSteps.Where(s => s.Iteration == iter).ToList();
                    if (iterSteps.Count > 0 && iterSteps.All(s => _matchedExec.Contains(s.ExecIndex)))
                        completedLassoIterations++;
                }
            }
        }
        var lasso = _scenario.LoopStartIndex is int loop
            ? $" The checker's witness loops back to step {loop + 1}; the replay ran the loop {completedLassoIterations} time(s)."
            : "";
        bool holds = end.Holds || _temporalHeldInLoop;
        Log(null, "check", $"{_property.Name} at end of replay: {(holds ? "holds" : "false")} ({end.Detail})");
        if (holds)
            return Finish(ReplayVerdict.NotReproduced, $"temporal `{_property.Name}` held during or at the end of the replay ({progress}).{lasso}");
        if (_scenario.LoopStartIndex is not null && completedLassoIterations < LassoLoopIterations)
            return Finish(ReplayVerdict.Inconclusive, $"lasso loop only completed {completedLassoIterations}/{LassoLoopIterations} iteration(s) on the runtime ({progress}).{lasso}");
        return Finish(ReplayVerdict.Reproduced, $"temporal `{_property.Name}` remained false across the replay: {end.Detail} ({progress}).{lasso}");
    }

    private CounterexampleReplayResult Finish(ReplayVerdict verdict, string explanation)
    {
        lock (_gate)
        {
            var unmatched = Enumerable.Range(0, _scenario.Steps.Count).Where(i => !_matched.Contains(i)).Select(i => i + 1).ToList();
            return new CounterexampleReplayResult(verdict, _scenario.OrgName, _scenario.VerifyName, _scenario.ViolatedProperty,
                _scenario.FailureKind, explanation, _scenario.Steps.Count, unmatched, _divergences.ToList(), _log.ToList());
        }
    }

    private void Log(int? step, string kind, string detail)
    {
        lock (_gate) _log.Add(new ReplayLogEntry(_log.Count + 1, step, kind, detail));
    }

    private void Divergence(int? step, string detail)
    {
        lock (_gate)
        {
            _divergences.Add(step is int s ? $"step {s}: {detail}" : detail);
            _log.Add(new ReplayLogEntry(_log.Count + 1, step, "divergence", detail));
        }
    }

    /// <summary>The actor turn the current async flow belongs to, from the runtime's <c>org.turn</c> span.</summary>
    private readonly record struct TurnIdentity(string? Actor, string? Key, string? MsgType, string? Sender, string? Envelope)
    {
        public static TurnIdentity Current()
        {
            for (var a = Activity.Current; a is not null; a = a.Parent)
            {
                if (a.OperationName == "org.turn" && a.Source.Name == OrgTelemetry.ActivitySourceName)
                    return new TurnIdentity(Tag(a, "org.actor"), Tag(a, "org.key"), Tag(a, "org.msg_type"), Tag(a, "org.sender"), Tag(a, "org.envelope_id"));
            }
            return default;
        }

        private static string? Tag(Activity a, string name) => a.GetTagItem(name)?.ToString();
    }

    private sealed class ScriptedToolAdapter(ReplaySession session, ToolDecl decl) : IOrgToolAdapter
    {
        private readonly RecordingMockToolAdapter _defaults = new(decl, recordCalls: false);
        public string ToolName => decl.Name;

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            // Post-commit outbox calls and agent tool calls aren't checker effects; only actor pre-commit calls are scripted.
            bool preCommit = ctx.IdempotencyKey is null && !session._spec.Agents.Any(a => a.Name == ctx.CallerPrincipal);
            return preCommit
                ? session.ServeEffectAsync("tool", $"{decl.Name}.{opName}", ctx.CallerPrincipal, () => _defaults.InvokeAsync(opName, ctx, args, ct))
                : _defaults.InvokeAsync(opName, ctx, args, ct);
        }
    }

    private sealed class ScriptedExternDispatcher(ReplaySession session, IOrgExternDispatcher defaults) : IOrgExternDispatcher
    {
        public Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => session.ServeEffectAsync("extern", externName, ctx.CallerPrincipal, () => defaults.InvokeAsync(externName, ctx, args, ct));
    }

    private sealed class ScriptedRoleTaskHandler(ReplaySession session) : IRoleTaskHandler
    {
        public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
            => Task.FromResult(session.ParkRoleTask(request));
    }

    private sealed class ScriptedModelDriver(ReplaySession session) : IOrgModelDriver
    {
        public string Name => CounterexampleReplayer.ScriptedProvider;
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier) => string.Equals(tier.Provider, Name, StringComparison.OrdinalIgnoreCase);
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
        {
            var value = await session.ServeEffectAsync("judge", judge.Name, null, () => Task.FromResult<object?>(UncertainCell(judge))).ConfigureAwait(false);
            var cell = value switch
            {
                Dictionary<string, object?> d => d,
                IReadOnlyDictionary<string, object?> r => new Dictionary<string, object?>(r, StringComparer.Ordinal),
                _ => throw new InvalidOperationException($"Recorded judge {judge.Name} value is not a judgment cell: {ReplayValues.FormatValue(value)}")
            };
            return new JudgeExecutionResult(cell, 0, 0, 0, "replayed judgment");
        }

        /// <summary>What a runtime judge driver returns when its provider fails.</summary>
        private static Dictionary<string, object?> UncertainCell(JudgeDecl judge)
        {
            var cell = new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = "Uncertain" };
            foreach (var q in judge.Questions)
            {
                cell[q.Name] = q switch
                {
                    NoulQuestion => 0.5,
                    ChoiceQuestion cq => new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = cq.Options.Keys.First(), ["confidence"] = 0.0 },
                    ScoreQuestion => new Dictionary<string, object?>(StringComparer.Ordinal) { ["score"] = 0.0, ["confidence"] = 0.0 },
                    _ => null
                };
            }
            return cell;
        }

        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
        {
            var client = new ScriptedAgentClient(session, request.Agent);
            lock (session._gate) session._clients.Add(client);
            var tools = request.Tools
                .Select(t => t is AIFunction f && f.Name.StartsWith("emit_", StringComparison.Ordinal)
                    ? new ObservedFunction(f, result => client.OnEmitResult(result))
                    : t)
                .ToList();
            var agent = new ChatClientAgent(request.Wrap(client), instructions: request.Instructions, name: request.Agent.Name, tools: tools);
            return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
        }
    }

    private sealed class ObservedFunction(AIFunction inner, Action<object?> onResult) : AIFunction
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override JsonElement JsonSchema => inner.JsonSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var result = await inner.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
            onResult(result);
            return result;
        }
    }

    /// <summary>
    /// A model that plays one agent activation from the trace: one tool call per model turn (tool spend, then each
    /// emit), then finishes. Escalations end without emitting, idle until the harness's max_turns trips, or spend a
    /// step's tokens, depending on the checker's reason.
    /// </summary>
    private sealed partial class ScriptedAgentClient(ReplaySession session, AgentDecl agent) : IChatClient
    {
        private List<AgentAction>? _plan;
        private int _next;
        private int _idleCalls;
        private AgentAction? _pendingEmit;
        private int _callSeq;
        private int _activeExecIndex = -1;

        public AgentDecl Agent => agent;
        public ActivationScript? Script { get; private set; }
        public string? InboundKey { get; private set; }
        public int EmitsAccepted { get; private set; }
        public bool HitRuntimeCap { get; set; }

        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (_plan is null)
            {
                var (msgType, payload) = ReadInbound(messages);
                if (payload is not null)
                    InboundKey = OrgStepKernel.InferCorrelationKey(session._spec.Messages.FirstOrDefault(m => m.Name == msgType), payload);
                Script = session.ClaimActivation(agent, msgType, payload);
                _plan = session.PlanActivation(agent, Script);
            }

            var action = _next < _plan.Count ? _plan[_next] : new AgentAction("end");
            if (Script is { IsMultiStep: true } && _activeExecIndex != -1 && action.ExecIndex != -1 && action.ExecIndex != _activeExecIndex)
            {
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<bool>? done;
                lock (session._gate)
                {
                    Script.NextStepGate = gate;
                    Script.WaitingForExec = action.ExecIndex;
                    done = Script.StepDoneSignal;
                    Script.StepDoneSignal = null;
                }
                done?.TrySetResult(true);
                bool proceed = await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!proceed) return Text("Done.", 0);
            }
            if (action.ExecIndex != -1) _activeExecIndex = action.ExecIndex;

            if (action.Kind != "idle") _next++;
            switch (action.Kind)
            {
                case "emit":
                    _pendingEmit = action;
                    return Call(action.Function!, action.Args!, session._stepTokens);
                case "spend":
                    return Call(action.Function!, action.Args!, 0);
                case "paid_spend":
                    session.OnPaidEscalationStep();
                    return Call(action.Function!, action.Args!, session._stepTokens);
                case "paid_end":
                    session.OnPaidEscalationStep();
                    return Text("Done.", session._stepTokens);
                case "idle" when ++_idleCalls <= MaxIdleCalls:
                    return Call(IdleFunctionName, new Dictionary<string, object?>(), 0);
                case "budget_continuation":
                    session._engine!.TryAuthorizeAgentBudgetContinuation(CounterexampleReplayer.CorrelationId);
                    return Text("Done.", 0);
                case "step_cap_continuation":
                    session._engine!.TryAuthorizeAgentStepCapContinuation(CounterexampleReplayer.CorrelationId, agent);
                    return Text("Done.", 0);
                default:
                    return Text("Done.", 0);
            }
        }

        public void OnEmitResult(object? result)
        {
            var action = _pendingEmit;
            _pendingEmit = null;
            if (action is null) return;
            if (result?.ToString()?.StartsWith("Queued", StringComparison.Ordinal) == true) EmitsAccepted++;
            session.OnAgentEmitResult(this, action, result);
        }

        private ChatResponse Call(string function, IDictionary<string, object?> args, int tokens) =>
            WithUsage(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"replay_{agent.Name}_{++_callSeq}", function, new Dictionary<string, object?>(args))])), tokens);

        private static ChatResponse Text(string text, int tokens) =>
            WithUsage(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)), tokens);

        private static ChatResponse WithUsage(ChatResponse response, int tokens)
        {
            if (tokens > 0) response.Usage = new UsageDetails { InputTokenCount = tokens, OutputTokenCount = 0, TotalTokenCount = tokens };
            return response;
        }

        [GeneratedRegex(@"^Inbound Message `(?<type>[^`]*)` from `(?<sender>[^`]*)`:\s*(?<json>\{[\s\S]*\})\s*$")]
        private static partial Regex InboundPrompt();

        /// <summary>The inbound message from the runtime's activation prompt, falling back to the <c>org.agent</c> span.</summary>
        private static (string? MsgType, IReadOnlyDictionary<string, object?>? Payload) ReadInbound(IEnumerable<ChatMessage> messages)
        {
            var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User && m.Text.StartsWith("Inbound Message `", StringComparison.Ordinal))?.Text;
            if (prompt is not null && InboundPrompt().Match(prompt.Trim()) is { Success: true } m)
            {
                try
                {
                    if (ReplayValues.Read(JsonNode.Parse(m.Groups["json"].Value)) is Dictionary<string, object?> payload)
                        return (m.Groups["type"].Value, payload);
                }
                catch (JsonException) { }
                return (m.Groups["type"].Value, null);
            }
            for (var a = Activity.Current; a is not null; a = a.Parent)
                if (a.OperationName == "org.agent")
                    return (a.GetTagItem("org.msg_type")?.ToString(), null);
            return (null, null);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false)).ToChatResponseUpdates())
                yield return update;
        }
    }

    /// <summary>Stops wall-clock timers and reminders from firing on their own; the replay fires ticks from the trace.</summary>
    private sealed class FrozenTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NeverTimer();

        private sealed class NeverTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
