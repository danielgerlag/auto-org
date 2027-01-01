global using CommittedBatch = (AutoOrg.Core.ActorDecl Actor, string Key, AutoOrg.Runtime.ActorDeliveryBatch Batch);

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// What one delivery carries from its entry point down to every turn, effect and emit it causes. Immutable: a step that
/// changes something passes a changed copy down, so nothing has to be restored when the step returns.
/// </summary>
internal sealed record DeliveryContext
{
    /// <summary>Depth statistics shared by the whole cascade, including submissions made from inside it.</summary>
    public required CascadeDepth Cascade { get; init; }

    /// <summary>Batches this entry point still has to deliver. It works through them in order after its first delivery.</summary>
    public required Queue<(CommittedBatch Batch, int HopDepth)> Backlog { get; init; }

    /// <summary>Collects batches committed below this point for a later delivery. Null delivers each one right after its commit.</summary>
    public List<CommittedBatch>? Committed { get; init; }

    /// <summary>
    /// True below a stored batch that is being delivered. Agent emits then leave the batches they commit in
    /// <see cref="Committed"/>; otherwise nothing durable would deliver them later, so they are delivered at once.
    /// </summary>
    public bool InStoredBatch { get; init; }

    /// <summary>The durable inbox entry this cascade belongs to. Its External outputs are attributed to it.</summary>
    public string? InboxRoot { get; init; }

    /// <summary>
    /// Hops between the external message and this delivery, for <c>[delivery] max_hops</c>: an actor's emits, and messages
    /// from one agent to another.
    /// </summary>
    public int HopCount { get; init; }

    /// <summary>Nested dispatches in this process, for the cascade-depth metric and the verified mailbox bound.</summary>
    public int HopDepth { get; init; }

    /// <summary>The envelope is the root of a public ingress request, so <c>[ingress] max_waiters_per_key</c> applies.</summary>
    public bool IngressRoot { get; init; }

    /// <summary>A stored batch retries this delivery, so failures are thrown to it and receiver waits are bounded.</summary>
    public bool Internal { get; init; }

    /// <summary>
    /// Throws when the stored batch above this delivery is too old to repeat a tool call. Null when there is none, and below a
    /// role's answer. That may come after the retry window, and usually nothing was tried with it before.
    /// </summary>
    public Action? CheckWindow { get; init; }

    /// <summary>For a receiver elsewhere, which has to check by itself: when the effect above this delivery first failed.</summary>
    public Func<DateTimeOffset?>? FailingSince { get; init; }

    /// <summary>The batch was deferred before, so it goes ahead of fresh work at the receiver.</summary>
    public bool Retry { get; init; }

    /// <summary>The caller holds a slot of the internal delivery pool. Waiting for another one could deadlock.</summary>
    public bool InInternalPool { get; init; }

    /// <summary>Forwarded hops answer only once the owner's whole cascade has drained.</summary>
    public bool AwaitForwardedCascade { get; init; }

    /// <summary>Collects the outcome of the handoff root, when this cascade started as a handoff.</summary>
    public HandoffReport? Handoff { get; init; }

    /// <summary>Records batches this cascade left to another deliverer, when the caller asked.</summary>
    public DeliveryTally? Tally { get; init; }

    /// <summary>True when a busy receiver defers the delivery instead of making it wait.</summary>
    public bool DefersWhenBusy => Internal && !IngressRoot;

    /// <summary>The context for delivering a batch: its emits collect in a new <see cref="Committed"/> list.</summary>
    public DeliveryContext ForBatch() => this with { Committed = [], IngressRoot = false };

    /// <summary>The context for delivering what an agent emitted. The agent has finished, so receivers may be waited for.</summary>
    public DeliveryContext ForAgentEmits() => this with
    {
        Internal = false,
        IngressRoot = false,
        Committed = InStoredBatch ? Committed : null
    };
}

/// <summary>
/// The delivery that is running host code on the current async flow. Tools, role task handlers, output hooks and agent
/// factories can call the engine again, and neither their interfaces nor the public entry points have a parameter for the
/// delivery they run in, so this one value stays async-local. Without it, a nested submission would wait for the pool slot
/// its caller holds, and would lose its inbox root and cascade depth. Engine code never reads it below an entry point.
/// </summary>
internal sealed class EnclosingDelivery
{
    private readonly AsyncLocal<DeliveryContext?> _current = new();

    public bool Exists => _current.Value is not null;

    /// <summary>Marks the rest of the calling async method, and all it calls, as running inside <paramref name="context"/>.</summary>
    public void Enter(DeliveryContext context) => _current.Value = context;

    /// <summary>Starts a delivery at a public entry point, inside the enclosing one if there is one. It drains its own backlog.</summary>
    public DeliveryContext Begin()
    {
        var outer = _current.Value;
        return new DeliveryContext
        {
            Cascade = outer?.Cascade ?? new CascadeDepth(),
            Backlog = new(),
            InboxRoot = outer?.InboxRoot,
            HopCount = outer?.HopCount ?? 0,
            Internal = outer?.Internal ?? false,
            Retry = outer?.Retry ?? false,
            InInternalPool = outer?.InInternalPool ?? false,
            AwaitForwardedCascade = outer?.AwaitForwardedCascade ?? false,
            Handoff = outer?.Handoff,
            Tally = outer?.Tally
        };
    }
}

/// <summary>The deepest dispatch of one cascade.</summary>
internal sealed class CascadeDepth
{
    private int _max;
    private int _boundExceeded;

    public int Max => Volatile.Read(ref _max);

    public void Record(int depth)
    {
        for (var seen = Max; depth > seen;)
        {
            var before = Interlocked.CompareExchange(ref _max, depth, seen);
            if (before == seen) return;
            seen = before;
        }
    }

    /// <summary>True the first time only, so a cascade reports its exceeded bound once.</summary>
    public bool TryMarkBoundExceeded() => Interlocked.Exchange(ref _boundExceeded, 1) == 0;
}

/// <summary>What happened to the root of a <c>SubmitExternalWithHandoffAsync</c> call.</summary>
internal sealed class HandoffReport(string rootEnvelopeId)
{
    public string? Outcome { get; private set; }
    public string? ExecutedPod { get; private set; }

    /// <summary>Another pod committed the root and delivers its cascade.</summary>
    public bool CascadeOnOwner { get; set; }

    public bool IsRoot(string envelopeId) => envelopeId == rootEnvelopeId;

    /// <summary>Records the root's first outcome. Other envelopes of the cascade are ignored.</summary>
    public void Report(string envelopeId, string outcome, string? executedPod = null)
    {
        if (!IsRoot(envelopeId)) return;
        Outcome ??= outcome;
        if (!string.IsNullOrWhiteSpace(executedPod)) ExecutedPod ??= executedPod;
    }
}

internal sealed class DeliveryTally
{
    private volatile bool _leftBatches;

    /// <summary>True when a batch was deferred, or another deliverer holds or took its lease.</summary>
    public bool LeftBatches => _leftBatches;

    public void RecordLeftBatch() => _leftBatches = true;
}
