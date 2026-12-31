using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>
/// One organization on its way from this computer to a hosted server. The two hosts never run it at the same time: this one
/// stops it before anything is sent, and the other can only start it with <see cref="Release"/>, which this one keeps to
/// itself until it has given the organization up for good. Until then it can be cancelled; afterwards it only goes forward.
/// </summary>
internal sealed record OutgoingMove(string TransferId, string OrgId, string Server, string As, string Release, string Phase, string PreviousStatus,
    string? Sha256 = null, string? ApprovalUrl = null, string? Problem = null, string? Note = null)
{
    /// <summary>Stopped here, and being packed and sent.</summary>
    public const string Stopped = "stopped";
    /// <summary>Received there, and waiting for its owner to accept it there.</summary>
    public const string Offered = "offered";
    /// <summary>Given up here. It has to be started there.</summary>
    public const string Gone = "gone";
    /// <summary>Running there.</summary>
    public const string Done = "done";
    /// <summary>Kept here after all.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>
    /// What makes the other server drop its copy. Told only when this host keeps the organization, so nobody else can drop it
    /// there after it was given up here.
    /// </summary>
    public string Withdrawal => OrgParcel.Hash($"withdraw {Release}");
}

/// <summary>What another server still has to be told after a move was cancelled. Kept until it confirms, whatever happens to the organization here.</summary>
internal sealed record PendingWithdrawal(string TransferId, string OrgId, string Server, string Withdrawal, DateTimeOffset Since, DateTimeOffset NextAt);

/// <summary>
/// Carries moves out, one step at a time. Each step can be repeated, and what it did is written down before the next one, so
/// after a crash of either side it continues where it was.
/// </summary>
internal sealed class OutgoingMoves(DesktopProfile profile, IOrgRegistryStore registry, Func<string, CancellationToken, Task<DesktopOrg?>> resolve)
{
    public const string RemoteTool = "receive_org";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2), Quiet = TimeSpan.FromSeconds(20);
    /// <summary>The other server drops an offer by itself after a week, so one that doesn't answer for this long is gone.</summary>
    private static readonly TimeSpan LongestWithdrawal = TimeSpan.FromDays(30), LongestPause = TimeSpan.FromHours(1);

    private readonly HostOwner _owner = profile.Owner;

    private static string NameOf(string orgId) => $"moves/{orgId}";
    private static string ParcelName(string orgId) => $"parcels/{orgId}";
    private static string WithdrawalName(string transferId) => $"withdrawals/{transferId}";
    private sealed record Parcel(string Json);

    /// <summary>The other server refused, and said which way.</summary>
    private sealed class RefusedException(string? code, string message) : InvalidOperationException(message)
    {
        public string? Code => code;
    }

    public OutgoingMove? Find(string orgId) => _owner.Store.Read<OutgoingMove>(NameOf(orgId));

    /// <summary>Whether what is left of a moved organization can go. Before it runs there, this host still has to release it.</summary>
    public bool IsFinished(string orgId) => Find(orgId) is null or { Phase: OutgoingMove.Done };

    // ---------------------------------------------------------------- asking the other server

    /// <summary>The server is an outside tool like any other: its owner signed in to it on the connections page, and the token is kept as a secret.</summary>
    private async Task<JsonObject> AskAsync(string server, object arguments, CancellationToken ct)
    {
        var given = JsonSerializer.SerializeToNode(arguments, DesktopFiles.Json)!.AsObject().Where(a => a.Value is not null).ToDictionary(a => a.Key, a => (object?)a.Value);
        var reply = await _owner.Connections.Tools.CallAsync(Address(server), RemoteTool, given, ct).ConfigureAwait(false);
        var body = reply.StructuredContent is { } structured ? JsonNode.Parse(structured.GetRawText()) as JsonObject : null;
        return reply.IsError == true || body is null
            ? throw new RefusedException(body?.Text("code"), body?.Text("error") ?? $"{server} didn't understand that. It has to run a version of aorg that can take organizations in.") : body;
    }

    public static string Address(string server) => server.TrimEnd('/') + "/mcp";

    /// <summary>Finds out before anything stops whether the move can work.</summary>
    public async Task CheckAsync(OrgDeploymentRecord org, string server, string name, CancellationToken ct)
    {
        if (OrgParcel.Problem(org) is { } problem) throw new InvalidOperationException($"{org.OrgName} can't be moved: {problem}.");
        await AskAsync(server, new { step = "check", name, source = org.RawAorgSource, bindings = org.BindingsToml }, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- the approved start, and cancelling

    /// <summary>Stops the organization here for the move. Call under its lock.</summary>
    public async Task<OutgoingMove> StartAsync(OrgDeploymentRecord org, string server, string name, CancellationToken ct)
    {
        await CheckAsync(org, server, name, ct).ConfigureAwait(false);
        if (Find(org.OrgId) is { Phase: OutgoingMove.Cancelled } earlier) WithdrawLater(earlier);
        var paused = await registry.SaveAsync(org with { Status = "paused" }, "move:pause", ct).ConfigureAwait(false);
        if (await resolve(org.OrgId, ct).ConfigureAwait(false) is { } running && !await IsQuietAsync(running, ct).ConfigureAwait(false))
        {
            await registry.SaveAsync(paused with { Status = org.Status }, "move:give_up", CancellationToken.None).ConfigureAwait(false);
            await resolve(org.OrgId, CancellationToken.None).ConfigureAwait(false);
            var failing = (await running.Engine.ListRetryingOutboxBatchesAsync(CancellationToken.None).ConfigureAwait(false)).FirstOrDefault();
            throw new InvalidOperationException(failing is null
                ? $"{org.OrgName} still has work in progress, so it wasn't moved. Try again when it is finished."
                : $"{org.OrgName} wasn't moved, because {ActorDeliveryBatch.NameOf(failing.Batch.CurrentEffect)} keeps failing and is still being retried. Try again when it works, or stop it on the page for delayed work.");
        }
        var move = new OutgoingMove($"m_{Guid.NewGuid():N}", org.OrgId, server.TrimEnd('/'), name, Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), OutgoingMove.Stopped, org.Status);
        _owner.Store.Delete(ParcelName(org.OrgId));
        _owner.Store.Update<OutgoingMove>(NameOf(org.OrgId), _ => move);
        // From here on nothing but the steps below, or cancelling, changes this organization.
        await registry.SaveAsync(paused with { Status = OrgDeploymentRecord.Moving }, "move:stop", CancellationToken.None).ConfigureAwait(false);
        await resolve(org.OrgId, CancellationToken.None).ConfigureAwait(false);
        CrashPoint.Reach("stopped");
        return move;
    }

    private static async Task<bool> IsQuietAsync(DesktopOrg org, CancellationToken ct)
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Quiet; await Task.Delay(200, ct).ConfigureAwait(false))
        {
            // What was given up stays behind, so it isn't waited for. Nothing works on it any more, nor on the message that led
            // to it, which counts as handed off until a sweep minutes later.
            var pending = (await org.Engine.RefreshOutboxStatsAsync(ct).ConfigureAwait(false)).PendingBatches;
            var dead = pending == 0 ? [] : (await org.Engine.ListDeadOutboxBatchesAsync(ct).ConfigureAwait(false)).Select(d => d.Batch.InputEnvelopeId).ToList();
            if (pending <= dead.Count && !await HasOpenMessagesAsync(org.Inbox, dead, ct).ConfigureAwait(false)) return true;
        }
        return false;
    }

    private static async Task<bool> HasOpenMessagesAsync(IngressInbox? inbox, IReadOnlyCollection<string> givenUp, CancellationToken ct)
    {
        if (inbox is null) return false;
        foreach (var status in new[] { InboxStatus.Queued, InboxStatus.Leased, InboxStatus.HandedOff })
        {
            string? cursor = null;
            do
            {
                var page = await inbox.Store.ListAsync(inbox.Scope, status, cursor, 100, ct).ConfigureAwait(false);
                if (page.Entries.Any(e => IsOpen(e, givenUp, inbox.Options.Lease, DateTimeOffset.UtcNow))) return true;
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }
        return false;
    }

    /// <summary>
    /// Whether anything can still work on a message, when every delivery that is left was given up. A handed-off one is worked
    /// on until its own delivery was given up, or its worker stopped renewing its claim. That can be a delivery further on.
    /// </summary>
    internal static bool IsOpen(InboxEntry entry, IReadOnlyCollection<string> givenUp, TimeSpan lease, DateTimeOffset now)
        => entry.Status != InboxStatus.HandedOff
            || (!givenUp.Contains(entry.EnvelopeId) && !((entry.NextAttemptAtUtc ?? entry.HandedOffAtUtc + lease) <= now));

    /// <summary>Lets the organization run here again. Only possible while this host still has it. Call under its lock.</summary>
    public async Task CancelAsync(OrgDeploymentRecord org, CancellationToken ct)
    {
        if (org.Status != OrgDeploymentRecord.Moving || Find(org.OrgId) is not { } move) throw new InvalidOperationException($"{org.OrgName} can't be kept here any more.");
        if (move.Phase != OutgoingMove.Cancelled) move = Advance(move, m => m with { Phase = OutgoingMove.Cancelled }) ?? throw new InvalidOperationException("The move just went on. Try again.");
        CrashPoint.Reach("cancelling");
        await KeepAsync(org, move, ct).ConfigureAwait(false);
    }

    private void WithdrawLater(OutgoingMove move)
        => _owner.Store.Update<PendingWithdrawal>(WithdrawalName(move.TransferId), known => known ?? new(move.TransferId, move.OrgId, move.Server, move.Withdrawal, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    /// <summary>
    /// The other server can't start what it holds, but it keeps the name taken there. Asked again, less and less often, until
    /// it says that it let go or never had it.
    /// </summary>
    private async Task WithdrawAsync(PendingWithdrawal pending, CancellationToken ct)
    {
        try { await AskAsync(pending.Server, new { step = "withdraw", transfer_id = pending.TransferId, release = pending.Withdrawal }, ct).ConfigureAwait(false); }
        catch (RefusedException ex) when (ex.Code == "unknown_transfer") { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - pending.Since < LongestWithdrawal)
            {
                var pause = TimeSpan.FromTicks(Math.Clamp((now - pending.Since).Ticks, Interval.Ticks, LongestPause.Ticks));
                if (pending.NextAt == pending.Since) Console.Error.WriteLine($"[aorg-server] {pending.Server} still has to forget {pending.OrgId}, and is asked again: {_owner.Connections.Redactor.Redact(ex.Message)}");
                _owner.Store.Update<PendingWithdrawal>(WithdrawalName(pending.TransferId), known => known is null ? null : known with { NextAt = now + pause });
                return;
            }
            Console.Error.WriteLine($"[aorg-server] {pending.Server} never confirmed that it forgot {pending.OrgId}. Remove it there if it is still listed.");
        }
        _owner.Store.Delete(WithdrawalName(pending.TransferId));
    }

    private async Task KeepAsync(OrgDeploymentRecord? org, OutgoingMove move, CancellationToken ct)
    {
        if (org?.Status == OrgDeploymentRecord.Moving)
        {
            await registry.SaveAsync(org with { Status = move.PreviousStatus }, "move:cancel", ct).ConfigureAwait(false);
            await resolve(org.OrgId, ct).ConfigureAwait(false);
        }
        _owner.Store.Delete(ParcelName(move.OrgId));
    }

    // ---------------------------------------------------------------- the steps

    public void Start(CancellationToken stopping) => _ = Task.Run(async () =>
    {
        while (!stopping.IsCancellationRequested)
            try
            {
                await Task.Delay(Interval, stopping).ConfigureAwait(false);
                foreach (var move in _owner.Store.List<OutgoingMove>("moves/").Where(m => m.Phase != OutgoingMove.Done))
                    try { await StepAsync(move, stopping).ConfigureAwait(false); }
                    catch (Exception ex) when (!stopping.IsCancellationRequested) { Note(move, _owner.Connections.Redactor.Redact(ex.Message)); }
                foreach (var pending in _owner.Store.List<PendingWithdrawal>("withdrawals/").Where(w => w.NextAt <= DateTimeOffset.UtcNow)) await WithdrawAsync(pending, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex) { Console.Error.WriteLine($"[aorg-server] could not continue moving: {ex.Message}"); }
    }, CancellationToken.None);

    /// <summary>Changes a move only while it is still the same one, in the same phase.</summary>
    private OutgoingMove? Advance(OutgoingMove move, Func<OutgoingMove, OutgoingMove> change)
        => _owner.Store.Update<OutgoingMove>(NameOf(move.OrgId), current => current?.TransferId == move.TransferId && current.Phase == move.Phase ? change(current) with { Problem = null } : null);

    private void Note(OutgoingMove move, string problem)
    {
        if (problem == move.Problem) return;
        Console.Error.WriteLine($"[aorg-server] moving {move.OrgId}: {problem}");
        _owner.Store.Update<OutgoingMove>(NameOf(move.OrgId), current => current?.TransferId == move.TransferId ? current with { Problem = problem } : null);
    }

    private async Task StepAsync(OutgoingMove move, CancellationToken ct)
    {
        switch (move.Phase)
        {
            case OutgoingMove.Stopped:
            {
                string parcel;
                await using (await _owner.Store.LockAsync($"org/{move.OrgId}", ct).ConfigureAwait(false))
                {
                    if (await registry.GetAsync(move.OrgId, ct).ConfigureAwait(false) is not { } org || Find(move.OrgId)?.TransferId != move.TransferId) return;
                    // Interrupted between writing the move down and stopping.
                    if (org.Status != OrgDeploymentRecord.Moving) org = await registry.SaveAsync(org with { Status = OrgDeploymentRecord.Moving }, "move:stop", ct).ConfigureAwait(false);
                    await resolve(move.OrgId, ct).ConfigureAwait(false);
                    parcel = _owner.Store.Read<Parcel>(ParcelName(move.OrgId))?.Json ?? await OrgParcel.PackAsync(profile, org with { Status = move.PreviousStatus }, ct).ConfigureAwait(false);
                    _owner.Store.Update<Parcel>(ParcelName(move.OrgId), _ => new(parcel));
                }
                CrashPoint.Reach("packed");
                var offer = await AskAsync(move.Server, new
                {
                    step = "offer", transfer_id = move.TransferId, name = move.As, parcel = OrgParcel.Compress(parcel), sha256 = OrgParcel.Hash(parcel), release_sha256 = OrgParcel.Hash(move.Release), withdrawal_sha256 = OrgParcel.Hash(move.Withdrawal)
                }, ct).ConfigureAwait(false);
                CrashPoint.Reach("sent");
                Advance(move, m => m with { Phase = OutgoingMove.Offered, Sha256 = OrgParcel.Hash(parcel), ApprovalUrl = offer.Text("approvalUrl") });
                return;
            }
            case OutgoingMove.Offered:
            {
                var phase = (await AskAsync(move.Server, new { step = "status", transfer_id = move.TransferId }, ct).ConfigureAwait(false)).Text("phase");
                await using var turn = await _owner.Store.LockAsync($"org/{move.OrgId}", ct).ConfigureAwait(false);
                if (await registry.GetAsync(move.OrgId, ct).ConfigureAwait(false) is not { } org || Find(move.OrgId) is not { } current || current.TransferId != move.TransferId || current.Phase != move.Phase) return;
                if (phase == IncomingMove.Declined && org.Status == OrgDeploymentRecord.Moving) await CancelAsync(org, ct).ConfigureAwait(false);
                if (phase is not (IncomingMove.Accepted or IncomingMove.Arriving or IncomingMove.Done)) return;
                // The point of no return, and the only place it is decided. The release may be told only after this is stored.
                if (org.Status == OrgDeploymentRecord.Moving) await registry.SaveAsync(org with { Status = OrgDeploymentRecord.Moved }, "move:give_away", CancellationToken.None).ConfigureAwait(false);
                else if (org.Status != OrgDeploymentRecord.Moved) return;
                CrashPoint.Reach("given-away");
                Advance(move, m => m with { Phase = OutgoingMove.Gone });
                return;
            }
            case OutgoingMove.Gone:
            {
                if (await registry.GetAsync(move.OrgId, ct).ConfigureAwait(false) is { Status: not OrgDeploymentRecord.Moved }) return;
                var arrived = await AskAsync(move.Server, new { step = "activate", transfer_id = move.TransferId, release = move.Release }, ct).ConfigureAwait(false);
                CrashPoint.Reach("activated");
                Advance(move, m => m with { Phase = OutgoingMove.Done, Note = arrived.Text("note") });
                _owner.Store.Delete(ParcelName(move.OrgId));
                return;
            }
            case OutgoingMove.Cancelled:
            {
                await using var turn = await _owner.Store.LockAsync($"org/{move.OrgId}", ct).ConfigureAwait(false);
                if (Find(move.OrgId)?.TransferId != move.TransferId) return;
                await KeepAsync(await registry.GetAsync(move.OrgId, ct).ConfigureAwait(false), move, ct).ConfigureAwait(false);
                WithdrawLater(move);
                CrashPoint.Reach("withdrawing");
                _owner.Store.Delete(NameOf(move.OrgId));
                return;
            }
        }
    }

    /// <summary>Where an organization that no longer runs here is, for people.</summary>
    public string Describe(OrgDeploymentRecord org)
    {
        if (Find(org.OrgId) is not { } move) return $"{org.OrgName} was moved to another server.";
        var text = move.Phase switch
        {
            OutgoingMove.Stopped => $"{org.OrgName} is stopped here and being sent to {move.Server}.",
            OutgoingMove.Offered => $"{org.OrgName} is stopped here. {move.Server} has it, and it starts there when the user accepts it: {move.ApprovalUrl}",
            OutgoingMove.Gone => $"{org.OrgName} belongs to {move.Server} now and is about to start there.",
            _ => $"{org.OrgName} runs on {move.Server} as '{move.As}'.{(move.Note is null ? "" : $" {move.Note}")}"
        };
        return move.Problem is null ? text : $"{text} The last attempt didn't work and is repeated: {move.Problem}";
    }
}

/// <summary>Ends the process at a named moment, so that tests can interrupt a move exactly there.</summary>
internal static class CrashPoint
{
    public const string Variable = "AORG_TEST_CRASH_AT";

    /// <summary>Whether this is a test: a private data directory, or a hosted server on localhost.</summary>
    public static bool Armed { get; set; } = DesktopFiles.IsCustomHome;

    public static void Reach(string name)
    {
        if (Armed && Environment.GetEnvironmentVariable(Variable) == name) System.Diagnostics.Process.GetCurrentProcess().Kill();
    }
}
