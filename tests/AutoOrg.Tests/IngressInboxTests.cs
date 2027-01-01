using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Shared contract for every <see cref="IInboxStore"/> backend. <paramref name="b"/> is a second replica's view of the
/// same store (the same instance for single-process stores).
/// </summary>
internal static class InboxStoreContract
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    public static InboxEntry Entry(string scope, string id, string lane, string body = "body", string target = "Keyed", string? corr = null) => new(
        scope,
        new OrgEnvelope(id, corr ?? $"corr-{id}", "Client", target, "Ping", new Dictionary<string, object?> { ["id"] = id }),
        lane, 0,
        new InboxAdmissionInfo(InboxEntryCodec.Truncate(DateTimeOffset.UtcNow), "pod-a", InboxEntryCodec.Sha256Hex(body)),
        IngressInbox.HashReceipt($"rcpt_{id}"));

    private static InboxLimits Limits(int lane = 100, int scope = 1000) => new(lane, scope);

    public static async Task AssertAll(IInboxStore a, IInboxStore b, string scope)
    {
        await AdmitDedupConflictAndLimits(a, scope + "-adm");
        await LaneFifoAndParallelLanes(a, b, scope + "-fifo");
        await SingleClaimerUnderRace(a, b, scope + "-race");
        await FencedAfterTakeover(a, b, scope + "-fence");
        await RetryAndDeadLetter(a, scope + "-dead");
        await AdminCancelRequeueDelete(a, scope + "-admin");
        await ReceiptsOutputsSweepPurgeAndSecrets(a, b, scope + "-misc");
        await EmptyLanesAreDeleted(a, b, scope + "-gc");
        await KeyedLaneReusedAfterEmptying_KeepsFifoAndDedup(a, b, scope + "-reuse");
        await AdmitWhileEmptying_RecreatesTheLane(a, b, scope + "-race-gc");
        await DeleteScopePurgesOnlyThatScope(a, b, scope + "-del");
    }

    /// <summary>API-mode org deletion: everything in the scope goes, another scope is untouched, and the id starts over.</summary>
    private static async Task DeleteScopePurgesOnlyThatScope(IInboxStore a, IInboxStore b, string scope)
    {
        var other = scope + "-keep";
        foreach (var s in new[] { scope, other })
        {
            await a.TryAdmitAsync(Entry(s, "d1", "L", corr: "corr-d"), Limits());
            await a.TryAdmitAsync(Entry(s, "d2", "L", corr: "corr-d"), Limits());
            await a.AppendOutputAsync(s, new InboxOutput("out-d", "corr-d", "S", "Done", new Dictionary<string, object?>(), InboxEntryCodec.Truncate(DateTimeOffset.UtcNow)));
        }
        var claim = (await a.TryClaimLaneAsync(scope, "L", "o", Lease))!;
        var secret = await a.GetScopeSecretAsync(scope);
        var keptSecret = await a.GetScopeSecretAsync(other);

        Assert.Equal(2, await b.DeleteScopeAsync(scope));
        Assert.Null(await a.GetAsync(scope, "d1"));
        Assert.Null(await a.FindByReceiptAsync(scope, IngressInbox.HashReceipt("rcpt_d2")));
        Assert.Empty(await a.ListOutputsAsync(scope, "corr-d", DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal((0L, 0L), ((await a.StatsAsync(scope)).Depth, (await a.StatsAsync(scope)).Lanes));
        Assert.False(await a.TransitionAsync(claim, new InboxTransition.HandOff(InboxOutcome.Committed, "pod")));
        Assert.NotEqual(secret, await a.GetScopeSecretAsync(scope));

        Assert.Equal(2, (await a.StatsAsync(other)).Depth);
        Assert.Single(await a.ListOutputsAsync(other, "corr-d", DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal(keptSecret, await a.GetScopeSecretAsync(other));

        // The same envelope id with another body is a new admission, at the head of a fresh lane.
        var again = await a.TryAdmitAsync(Entry(scope, "d1", "L", body: "new"), Limits());
        Assert.Equal((InboxAdmitDecision.Admitted, 0L), (again.Decision, again.LanePosition));
        Assert.Equal(0, await b.DeleteScopeAsync(scope + "-never"));
    }

    private static async Task EmptyLanesAreDeleted(IInboxStore a, IInboxStore b, string scope)
    {
        var ids = Enumerable.Range(0, 6).Select(i => $"free-{i}").ToList();
        foreach (var id in ids) await a.TryAdmitAsync(Entry(scope, id, $"LP-free-{id}"), Limits());
        Assert.Equal(6, (await a.StatsAsync(scope)).Lanes);

        var claims = await b.ClaimLaneHeadsAsync(scope, "o", 10, Lease);
        Assert.Equal(6, claims.Count);
        foreach (var (claim, i) in claims.Select((c, i) => (c, i)))
        {
            InboxTransition t = (i % 3) switch
            {
                0 => new InboxTransition.Complete(InboxOutcome.Committed, "pod", TimeSpan.FromHours(1)),
                1 => new InboxTransition.HandOff(InboxOutcome.Committed, "pod"),
                _ => new InboxTransition.Fail(InboxOutcome.ContractViolation, "bad", TimeSpan.FromHours(1))
            };
            Assert.True(await b.TransitionAsync(claim, t));
        }
        var stats = await a.StatsAsync(scope);
        Assert.Equal((0L, 0L), (stats.Lanes, stats.Depth));
        Assert.Empty(stats.TopLanes);
        Assert.Empty(await a.ClaimLaneHeadsAsync(scope, "o", 10, Lease));

        // A poisoned head blocks (and keeps) its lane; deleting it empties and removes the lane.
        await a.TryAdmitAsync(Entry(scope, "poison", "P"), Limits());
        var p = (await a.TryClaimLaneAsync(scope, "P", "o", Lease))!;
        Assert.True(await a.TransitionAsync(p, new InboxTransition.Dead("x", BlockLane: true, TimeSpan.FromHours(1))));
        Assert.Equal(1, (await a.StatsAsync(scope)).Lanes);
        Assert.True(await a.DeleteAsync(scope, "poison"));
        Assert.Equal(0, (await a.StatsAsync(scope)).Lanes);

        // Cancelling a lone queued entry empties its lane too.
        await a.TryAdmitAsync(Entry(scope, "cx", "X"), Limits());
        Assert.True(await a.CancelAsync(scope, "cx", TimeSpan.FromHours(1)));
        Assert.Equal(0, (await b.StatsAsync(scope)).Lanes);

        // Rejected admissions (lane full, duplicates) never leave an empty lane behind.
        Assert.Equal(InboxAdmitDecision.LaneFull, (await a.TryAdmitAsync(Entry(scope, "full", "Z"), Limits(lane: 0))).Decision);
        Assert.Equal(InboxAdmitDecision.Duplicate, (await a.TryAdmitAsync(Entry(scope, "free-0", "LP-free-free-0"), Limits())).Decision);
        Assert.Equal(0, (await a.StatsAsync(scope)).Lanes);
    }

    private static async Task KeyedLaneReusedAfterEmptying_KeepsFifoAndDedup(IInboxStore a, IInboxStore b, string scope)
    {
        await a.TryAdmitAsync(Entry(scope, "k1", "K"), Limits());
        var k1 = (await b.TryClaimLaneAsync(scope, "K", "o", Lease))!;
        Assert.True(await b.TransitionAsync(k1, new InboxTransition.HandOff(InboxOutcome.Committed, "pod")));
        Assert.Equal(0, (await a.StatsAsync(scope)).Lanes);

        var dup = await b.TryAdmitAsync(Entry(scope, "k1", "K"), Limits());
        Assert.Equal((InboxAdmitDecision.Duplicate, 1L), (dup.Decision, dup.Entry!.LaneSeq));
        Assert.Equal(InboxAdmitDecision.Conflict, (await a.TryAdmitAsync(Entry(scope, "k1", "K", body: "other"), Limits())).Decision);

        var k2 = await a.TryAdmitAsync(Entry(scope, "k2", "K"), Limits());
        var k3 = await b.TryAdmitAsync(Entry(scope, "k3", "K"), Limits());
        Assert.Equal((InboxAdmitDecision.Admitted, 2L, 0L), (k2.Decision, k2.Entry!.LaneSeq, k2.LanePosition));
        Assert.Equal((3L, 1L), (k3.Entry!.LaneSeq, k3.LanePosition));
        Assert.Equal(1, await a.LanePositionAsync(scope, "k3"));
        Assert.True(await a.CompleteAsync(scope, "k1", outputsComplete: true, TimeSpan.FromHours(1)));

        var first = (await a.TryClaimLaneAsync(scope, "K", "o", Lease))!;
        Assert.Equal("k2", first.Entry.EnvelopeId);
        Assert.Null(await b.TryClaimLaneAsync(scope, "K", "o2", Lease));
        Assert.True(await a.TransitionAsync(first, new InboxTransition.Complete(InboxOutcome.Committed, "pod", TimeSpan.FromHours(1))));
        var second = (await b.TryClaimLaneAsync(scope, "K", "o", Lease))!;
        Assert.Equal("k3", second.Entry.EnvelopeId);
        Assert.False(await a.TransitionAsync(first, new InboxTransition.HandOff(InboxOutcome.Committed, "pod")));
        Assert.True(await b.TransitionAsync(second, new InboxTransition.Complete(InboxOutcome.Committed, "pod", TimeSpan.FromHours(1))));
        Assert.Equal(0, (await a.StatsAsync(scope)).Lanes);

        // A dead entry requeued after its lane was deleted re-joins a recreated lane after every retained sequence number.
        await a.TryAdmitAsync(Entry(scope, "d1", "D"), Limits());
        var d1 = (await a.TryClaimLaneAsync(scope, "D", "o", Lease))!;
        Assert.True(await a.TransitionAsync(d1, new InboxTransition.Dead("x", BlockLane: false, TimeSpan.FromHours(1))));
        Assert.Equal(0, (await a.StatsAsync(scope)).Lanes);
        Assert.True(await b.RequeueAsync(scope, "d1"));
        var requeued = (await a.GetAsync(scope, "d1"))!;
        Assert.Equal((InboxStatus.Queued, 2L), (requeued.Status, requeued.LaneSeq));
        Assert.Equal("d1", (await a.TryClaimLaneAsync(scope, "D", "o", Lease))!.Entry.EnvelopeId);
    }

    private static async Task AdmitWhileEmptying_RecreatesTheLane(IInboxStore a, IInboxStore b, string scope)
    {
        long lastSeq = 0;
        for (var i = 0; i < 15; i++)
        {
            var head = $"h{i}";
            await a.TryAdmitAsync(Entry(scope, head, "R"), Limits());
            var claim = (await a.TryClaimLaneAsync(scope, "R", "o", Lease))!;
            Assert.Equal(head, claim.Entry.EnvelopeId);
            Assert.True(claim.Seq > lastSeq);
            var next = $"n{i}";
            var finish = a.TransitionAsync(claim, i % 2 == 0
                ? new InboxTransition.HandOff(InboxOutcome.Committed, "pod")
                : new InboxTransition.Complete(InboxOutcome.Committed, "pod", TimeSpan.FromHours(1)));
            var admit = b.TryAdmitAsync(Entry(scope, next, "R"), Limits());
            Assert.True(await finish);
            var admitted = await admit;
            Assert.Equal(InboxAdmitDecision.Admitted, admitted.Decision);
            Assert.True(admitted.Entry!.LaneSeq > claim.Seq);

            var after = (await b.TryClaimLaneAsync(scope, "R", "o", Lease))!;
            Assert.Equal(next, after.Entry.EnvelopeId);
            Assert.True(await b.TransitionAsync(after, new InboxTransition.Complete(InboxOutcome.Committed, "pod", TimeSpan.FromHours(1))));
            lastSeq = after.Seq;
        }
        Assert.Equal(0, (await a.StatsAsync(scope)).Lanes);
    }

    private static async Task AdmitDedupConflictAndLimits(IInboxStore s, string scope)
    {
        var first = await s.TryAdmitAsync(Entry(scope, "e1", "L"), Limits(lane: 2, scope: 3));
        Assert.Equal(InboxAdmitDecision.Admitted, first.Decision);
        Assert.Equal(1, first.Entry!.LaneSeq);
        Assert.Equal(0, first.LanePosition);
        Assert.Equal(InboxStatus.Queued, first.Entry.Status);

        var dup = await s.TryAdmitAsync(Entry(scope, "e1", "L"), Limits(lane: 2, scope: 3));
        Assert.Equal(InboxAdmitDecision.Duplicate, dup.Decision);
        Assert.Equal(1, dup.Entry!.LaneSeq);
        Assert.Equal(InboxAdmitDecision.Conflict, (await s.TryAdmitAsync(Entry(scope, "e1", "L", body: "other"), Limits(lane: 2, scope: 3))).Decision);

        var second = await s.TryAdmitAsync(Entry(scope, "e2", "L"), Limits(lane: 2, scope: 3));
        Assert.Equal(1, second.LanePosition);
        var full = await s.TryAdmitAsync(Entry(scope, "e3", "L"), Limits(lane: 2, scope: 3));
        Assert.Equal(InboxAdmitDecision.LaneFull, full.Decision);
        Assert.Equal(2, full.LaneDepth);
        Assert.Null(await s.GetAsync(scope, "e3"));

        Assert.Equal(InboxAdmitDecision.Admitted, (await s.TryAdmitAsync(Entry(scope, "e4", "M"), Limits(lane: 2, scope: 3))).Decision);
        Assert.Equal(InboxAdmitDecision.ScopeFull, (await s.TryAdmitAsync(Entry(scope, "e5", "N"), Limits(lane: 2, scope: 3))).Decision);

        var stats = await s.StatsAsync(scope);
        Assert.Equal(3, stats.Depth);
        Assert.Equal(new InboxLaneDepth("L", 2), stats.TopLanes[0]);
        Assert.Equal(0, await s.LanePositionAsync(scope, "e1"));
        Assert.Equal(1, await s.LanePositionAsync(scope, "e2"));
    }

    private static async Task LaneFifoAndParallelLanes(IInboxStore a, IInboxStore b, string scope)
    {
        foreach (var id in new[] { "a1", "a2", "a3" }) await a.TryAdmitAsync(Entry(scope, id, "A"), Limits());
        await a.TryAdmitAsync(Entry(scope, "b1", "B"), Limits());

        var claims = await a.ClaimLaneHeadsAsync(scope, "owner-1", 10, Lease);
        Assert.Equal(["a1", "b1"], claims.Select(c => c.Entry.EnvelopeId).OrderBy(x => x));
        Assert.All(claims, c => Assert.Equal(InboxStatus.Leased, c.Entry.Status));
        Assert.All(claims, c => Assert.Equal(1, c.Entry.Attempts));
        Assert.Empty(await b.ClaimLaneHeadsAsync(scope, "owner-2", 10, Lease));
        Assert.Null(await b.TryClaimLaneAsync(scope, "A", "owner-2", Lease));

        var a1 = claims.Single(c => c.LaneKey == "A");
        Assert.True(await a.RenewAsync(a1, Lease));
        Assert.True(await a.TransitionAsync(a1, new InboxTransition.HandOff(InboxOutcome.Committed, "pod-a")));
        Assert.False(await a.TransitionAsync(a1, new InboxTransition.HandOff(InboxOutcome.Committed, "pod-a")));
        Assert.Equal(InboxStatus.HandedOff, (await a.GetAsync(scope, "a1"))!.Status);

        var a2 = await b.TryClaimLaneAsync(scope, "A", "owner-2", Lease);
        Assert.Equal("a2", a2!.Entry.EnvelopeId);
        Assert.Equal(2, a2.Seq);
        Assert.True(await b.TransitionAsync(a2, new InboxTransition.Complete(InboxOutcome.Committed, "pod-b", TimeSpan.FromHours(1))));
        var done = (await a.GetAsync(scope, "a2"))!;
        Assert.Equal(InboxStatus.Completed, done.Status);
        Assert.NotNull(done.ExpiresAtUtc);

        Assert.True(await a.CompleteAsync(scope, "a1", outputsComplete: true, TimeSpan.FromHours(1)));
        Assert.False(await a.CompleteAsync(scope, "a1", outputsComplete: true, TimeSpan.FromHours(1)));
        Assert.Equal(InboxStatus.Completed, (await b.GetAsync(scope, "a1"))!.Status);

        var a3 = (await a.ClaimLaneHeadsAsync(scope, "owner-1", 10, Lease)).Single();
        Assert.Equal("a3", a3.Entry.EnvelopeId);
        await a.ReleaseAsync(a3);
        Assert.Equal(InboxStatus.Queued, (await a.GetAsync(scope, "a3"))!.Status);
        var retaken = await b.TryClaimLaneAsync(scope, "A", "owner-2", Lease);
        Assert.Equal("a3", retaken!.Entry.EnvelopeId);
        Assert.Equal(2, retaken.Entry.Attempts);

        var excluded = await a.ClaimLaneHeadsAsync(scope, "owner-1", 10, Lease, excludedTargets: ["Keyed"]);
        Assert.Empty(excluded);
    }

    private static async Task SingleClaimerUnderRace(IInboxStore a, IInboxStore b, string scope)
    {
        await a.TryAdmitAsync(Entry(scope, "r1", "R"), Limits());
        var attempts = Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? a : b).TryClaimLaneAsync(scope, "R", $"owner-{i}", Lease)).ToArray();
        var won = (await Task.WhenAll(attempts)).Where(c => c is not null).ToList();
        Assert.Single(won);
    }

    private static async Task FencedAfterTakeover(IInboxStore a, IInboxStore b, string scope)
    {
        await a.TryAdmitAsync(Entry(scope, "f1", "F"), Limits());
        var stale = (await a.TryClaimLaneAsync(scope, "F", "owner-1", Lease))!;
        Assert.Null(await b.TryClaimLaneAsync(scope, "F", "owner-2", Lease));
        // Shortened only now, so that a slow store can't let it expire before the refusal.
        Assert.True(await a.RenewAsync(stale, TimeSpan.FromMilliseconds(300)));
        await Task.Delay(700);
        var fresh = (await b.TryClaimLaneAsync(scope, "F", "owner-2", Lease))!;
        Assert.Equal(stale.Epoch + 1, fresh.Epoch);
        Assert.Equal(2, fresh.Entry.Attempts);

        Assert.False(await a.RenewAsync(stale, Lease));
        Assert.False(await a.TransitionAsync(stale, new InboxTransition.HandOff(InboxOutcome.Committed, "pod-a")));
        await a.ReleaseAsync(stale);
        Assert.Equal(InboxStatus.Leased, (await a.GetAsync(scope, "f1"))!.Status);
        Assert.True(await b.TransitionAsync(fresh, new InboxTransition.HandOff(InboxOutcome.DuplicateIgnored, "pod-b")));
        var e = (await a.GetAsync(scope, "f1"))!;
        Assert.Equal((InboxStatus.HandedOff, InboxOutcome.DuplicateIgnored, "pod-b"), (e.Status, e.Outcome, e.ExecutedPod));
    }

    private static async Task RetryAndDeadLetter(IInboxStore s, string scope)
    {
        // A waiting head also holds back the entry behind it. Its retry is far off, so that a slow store can't reach it first.
        foreach (var id in new[] { "w1", "w2" }) await s.TryAdmitAsync(Entry(scope, id, "W"), Limits());
        var waiting = (await s.TryClaimLaneAsync(scope, "W", "o", Lease))!;
        Assert.True(await s.TransitionAsync(waiting, new InboxTransition.Retry(DateTimeOffset.UtcNow.AddHours(1), "later")));
        Assert.Null(await s.TryClaimLaneAsync(scope, "W", "o", Lease));

        foreach (var id in new[] { "s1", "s2" }) await s.TryAdmitAsync(Entry(scope, id, "S"), Limits());
        var c1 = (await s.TryClaimLaneAsync(scope, "S", "o", Lease))!;
        Assert.True(await s.TransitionAsync(c1, new InboxTransition.Retry(DateTimeOffset.UtcNow.AddMilliseconds(400), "transient")));
        var retried = (await s.GetAsync(scope, "s1"))!;
        Assert.Equal((InboxStatus.Queued, "transient"), (retried.Status, retried.LastError));
        await Task.Delay(1200);
        var c2 = (await s.TryClaimLaneAsync(scope, "S", "o", Lease))!;
        Assert.Equal(("s1", 2), (c2.Entry.EnvelopeId, c2.Entry.Attempts));
        Assert.True(await s.TransitionAsync(c2, new InboxTransition.Dead("boom", BlockLane: false, TimeSpan.FromHours(1))));
        Assert.Equal(InboxStatus.Dead, (await s.GetAsync(scope, "s1"))!.Status);
        Assert.Equal("s2", (await s.TryClaimLaneAsync(scope, "S", "o", Lease))!.Entry.EnvelopeId);

        foreach (var id in new[] { "p1", "p2" }) await s.TryAdmitAsync(Entry(scope, id, "P"), Limits());
        var p1 = (await s.TryClaimLaneAsync(scope, "P", "o", Lease))!;
        Assert.True(await s.TransitionAsync(p1, new InboxTransition.Dead("poison", BlockLane: true, TimeSpan.FromHours(1))));
        Assert.Null(await s.TryClaimLaneAsync(scope, "P", "o", Lease));
        Assert.Equal(2, (await s.StatsAsync(scope)).Dead);
        Assert.True(await s.RequeueAsync(scope, "p1"));
        var again = (await s.TryClaimLaneAsync(scope, "P", "o", Lease))!;
        Assert.Equal(("p1", 1), (again.Entry.EnvelopeId, again.Entry.Attempts));
        Assert.True(await s.TransitionAsync(again, new InboxTransition.Dead("poison", BlockLane: true, TimeSpan.FromHours(1))));
        Assert.True(await s.DeleteAsync(scope, "p1"));
        Assert.Null(await s.GetAsync(scope, "p1"));
        Assert.Equal("p2", (await s.TryClaimLaneAsync(scope, "P", "o", Lease))!.Entry.EnvelopeId);
    }

    private static async Task AdminCancelRequeueDelete(IInboxStore s, string scope)
    {
        foreach (var id in new[] { "c1", "c2", "c3" }) await s.TryAdmitAsync(Entry(scope, id, "C"), Limits());
        Assert.True(await s.CancelAsync(scope, "c2", TimeSpan.FromHours(1)));
        Assert.False(await s.CancelAsync(scope, "c2", TimeSpan.FromHours(1)));
        Assert.False(await s.DeleteAsync(scope, "c1"));
        Assert.False(await s.RequeueAsync(scope, "c1"));
        var head = (await s.TryClaimLaneAsync(scope, "C", "o", Lease))!;
        Assert.False(await s.CancelAsync(scope, "c1", TimeSpan.FromHours(1)));
        Assert.True(await s.TransitionAsync(head, new InboxTransition.Dead("x", BlockLane: false, TimeSpan.FromHours(1))));
        Assert.Equal("c3", (await s.TryClaimLaneAsync(scope, "C", "o", Lease))!.Entry.EnvelopeId);

        Assert.True(await s.RequeueAsync(scope, "c1"));
        var requeued = (await s.GetAsync(scope, "c1"))!;
        Assert.Equal(InboxStatus.Queued, requeued.Status);
        Assert.Equal(4, requeued.LaneSeq);
        Assert.Equal(1, await s.LanePositionAsync(scope, "c1"));

        var page1 = await s.ListAsync(scope, null, null, 2);
        Assert.Equal(["c1", "c2"], page1.Entries.Select(e => e.EnvelopeId));
        var page2 = await s.ListAsync(scope, null, page1.NextCursor, 2);
        Assert.Equal(["c3"], page2.Entries.Select(e => e.EnvelopeId));
        Assert.Null(page2.NextCursor);
        Assert.Equal(["c2"], (await s.ListAsync(scope, InboxStatus.Cancelled, null, 10)).Entries.Select(e => e.EnvelopeId));
    }

    private static async Task ReceiptsOutputsSweepPurgeAndSecrets(IInboxStore a, IInboxStore b, string scope)
    {
        await a.TryAdmitAsync(Entry(scope, "m1", "M", corr: "corr-m"), Limits());
        Assert.Equal("m1", (await b.FindByReceiptAsync(scope, IngressInbox.HashReceipt("rcpt_m1")))!.EnvelopeId);
        Assert.Null(await b.FindByReceiptAsync(scope + "-other", IngressInbox.HashReceipt("rcpt_m1")));
        Assert.Null(await b.FindByReceiptAsync(scope, IngressInbox.HashReceipt("rcpt_nope")));

        var since = DateTimeOffset.UtcNow.AddSeconds(-1);
        var output = new InboxOutput("out-1", "corr-m", "Slow", "Done", new Dictionary<string, object?> { ["id"] = "m1", ["n"] = 2, ["x"] = 1.0 }, InboxEntryCodec.Truncate(DateTimeOffset.UtcNow));
        await a.AppendOutputAsync(scope, output);
        await b.AppendOutputAsync(scope, output with { MsgType = "Changed" });
        await a.AppendOutputAsync(scope, output with { EnvelopeId = "out-2", CorrelationId = "corr-other" });
        var outputs = await b.ListOutputsAsync(scope, "corr-m", since);
        var only = Assert.Single(outputs);
        Assert.Equal("Done", only.MsgType);
        Assert.Equal(2, only.Payload["n"]);
        Assert.Equal(1.0, only.Payload["x"]);
        Assert.Empty(await b.ListOutputsAsync(scope, "corr-m", DateTimeOffset.UtcNow.AddMinutes(1)));
        await a.AppendOutputAsync(scope, output with { EnvelopeId = "out-3", RootEnvelopeId = "m1" });
        Assert.Equal([null, "m1"], (await b.ListOutputsAsync(scope, "corr-m", since)).OrderBy(o => o.EnvelopeId, StringComparer.Ordinal).Select(o => o.RootEnvelopeId));

        var claim = (await a.TryClaimLaneAsync(scope, "M", "o", Lease))!;
        Assert.False(await a.RenewHandoffAsync(scope, "m1", Lease));
        Assert.True(await a.TransitionAsync(claim, new InboxTransition.HandOff(InboxOutcome.Committed, "pod-a")));
        await Task.Delay(50);
        // A cascade worker still renewing its lease keeps the entry; once the lease lapses the sweep completes it.
        Assert.True(await a.RenewHandoffAsync(scope, "m1", TimeSpan.FromMinutes(5)));
        Assert.Equal(0, await b.SweepHandedOffAsync(scope, TimeSpan.Zero, TimeSpan.Zero));
        Assert.Equal(InboxStatus.HandedOff, (await b.GetAsync(scope, "m1"))!.Status);
        Assert.True(await a.RenewHandoffAsync(scope, "m1", TimeSpan.Zero));
        await Task.Delay(50);
        Assert.Equal(1, await b.SweepHandedOffAsync(scope, TimeSpan.Zero, TimeSpan.Zero));
        var swept = (await a.GetAsync(scope, "m1"))!;
        Assert.Equal((InboxStatus.Completed, false), (swept.Status, swept.OutputsComplete));
        await Task.Delay(50);
        Assert.True(await a.PurgeExpiredAsync(TimeSpan.Zero, 1000) >= 1);
        Assert.Null(await b.GetAsync(scope, "m1"));
        Assert.Null(await b.FindByReceiptAsync(scope, IngressInbox.HashReceipt("rcpt_m1")));
        Assert.Empty(await b.ListOutputsAsync(scope, "corr-m", since));

        var secret = await a.GetScopeSecretAsync(scope);
        Assert.Equal(32, secret.Length);
        Assert.Equal(secret, await b.GetScopeSecretAsync(scope));
        Assert.NotEqual(secret, await a.GetScopeSecretAsync(scope + "-2"));
    }
}

public sealed partial class IngressInboxTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static OrgBundle Bundle(string source)
        => OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));

    private static OrgRuntimeConfig Config(IngressBindingEntry? ingress = null, ActorStoreBindingEntry? actors = null, string? baseDir = null) => new(
        new Dictionary<string, ModelTierBinding> { ["m"] = new("fake") },
        new Dictionary<string, DecisionTierBinding>(),
        BaseDirectory: baseDir,
        ActorBinding: actors,
        IngressBinding: ingress);

    private static async Task Eventually(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        for (var i = 0; i < timeoutMs / 25 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), $"timed out waiting for {what}");
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what, int timeoutMs = 10_000)
    {
        for (var i = 0; i < timeoutMs / 25; i++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        Assert.True(await condition(), $"timed out waiting for {what}");
    }

    private const string CascadeSource = """
        org InboxOrg version "1.0.0"
          msg Kick(id: Id)
          msg Work(id: Id)
          msg Done(id: Id)
          readonly tool SlowApi {
            wait(id: Id) -> Str
          }
          actor Front[id: Id] {
            state { kicks: Int = 0 }
            on k: Kick from Client {
              kicks = kicks + 1
              emit Work(k.id) -> Slow
            }
          }
          actor Slow[id: Id] {
            state { done: Int = 0 }
            on w: Work from Front | Client | Relay {
              let ok = call SlowApi.wait(w.id)
              done = done + 1
              emit Done(w.id) -> External
            }
          }
          stateless actor Relay {
            on k: Kick from Client {
              emit Work(k.id) -> Slow
            }
          }
        """;

    private const string AgentSource = """
        org AgentInboxOrg version "1.0.0"
          msg Ask(topic: Str)
          role Ops sla 1h timeout expire
          agent Helper[topic] {
            model "m" turns 2
            receives Ask
            escalates Ops
            "answer"
          }
        """;

    private static Dictionary<string, object?> Id(string id) => new() { ["id"] = id };

    private sealed class BlockingTool : IOrgToolAdapter
    {
        private int _entered;
        public string ToolName => "SlowApi";
        public int Entered => Volatile.Read(ref _entered);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _entered);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            return "OK";
        }
    }

    private sealed class BlockingChatClient : IChatClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }
    }

    // ==================== lane function, entry format, bindings ====================

    [Fact]
    public void LaneFunction_MatchesTheSharedGoldenVectors()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "ingress", "lane-vectors.json")));
        var spec = AorgParser.Parse(doc.RootElement.GetProperty("aorg").GetString()!);
        foreach (var (name, target) in doc.RootElement.GetProperty("targets").EnumerateObject().Select(p => (p.Name, p.Value)))
        {
            var kind = target.GetProperty("kind").GetString();
            if (kind is "actor" or "stateless_actor")
            {
                var actor = spec.Actors.Single(a => a.Name == name);
                Assert.Equal(kind == "stateless_actor", actor.IsStateless);
                Assert.Equal(target.TryGetProperty("keyBy", out var kb) ? kb.GetString() : null, actor.KeyBy?.Name);
            }
            else
                Assert.Equal(target.TryGetProperty("threadBy", out var tb) ? tb.GetString() : null,
                    spec.Agents.Single(a => a.Name == name).ThreadByField is { Length: > 0 } f ? f : null);
        }

        var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        ClusterPeer[] ring = [new("pod-a", "http://10.0.0.1:8080"), new("pod-b", "http://10.0.0.2:8080")];
        var vectors = doc.RootElement.GetProperty("vectors").EnumerateArray().ToList();
        Assert.True(vectors.Count >= 25);
        foreach (var v in vectors)
        {
            var target = v.GetProperty("target").GetString()!;
            var payload = v.GetProperty("payload").EnumerateObject().ToDictionary(p => p.Name, p => InboxEntryCodec.UnwrapValue(p.Value), StringComparer.Ordinal);
            string Lane() => IngressLane.For(spec, target, payload, v.GetProperty("envelopeId").GetString()!, v.GetProperty("correlationId").GetString()!);
            if (v.TryGetProperty("error", out _))
                Assert.Throws<ArgumentException>(Lane);
            else
            {
                var actualLane = Lane();
                Assert.True(v.GetProperty("lane").GetString() == actualLane, $"{v.GetProperty("name").GetString()}: expected {v.GetProperty("lane").GetString()}, got {actualLane}");
                if (v.TryGetProperty("actorKey", out var ak))
                {
                    var expectedKey = ak.GetString()!;
                    var actor = actors[target];
                    var actualKey = OrgStepKernel.ResolveEntityKey(actor, payload);
                    Assert.Equal(expectedKey, actualKey);
                    Assert.Equal(expectedKey, IngressLane.DecodeLengthPrefixed(actualLane)[2]);
                    if (actor.KeyBy is not null && payload.TryGetValue(actor.KeyBy.Name, out var rawVal))
                        Assert.Equal(expectedKey, OrgStepKernel.ResolveEntityKeyFromValue(actor, rawVal));
                    Assert.Equal(OrgClusterRouter.PickOwner(target, expectedKey, ring), OrgClusterRouter.PickOwner(target, actualKey, ring));
                }
            }
        }
        Assert.Equal(["5:actor", "x"], IngressLane.DecodeLengthPrefixed("7:5:actor;1:x"));
        Assert.Equal("Keyed", IngressLane.TargetOf("5:actor;5:Keyed;5:a;3:b"));
        Assert.Null(IngressLane.TargetOf("4:free;5:env-1"));
    }

    [Fact]
    public void EntryFormat_RoundTripsTheCanonicalFixture_AndRejectsUnknownSchemas()
    {
        var raw = File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "persistence", "ingress-v1.json"));
        var entry = InboxEntryCodec.Parse(raw);
        Assert.Equal(("ExampleOrg", "Orders", "5:actor;6:Orders;4:o-17", 17L), (entry.Scope, entry.Envelope.Target, entry.LaneKey, entry.LaneSeq));
        Assert.Equal(3, Assert.IsType<int>(entry.Envelope.Payload["quantity"]));
        Assert.Equal(123456789012L, Assert.IsType<long>(entry.Envelope.Payload["big"]));
        Assert.Equal(3.0, Assert.IsType<double>(entry.Envelope.Payload["rounded"]));
        Assert.Equal(InboxStatus.HandedOff, entry.Status);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 10, 0, 0, 123, TimeSpan.Zero), entry.Admission.AdmittedAtUtc);

        var reserialized = JsonNode.Parse(InboxEntryCodec.Serialize(entry));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(raw), reserialized), reserialized!.ToJsonString());
        Assert.Equal(entry, InboxEntryCodec.Parse(InboxEntryCodec.Serialize(entry)) with { Envelope = entry.Envelope });

        var future = raw.Replace("autoorg.ingress.v1", "autoorg.ingress.v2");
        Assert.Throws<InvalidDataException>(() => InboxEntryCodec.Parse(future));
    }

    [Fact]
    public void IngressBindings_ParseTheInboxBlock_WithValidation()
    {
        var parsed = OrgBindingsLoader.Parse("""
            [ingress]
            inbox = "on"
            mode = "async"
            sync_wait_sec = 25
            max_prefer_wait_sec = 30
            lane_release = "completed"
            max_lane_depth = 5
            max_depth = 50
            dispatch_concurrency = 4
            cascade_concurrency = 8
            lease_sec = 10
            max_attempts = 3
            retry_backoff_sec = [0.5, 20]
            on_poison = "block_lane"
            dedup_retention_hours = 2
            dead_retention_hours = 48
            require_idempotency_key = true
            accept_while_paused = true

            [ingress.targets.Slow]
            max_concurrency = 2
            """).Ingress!;
        Assert.True(parsed.InboxEnabled);
        Assert.Equal(("async", 25.0, 30.0, "completed", 5, 50), (parsed.Mode, parsed.SyncWaitSeconds, parsed.MaxPreferWaitSeconds, parsed.LaneRelease, parsed.MaxLaneDepth, parsed.MaxDepth));
        Assert.Equal((4, 8, 10.0, 3, 0.5, 20.0, "block_lane"), (parsed.DispatchConcurrency, parsed.CascadeConcurrency, parsed.LeaseSeconds, parsed.MaxAttempts, parsed.RetryBackoffMinSeconds, parsed.RetryBackoffMaxSeconds, parsed.OnPoison));
        Assert.True(parsed.RequireIdempotencyKey && parsed.AcceptWhilePaused);
        Assert.Equal(2, parsed.Targets!["Slow"].MaxConcurrency);

        var defaults = OrgBindingsLoader.Parse("[ingress]").Ingress!;
        Assert.True(defaults.InboxEnabled);
        Assert.Equal(("auto", "sync", 0.0, "handoff", 1000, 100_000, "skip"), (defaults.Inbox, defaults.Mode, defaults.SyncWaitSeconds, defaults.LaneRelease, defaults.MaxLaneDepth, defaults.MaxDepth, defaults.OnPoison));
        Assert.False(OrgBindingsLoader.Parse("[ingress]\ninbox = \"off\"").Ingress!.InboxEnabled);
        Assert.Equal(3, OrgBindingsLoader.Parse("[ingress.targets.X]\nmax_concurrency = 3").Ingress!.Targets!["X"].MaxConcurrency);

        foreach (var bad in new[]
        {
            "inbox = \"maybe\"", "inbox = on", "mode = \"fast\"", "lane_release = \"never\"", "on_poison = \"drop\"", "max_lane_depth = 0",
            "lease_sec = 0", "retry_backoff_sec = [5, 1]", "retry_backoff_sec = 3", "require_idempotency_key = yes", "sync_wait_sec = -1", "bogus = 1"
        })
            Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse($"[ingress]\n{bad}"));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[ingress.targets.X]\nlane_concurrency = 0"));
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.Parse("[ingress.targets.X]\nweight = 2"));
        var parsedLc = OrgBindingsLoader.Parse("[ingress.targets.Keyed]\nlane_concurrency = 2");
        Assert.Equal(2, parsedLc.Ingress!.Targets!["Keyed"].LaneConcurrency);
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.ValidateAgainstSpec(parsedLc, Bundle(LaneSource).Spec));
    }

    [Fact]
    public void PreferHeader_ResolvesTheWait()
    {
        var sync = IngressInboxOptions.From(new IngressBindingEntry(Inbox: "on"));
        Assert.Equal((null, null), sync.ResolveWait(null));
        Assert.Equal((TimeSpan.Zero, "respond-async"), sync.ResolveWait("respond-async"));
        Assert.Equal((TimeSpan.FromSeconds(5), "wait=5"), sync.ResolveWait("wait=5"));
        Assert.Equal((TimeSpan.FromSeconds(60), "wait=60"), sync.ResolveWait("wait=600"));
        Assert.Equal((TimeSpan.FromSeconds(2), "respond-async, wait=2"), sync.ResolveWait("respond-async, wait=2"));
        Assert.Equal((TimeSpan.FromSeconds(3), (string?)null), IngressInboxOptions.From(new IngressBindingEntry(Inbox: "on", SyncWaitSeconds: 3)).ResolveWait(""));
        Assert.Equal((TimeSpan.Zero, (string?)null), IngressInboxOptions.From(new IngressBindingEntry(Inbox: "on", Mode: "async")).ResolveWait(null));
    }

    [Fact]
    public void StoreFactory_FollowsActors_AndFailsFastForUnsupportedBackends()
    {
        Assert.IsType<InMemoryInboxStore>(InboxStoreFactory.Create(null, null));
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-f-{Guid.NewGuid():N}");
        try
        {
            Assert.IsType<JsonDirInboxStore>(InboxStoreFactory.Create(new ActorStoreBindingEntry("json_dir", dir), null));
            Assert.True(Directory.Exists(Path.Combine(dir, "_inbox", "entries")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        AutoOrg.Persistence.AzureStorage.AzureStoragePersistence.Register();
        AutoOrg.Persistence.Cosmos.CosmosPersistence.Register();
        AutoOrg.Persistence.Postgres.PostgresPersistence.Register();
        foreach (var backend in new[] { "cosmos", "azure_table", "postgres" })
            Assert.True(InboxStoreFactory.IsSupported(new ActorStoreBindingEntry(backend)));

        var plugin = new ActorStoreBindingEntry("plugin_without_inbox");
        Assert.Contains("needs an inbox store", Assert.Throws<NotSupportedException>(() => InboxStoreFactory.Create(plugin, null)).Message);
        Assert.Throws<NotSupportedException>(() => InboxStoreFactory.IsEnabled(new IngressBindingEntry(Inbox: "on"), plugin));
        var warnings = new List<string>();
        Assert.False(InboxStoreFactory.IsEnabled(null, plugin, warnings.Add));
        Assert.Contains("synchronous ingress path", Assert.Single(warnings));
        Assert.True(InboxStoreFactory.IsEnabled(null, null));
        Assert.False(InboxStoreFactory.IsEnabled(new IngressBindingEntry(Inbox: "off"), null));
    }

    [Fact]
    public void IngressDefaults_TurnTheInboxOn_WithGenerousLimits()
    {
        var parsed = OrgBindingsLoader.Parse("[ingress]\nmax_inflight = 0\n").Ingress!;
        foreach (var b in new[] { IngressBindingEntry.Default, parsed })
            Assert.Equal(("auto", true, 1000, 100_000, 0d), (b.Inbox, b.InboxEnabled, b.MaxLaneDepth, b.MaxDepth, b.SyncWaitSeconds));
        Assert.False(OrgBindingsLoader.Parse("[ingress]\ninbox = \"off\"\n").Ingress!.InboxEnabled);
    }

    // ==================== store contracts ====================

    [Fact]
    public Task InMemoryStore_PassesTheInboxContract()
    {
        var store = new InMemoryInboxStore();
        return InboxStoreContract.AssertAll(store, store, $"mem-{Guid.NewGuid():N}");
    }

    [Fact]
    public Task DocumentStore_PassesTheInboxContractAcrossReplicas()
    {
        var docs = new InMemoryInboxDocumentStore();
        return InboxStoreContract.AssertAll(new DocumentInboxStore(docs), new DocumentInboxStore(docs), "docs");
    }

    [Fact]
    public async Task DocumentStore_HoldsPayloadsAtTheIngressCap_WithinOneTableEntity()
    {
        var docs = new InMemoryInboxDocumentStore();
        await PersistenceProviderContractTests.AssertLargePayloads(new DocumentInboxStore(docs), new DocumentInboxStore(docs), "big");
        Assert.Equal(0, docs.Count);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(20_000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task DocumentStore_KeepsLargeOutputChunksWhileTheOutputLives_AndPurgesThemWithIt()
    {
        var docs = new InMemoryInboxDocumentStore();
        var clock = new ManualClock();
        var store = new DocumentInboxStore(docs, timeProvider: clock);
        var text = new string('x', 1024 * 1024 - 32);
        await store.AppendOutputAsync("out", new InboxOutput("o-1", "corr", "Echo", "Echoed", new Dictionary<string, object?> { ["text"] = text }, clock.Now, "root"));

        clock.Now += TimeSpan.FromHours(2);
        Assert.Equal(0, await store.PurgeExpiredAsync(TimeSpan.FromDays(1), 100));
        Assert.Equal(text, (await store.ListOutputsAsync("out", "corr", DateTimeOffset.MinValue)).Single().Payload["text"]);

        clock.Now += TimeSpan.FromDays(2);
        Assert.Equal(1, await store.PurgeExpiredAsync(TimeSpan.FromDays(1), 100));
        Assert.Equal(0, docs.Count);
    }

    private sealed class InterleavingDocs(IInboxDocumentStore inner) : IInboxDocumentStore
    {
        public Func<IReadOnlyList<InboxDocumentOp>, Task>? BeforeBatch { get; set; }
        public Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default) => inner.ReadAsync(pk, id, ct);
        public Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery query, CancellationToken ct = default) => inner.QueryAsync(query, ct);

        public async Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default)
        {
            if (BeforeBatch is { } hook) await hook(ops);
            return await inner.TryBatchAsync(pk, ops, ct);
        }
    }

    [Fact]
    public async Task DocumentStore_CapacityRejection_KeepsTheIndexOfAConcurrentAdmissionOfTheSameEnvelope()
    {
        var docs = new InMemoryInboxDocumentStore();
        var slow = new InterleavingDocs(docs);
        var first = new DocumentInboxStore(slow);
        var second = new DocumentInboxStore(docs);
        var e = InboxStoreContract.Entry("race", "dup-1", "L");
        InboxAdmitResult? rejected = null;
        slow.BeforeBatch = async ops =>
        {
            if (rejected is null && ops.Any(o => o.Id == DocumentInboxStore.EntryId("dup-1")))
                rejected = await second.TryAdmitAsync(e, new InboxLimits(0, 10));
        };

        Assert.Equal(InboxAdmitDecision.Admitted, (await first.TryAdmitAsync(e, new InboxLimits(10, 10))).Decision);
        Assert.Equal(InboxAdmitDecision.LaneFull, rejected!.Decision);
        Assert.NotNull(await second.GetAsync("race", "dup-1"));
        Assert.NotNull(await second.FindByReceiptAsync("race", e.ReceiptIdSha256));
        var claim = Assert.Single(await second.ClaimLaneHeadsAsync("race", "o", 1, TimeSpan.FromMinutes(1)));
        Assert.True(await second.TransitionAsync(claim, new InboxTransition.HandOff(InboxOutcome.Committed, "p")));
        Assert.True(await second.CompleteAsync("race", "dup-1", true, TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task DocumentStore_CapacityRejection_DropsOnlyTheReservationItCreated()
    {
        var docs = new InMemoryInboxDocumentStore();
        var slow = new InterleavingDocs(docs);
        var store = new DocumentInboxStore(slow);
        var e = InboxStoreContract.Entry("own", "own-1", "L");
        var limits = new InboxLimits(1, 10);
        var raced = false;
        slow.BeforeBatch = async ops =>
        {
            // Another lane entry lands between this admission's reservation and its lane write, filling the lane.
            if (!raced && ops.Any(o => o.Id == DocumentInboxStore.EntryId("own-1")))
            {
                raced = true;
                Assert.Equal(InboxAdmitDecision.Admitted, (await new DocumentInboxStore(docs).TryAdmitAsync(InboxStoreContract.Entry("own", "filler", "L"), limits)).Decision);
            }
        };
        Assert.Equal(InboxAdmitDecision.LaneFull, (await store.TryAdmitAsync(e, limits)).Decision);
        Assert.Null(await docs.ReadAsync(DocumentInboxStore.EnvelopePk("own", "own-1"), "env"));
        Assert.Null(await docs.ReadAsync(DocumentInboxStore.ReceiptPk("own", e.ReceiptIdSha256), "rcpt"));
        var corrected = InboxStoreContract.Entry("own", "own-1", "L", body: "corrected");
        Assert.Equal(InboxAdmitDecision.Admitted, (await store.TryAdmitAsync(corrected, new InboxLimits(10, 10))).Decision);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("purge")]
    public async Task DocumentStore_DeleteAndPurge_KeepTheIndexesOfAReadmissionThatTookOverTheReservation(string removal)
    {
        var docs = new InMemoryInboxDocumentStore();
        var slow = new InterleavingDocs(docs);
        var store = new DocumentInboxStore(slow);
        var other = new DocumentInboxStore(docs);
        var e = InboxStoreContract.Entry("readmit", "re-1", "L");
        Assert.Equal(InboxAdmitDecision.Admitted, (await store.TryAdmitAsync(e, new InboxLimits(10, 10))).Decision);
        var claim = Assert.Single(await store.ClaimLaneHeadsAsync("readmit", "o", 1, TimeSpan.FromMinutes(1)));
        Assert.True(await store.TransitionAsync(claim, new InboxTransition.HandOff(InboxOutcome.Committed, "p")));
        Assert.True(await store.CompleteAsync("readmit", "re-1", true, TimeSpan.Zero));

        InboxAdmitResult? readmitted = null;
        slow.BeforeBatch = async ops =>
        {
            // The entry is gone, its indexes not yet: another replica admits the same envelope again in between.
            if (readmitted is null && ops.Any(o => o.Kind == InboxDocumentOpKind.Delete && o.Id == "env"))
                readmitted = await other.TryAdmitAsync(e, new InboxLimits(10, 10));
        };
        if (removal == "delete") Assert.True(await store.DeleteAsync("readmit", "re-1"));
        else Assert.Equal(1, await store.PurgeExpiredAsync(TimeSpan.FromDays(1), 10));

        Assert.Equal(InboxAdmitDecision.Admitted, readmitted!.Decision);
        Assert.Equal(InboxStatus.Queued, (await other.GetAsync("readmit", "re-1"))!.Status);
        Assert.NotNull(await other.FindByReceiptAsync("readmit", e.ReceiptIdSha256));
        Assert.Equal(InboxAdmitDecision.Duplicate, (await other.TryAdmitAsync(e, new InboxLimits(10, 10))).Decision);
    }

    [Fact]
    public async Task StoreFailure_IsAnsweredWithAFixedMessage_ThatDoesNotEchoTheException()
    {
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [new BlockingTool()], new AutoRespondRoleTaskHandler());
        var port = GetFreePort();
        var store = new DocumentInboxStore(new FailingDocs(new InMemoryInboxDocumentStore()));
        await using var host = new OrgHttpIngressHost(engine, port, inboxBinding: new IngressBindingEntry(Inbox: "on"), inboxStore: store);
        host.Start();
        using var http = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/ingress/Slow/Work") { Content = new StringContent("""{"id":"K"}""", Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Sender", "Client");
        var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.DoesNotContain(FailingDocs.Secret, text);
        Assert.Equal("The inbox store is unavailable.", JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
    }

    private sealed class FailingDocs(IInboxDocumentStore inner) : IInboxDocumentStore
    {
        public const string Secret = "AccountKey=hunter2";
        public Task<InboxDocument?> ReadAsync(string pk, string id, CancellationToken ct = default)
            => id == "env" ? throw new InvalidOperationException($"connect failed: {Secret}") : inner.ReadAsync(pk, id, ct);
        public Task<IReadOnlyList<InboxDocument>> QueryAsync(InboxDocumentQuery query, CancellationToken ct = default) => inner.QueryAsync(query, ct);
        public Task<bool> TryBatchAsync(string pk, IReadOnlyList<InboxDocumentOp> ops, CancellationToken ct = default) => inner.TryBatchAsync(pk, ops, ct);
    }

    /// <summary>Golden layout shared with Python (`test_document_store_layout_matches_dotnet`), so both runtimes share one Table/Cosmos inbox.</summary>
    [Fact]
    public void DocumentStoreLayout_MatchesPython()
    {
        const string lk = "5:actor;5:Keyed;1:k";
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|s07", DocumentInboxStore.LanePk("Org", lk));
        Assert.Equal("l:76245d6f720d664e636f7be8cecdc225", DocumentInboxStore.LaneId(lk));
        Assert.Equal("q:76245d6f720d664e636f7be8cecdc225:9223372036854775800", DocumentInboxStore.SlotId(lk, 7));
        Assert.Equal("e:61ddabbff1eb14c794985b3ff77ff0b7", DocumentInboxStore.EntryId("env-1"));
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|e|61ddabbff1eb14c794985b3ff77ff0b7", DocumentInboxStore.EnvelopePk("Org", "env-1"));
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|r|ba7816bf8f01cfea414140de5dae2223", DocumentInboxStore.ReceiptPk("Org", "abc"));
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|o|84bae4db933bb6e48e3de43849eab73c", DocumentInboxStore.OutputPk("Org", "corr"));
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|k", DocumentInboxStore.SecretPk("Org"));
        Assert.True(string.CompareOrdinal(DocumentInboxStore.SlotId(lk, 8), DocumentInboxStore.SlotId(lk, 7)) < 0);
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|p|61ddabbff1eb14c794985b3ff77ff0b7", DocumentInboxStore.PayloadPk("Org", "env-1"));
        Assert.Equal("p:ab:0003", DocumentInboxStore.PayloadChunkId("ab", 3));
        Assert.Equal("b1ee7e9705a211e05e5433549e07f2b4|op|61ddabbff1eb14c794985b3ff77ff0b7", DocumentInboxStore.OutputPayloadPk("Org", "env-1"));
        Assert.Equal(["aaa", "😀b"], DocumentInboxStore.SplitUtf16("aaa😀b", 4));
        var payloadJson = InboxEntryCodec.SerializePayload(new Dictionary<string, object?> { ["t"] = "東<&>'+\"\\😀", ["f"] = 1.0, ["n"] = 2 });
        Assert.Equal("{\"t\":\"東<&>'+\\\"\\\\\\uD83D\\uDE00\",\"f\":1.0,\"n\":2}", payloadJson);
        Assert.Equal("99e78cca028929cae68d16ecb2eacbde", DocumentInboxStore.Hash(payloadJson));
    }

    [Fact]
    public async Task JsonDirStore_PassesTheInboxContract_AndSurvivesRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-{Guid.NewGuid():N}");
        try
        {
            var store = new JsonDirInboxStore(dir);
            await InboxStoreContract.AssertAll(store, store, "jd");

            var scope = "restart";
            foreach (var id in new[] { "r1", "r2", "r3" }) await store.TryAdmitAsync(InboxStoreContract.Entry(scope, id, "L"), new InboxLimits(10, 10));
            var r1 = (await store.TryClaimLaneAsync(scope, "L", "o", TimeSpan.FromMinutes(5)))!;
            Assert.True(await store.TransitionAsync(r1, new InboxTransition.HandOff(InboxOutcome.Committed, "p")));
            _ = await store.TryClaimLaneAsync(scope, "L", "o", TimeSpan.FromMinutes(5));
            var secret = await store.GetScopeSecretAsync(scope);
            await store.AppendOutputAsync(scope, new InboxOutput("o1", "corr-r1", "S", "Done", new Dictionary<string, object?>(), DateTimeOffset.UtcNow));

            var reopened = new JsonDirInboxStore(dir);
            Assert.Equal(InboxStatus.HandedOff, (await reopened.GetAsync(scope, "r1"))!.Status);
            var crashed = (await reopened.TryClaimLaneAsync(scope, "L", "o2", TimeSpan.FromMinutes(5)))!;
            Assert.Equal(("r2", 2), (crashed.Entry.EnvelopeId, crashed.Entry.Attempts));
            Assert.Equal(1, await reopened.LanePositionAsync(scope, "r3"));
            Assert.Equal(secret, await reopened.GetScopeSecretAsync(scope));
            Assert.Single(await reopened.ListOutputsAsync(scope, "corr-r1", DateTimeOffset.MinValue));
            Assert.Equal(InboxStatus.Dead, (await reopened.GetAsync("jd-dead", "s1"))!.Status);
            Assert.Equal(0, (await reopened.StatsAsync("jd-gc")).Lanes);
            Assert.Equal(1, (await reopened.StatsAsync(scope)).Lanes);
            Assert.Equal(4, (await reopened.TryAdmitAsync(InboxStoreContract.Entry("jd-reuse", "k4", "K"), new InboxLimits(10, 10))).Entry!.LaneSeq);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private sealed class FailingWritesInboxStore() : LocalInboxStore(null)
    {
        public bool FailEntries { get; set; }
        public bool FailOutputs { get; set; }
        public bool FailSecrets { get; set; }
        public byte[]? PersistedSecret { get; private set; }
        public override string Capabilities => "durable;single-writer;push-wakeup;fifo:strict";
        protected override void PersistEntry(InboxEntry entry) { if (FailEntries) throw new IOException("disk full"); }
        protected override void PersistOutput(string scope, InboxOutput output) { if (FailOutputs) throw new IOException("disk full"); }
        protected override void PersistSecret(string scope, byte[] secret)
        {
            if (FailSecrets) throw new IOException("disk full");
            PersistedSecret = secret;
        }
    }

    [Fact]
    public async Task LocalStore_CachesNothingWhoseWriteFailed()
    {
        var store = new FailingWritesInboxStore { FailEntries = true };
        var limits = new InboxLimits(10, 10);
        await Assert.ThrowsAsync<IOException>(() => store.TryAdmitAsync(InboxStoreContract.Entry("S", "e1", "L"), limits));
        Assert.Null(await store.GetAsync("S", "e1"));
        Assert.Equal((0L, 0L), ((await store.StatsAsync("S")).Depth, (await store.StatsAsync("S")).Lanes));
        store.FailEntries = false;
        Assert.Equal(InboxAdmitDecision.Admitted, (await store.TryAdmitAsync(InboxStoreContract.Entry("S", "e1", "L"), limits)).Decision);

        var claim = (await store.TryClaimLaneAsync("S", "L", "o", TimeSpan.FromMinutes(1)))!;
        store.FailEntries = true;
        await Assert.ThrowsAsync<IOException>(() => store.TransitionAsync(claim, new InboxTransition.HandOff(InboxOutcome.Committed, "p")));
        await Assert.ThrowsAsync<IOException>(() => store.TransitionAsync(claim, new InboxTransition.Dead("x", BlockLane: true, TimeSpan.FromHours(1))));
        Assert.Equal(InboxStatus.Leased, (await store.GetAsync("S", "e1"))!.Status);
        store.FailEntries = false;
        Assert.True(await store.TransitionAsync(claim, new InboxTransition.HandOff(InboxOutcome.Committed, "p")));

        var output = new InboxOutput("o1", "corr", "S", "Done", new Dictionary<string, object?>(), InboxEntryCodec.Truncate(DateTimeOffset.UtcNow));
        store.FailOutputs = true;
        await Assert.ThrowsAsync<IOException>(() => store.AppendOutputAsync("S", output));
        Assert.Empty(await store.ListOutputsAsync("S", "corr", DateTimeOffset.MinValue));
        store.FailOutputs = false;
        await store.AppendOutputAsync("S", output);
        Assert.Single(await store.ListOutputsAsync("S", "corr", DateTimeOffset.MinValue));

        store.FailSecrets = true;
        await Assert.ThrowsAsync<IOException>(() => store.GetScopeSecretAsync("S"));
        store.FailSecrets = false;
        var secret = await store.GetScopeSecretAsync("S");
        Assert.Equal(store.PersistedSecret, secret);
        Assert.Equal(secret, await store.GetScopeSecretAsync("S"));
    }

    [Fact]
    public async Task JsonDirStore_BlockLane_SurvivesACrashBetweenTheLaneAndEntryWrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-{Guid.NewGuid():N}");
        try
        {
            var store = new JsonDirInboxStore(dir);
            foreach (var id in new[] { "p1", "p2" }) await store.TryAdmitAsync(InboxStoreContract.Entry("S", id, "L"), new InboxLimits(10, 10));
            var claim = (await store.TryClaimLaneAsync("S", "L", "o", TimeSpan.FromMinutes(5)))!;
            Assert.True(await store.TransitionAsync(claim, new InboxTransition.Dead("boom", BlockLane: true, TimeSpan.FromHours(1))));
            Assert.Null(await new JsonDirInboxStore(dir).TryClaimLaneAsync("S", "L", "o2", TimeSpan.FromMinutes(5)));

            // A crash after the blocked lane was written but before the dead entry: the head is still leased on disk.
            var entryFile = Path.Combine(dir, "entries", InboxEntryCodec.Sha256Hex(IngressLane.EncodeLengthPrefixed("S", "p1"))[..40] + ".json");
            File.WriteAllText(entryFile, InboxEntryCodec.Serialize(claim.Entry));
            var again = (await new JsonDirInboxStore(dir).TryClaimLaneAsync("S", "L", "o2", TimeSpan.FromMinutes(5)))!;
            Assert.Equal(("p1", 2), (again.Entry.EnvelopeId, again.Entry.Attempts));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ==================== engine handoff ====================

    [Fact]
    public async Task Handoff_ReturnsAtTheReceiverCommit_WhileTheDescendantIsStillPending()
    {
        var tool = new BlockingTool();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        var env = new OrgEnvelope("env-k1", "c-1", "Client", "Front", "Kick", Id("K"));

        var handoff = await engine.SubmitExternalWithHandoffAsync(env).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(InboxOutcome.Committed, handoff.Outcome);
        Assert.Equal(1, engine.GetActorState("Front", "K")!["kicks"]);
        var pending = Assert.Single(handoff.Pending);
        Assert.Equal(("Front", "K"), (pending.Actor.Name, pending.Key));
        Assert.Equal(0, tool.Entered);

        var cascade = engine.DeliverPendingAsync(handoff);
        await Eventually(() => tool.Entered == 1, "the descendant to start");
        Assert.False(cascade.IsCompleted);
        tool.Release.TrySetResult();
        await cascade.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, engine.GetActorState("Slow", "K")!["done"]);
        Assert.Single(engine.GetExternalOutputs("c-1"));

        var redelivered = await engine.SubmitExternalWithHandoffAsync(env);
        Assert.Equal(InboxOutcome.DuplicateIgnored, redelivered.Outcome);
        Assert.Empty(redelivered.Pending);
        Assert.Equal(1, engine.GetActorState("Front", "K")!["kicks"]);
    }

    [Fact]
    public async Task Handoff_CrashBeforeTheCascade_IsRecoveredFromTheDurableBatch()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-handoff-{Guid.NewGuid():N}");
        var actors = new ActorStoreBindingEntry("json_dir", dir);
        try
        {
            var tool = new BlockingTool();
            tool.Release.TrySetResult();
            await using (var first = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(actors: actors), [tool], new AutoRespondRoleTaskHandler()))
            {
                var handoff = await first.SubmitExternalWithHandoffAsync(new OrgEnvelope("env-c1", "c-crash", "Client", "Front", "Kick", Id("K")));
                Assert.Single(handoff.Pending);
            }

            await using var second = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(actors: actors), [tool], new AutoRespondRoleTaskHandler());
            Assert.Null(second.GetActorState("Slow", "K"));
            Assert.True(await second.RecoverPendingOutboxesAsync() > 0);
            Assert.Equal(1, second.GetActorState("Slow", "K")!["done"]);
            Assert.Equal(1, second.GetActorState("Front", "K")!["kicks"]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Handoff_ForAgentsAndStatelessActors_WaitsForTheLocalDrain()
    {
        var tool = new BlockingTool();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        var stateless = engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("env-s1", "c-s", "Client", "Relay", "Kick", Id("S")));
        await Eventually(() => tool.Entered == 1, "the relayed descendant to run");
        await Task.Delay(100);
        Assert.False(stateless.IsCompleted);
        tool.Release.TrySetResult();
        var statelessHandoff = await stateless.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(InboxOutcome.StatelessCompleted, statelessHandoff.Outcome);
        Assert.Empty(statelessHandoff.Pending);
        Assert.Equal(1, engine.GetActorState("Slow", "S")!["done"]);

        var chat = new BlockingChatClient();
        await using var agents = new OrgFabricEngine(Bundle(AgentSource), ProofPolicy.DevBfs, Config(), [], new AutoRespondRoleTaskHandler());
        agents.RegisterExternalAgent("Helper", shell => new ChatClientAgent(chat, instructions: shell.CompiledInstructions, name: shell.AgentName));
        var agent = agents.SubmitExternalWithHandoffAsync(new OrgEnvelope("env-a1", "c-a", "User", "Helper", "Ask", new Dictionary<string, object?> { ["topic"] = "T" }));
        await Eventually(() => chat.Calls == 1, "the agent run to start");
        await Task.Delay(100);
        Assert.False(agent.IsCompleted);
        chat.Release.TrySetResult();
        Assert.Equal(InboxOutcome.AgentCompleted, (await agent.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
    }

    [Fact]
    public async Task Handoff_ForwardedRoot_AnswersAtTheOwnersCommit_UnlessTheCascadeIsAwaited()
    {
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [new BlockingTool()], new AutoRespondRoleTaskHandler());
        var calls = new ConcurrentQueue<(string Actor, bool CommitOnly, bool InboxRoot, bool Await)>();
        engine.ClusterActorForwarder = (hop, _) =>
        {
            calls.Enqueue((hop.ActorName, hop.ReceiverCommitOnly, hop.InboxRoot, hop.AwaitCascade));
            return Task.FromResult(hop.ActorName == "Front" ? new ActorForwardResult() : null);
        };

        var atCommit = await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("env-f1", "c-f1", "Client", "Front", "Kick", Id("K")));
        Assert.True(atCommit.CascadeOnOwner);
        Assert.Empty(atCommit.Pending);
        Assert.Equal(("Front", true, true, false), Assert.Single(calls));

        calls.Clear();
        var awaited = await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("env-f2", "c-f2", "Client", "Front", "Kick", Id("K")), awaitForwardedCascade: true);
        Assert.False(awaited.CascadeOnOwner);
        Assert.Equal(("Front", false, false, true), Assert.Single(calls));

        // A local root's descendants forwarded during an awaited cascade also wait for the owner's drain.
        calls.Clear();
        engine.ClusterActorForwarder = (hop, _) =>
        {
            calls.Enqueue((hop.ActorName, hop.ReceiverCommitOnly, hop.InboxRoot, hop.AwaitCascade));
            return Task.FromResult(hop.ActorName == "Slow" ? new ActorForwardResult() : null);
        };
        var local = await engine.SubmitExternalWithHandoffAsync(new OrgEnvelope("env-f3", "c-f3", "Client", "Front", "Kick", Id("L")));
        Assert.False(local.CascadeOnOwner);
        calls.Clear();
        await engine.DeliverPendingAsync(local, awaitForwardedCascade: true);
        Assert.Equal(("Slow", false, false, true), Assert.Single(calls));
    }

    private sealed class SharedMemoryInboxStore() : LocalInboxStore(null)
    {
        public override string Capabilities => "durable;multi-writer;push-wakeup;fifo:strict";
    }

    [Fact]
    public async Task Dispatcher_LeavesAnOwnerDrainedRootHandedOff_UntilTheOwnerCompletesIt()
    {
        var engine = new FakeEngine(Bundle(LaneSource))
        {
            Handler = (_, _) => Task.FromResult(new IngressHandoff(InboxOutcome.Committed, [], "owner-pod", CascadeOnOwner: true))
        };
        var store = new SharedMemoryInboxStore();
        await using var ingress = new IngressInbox(engine, store, new IngressBindingEntry(Inbox: "on"), podId: "ingress-pod");
        await using var owner = new IngressInbox(new FakeEngine(Bundle(LaneSource)), store, new IngressBindingEntry(Inbox: "on"), podId: "owner-pod");
        await Admit(ingress, "R-1", "K");
        ingress.Start();
        await EventuallyAsync(async () => (await store.GetAsync(ingress.Scope, "R-1"))?.Status == InboxStatus.HandedOff, "the handoff");
        Assert.Equal(("R-1", false), Assert.Single(engine.Submits));
        await Task.Delay(300);
        Assert.Equal(InboxStatus.HandedOff, (await store.GetAsync(ingress.Scope, "R-1"))!.Status);
        Assert.Equal(InboxStatus.HandedOff, (await ingress.WaitForTerminalAsync("R-1", TimeSpan.FromMilliseconds(200)))!.Status);

        var waiter = ingress.WaitForTerminalAsync("R-1", TimeSpan.FromSeconds(10));
        Assert.True(await owner.CompleteForwardedRootAsync("R-1"));
        var done = (await waiter)!;
        Assert.Equal((InboxStatus.Completed, true), (done.Status, done.OutputsComplete));
        Assert.False(await owner.CompleteForwardedRootAsync("R-1"));
        Assert.False(await owner.CompleteForwardedRootAsync("unknown"));
    }

    [Theory]
    [InlineData("handoff", false, true)]
    [InlineData("completed", true, true)]
    [InlineData("handoff", true, false)]
    public async Task Dispatcher_AwaitsForwardedCascades_UnlessAnOwnerCanCompleteTheSharedEntry(string laneRelease, bool sharedStore, bool expectAwait)
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        IInboxStore store = sharedStore ? new SharedMemoryInboxStore() : new InMemoryInboxStore();
        await using var inbox = new IngressInbox(engine, store, new IngressBindingEntry(Inbox: "on", LaneRelease: laneRelease));
        await Admit(inbox, "A-1", "K");
        inbox.Start();
        Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync("A-1", TimeSpan.FromSeconds(10)))!.Status);
        Assert.Equal(("A-1", expectAwait), Assert.Single(engine.Submits));
    }

    // ==================== dispatcher ====================

#pragma warning disable CS0067
    private sealed class FakeEngine(OrgBundle bundle) : IOrgIngressEngine
    {
        public OrgBundle ActiveBundle => bundle;
        public event Action<ExternalOutputEvent>? OnExternalOutput;
        public event Func<ExternalOutputEvent, CancellationToken, Task>? DeliverExternalOutput;
        public Func<OrgEnvelope, CancellationToken, Task<IngressHandoff>> Handler { get; set; } =
            (_, _) => Task.FromResult(new IngressHandoff(InboxOutcome.Committed, [], ""));
        public ConcurrentQueue<string> Events { get; } = new();
        public ConcurrentQueue<(string EnvelopeId, bool AwaitForwarded)> Submits { get; } = new();

        public Task SubmitExternalAsync(string correlationId, string externalSender, string target, string msgType,
            Dictionary<string, object?> payload, string? envelopeId = null, CancellationToken ct = default,
            bool receiverCommitOnly = false, bool ingressRoot = false) => throw new NotSupportedException();

        public Task<IngressHandoff> SubmitExternalWithHandoffAsync(OrgEnvelope envelope, CancellationToken ct = default, bool awaitForwardedCascade = false)
        {
            Submits.Enqueue((envelope.EnvelopeId, awaitForwardedCascade));
            return Handler(envelope, ct);
        }
        public Func<IngressHandoff, CancellationToken, Task<bool>> Deliver { get; set; } = (_, _) => Task.FromResult(true);
        public Task<bool> DeliverPendingAsync(IngressHandoff handoff, CancellationToken ct = default, bool awaitForwardedCascade = false) => Deliver(handoff, ct);
        public void RecordIngressEvent(string correlationId, string kind, string detail) => Events.Enqueue(kind);
    }
#pragma warning restore CS0067

    private static readonly string LaneSource = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "ingress", "lane-vectors.json")))
        .RootElement.GetProperty("aorg").GetString()!;

    private static async Task<IngressAdmitted> Admit(IngressInbox inbox, string id, string key, string body = "b")
        => await inbox.AdmitAsync(new IngressSubmission(new OrgEnvelope(id, $"c-{id}", "Client", "Keyed", "Ping", Id(key)), InboxEntryCodec.Sha256Hex(body), "pod"));

    [Fact]
    public async Task InvalidIdIsRefusedBeforeInboxAdmission()
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on"));
        foreach (var correlation in new[] { null, "", "  " })
        {
            var env = new OrgEnvelope("A-1", correlation!, "Client", "Keyed", "Ping", Id("K"));
            var invalid = await Assert.ThrowsAsync<IngressRejectedException>(() =>
                inbox.AdmitAsync(new IngressSubmission(env, InboxEntryCodec.Sha256Hex("b"), "pod")));
            Assert.Equal((400, IngressRejectedException.InvalidPayload), (invalid.StatusCode, invalid.Code));
        }
        var error = await Assert.ThrowsAsync<IngressRejectedException>(() => Admit(inbox, "A-1", ""));
        Assert.Equal((400, IngressRejectedException.InvalidPayload), (error.StatusCode, error.Code));
        Assert.False((await Admit(inbox, "A-1", "K")).Duplicate);
    }

    [Fact]
    public async Task Dispatcher_RunsLanesInFifoOrder_OneAtATime_AndLanesInParallel()
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        var order = new ConcurrentDictionary<string, ConcurrentQueue<string>>();
        var running = new ConcurrentDictionary<string, int>();
        int maxPerKey = 0;
        var bothHeadsRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int heads = 0;
        engine.Handler = async (env, ct) =>
        {
            var key = (string)env.Payload["id"]!;
            var now = running.AddOrUpdate(key, 1, (_, n) => n + 1);
            InterlockedMax(ref maxPerKey, now);
            order.GetOrAdd(key, _ => new()).Enqueue(env.EnvelopeId);
            if (env.EnvelopeId is "K-0" or "L-0")
            {
                if (Interlocked.Increment(ref heads) == 2) bothHeadsRunning.TrySetResult();
                await bothHeadsRunning.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            await Task.Delay(5, ct);
            running.AddOrUpdate(key, 0, (_, n) => n - 1);
            return new IngressHandoff(InboxOutcome.Committed, [], "");
        };
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on", DispatchConcurrency: 4));
        for (var i = 0; i < 6; i++)
        {
            await Admit(inbox, $"K-{i}", "K");
            await Admit(inbox, $"L-{i}", "L");
        }
        inbox.Start();
        foreach (var id in Enumerable.Range(0, 6).SelectMany(i => new[] { $"K-{i}", $"L-{i}" }))
            Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync(id, TimeSpan.FromSeconds(15)))!.Status);
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"K-{i}"), order["K"]);
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"L-{i}"), order["L"]);
        Assert.Equal(1, maxPerKey);
        Assert.True(bothHeadsRunning.Task.IsCompletedSuccessfully);
        Assert.Contains("INGRESS_QUEUED", engine.Events);
        Assert.Contains("INGRESS_HANDOFF", engine.Events);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    /// <summary>Holds every lease renewal until released, simulating a dispatcher stalled past its lease.</summary>
    /// <summary>Forwards every call to <c>inner</c>; tests override the calls they slow down or observe.</summary>
    private class DelegatingInboxStore(IInboxStore inner) : IInboxStore
    {
        public virtual string Capabilities => inner.Capabilities;
        public virtual TimeSpan SafetyReconcileInterval => inner.SafetyReconcileInterval;
        public virtual Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default) => inner.TryAdmitAsync(entry, limits, ct);
        public virtual Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease, IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default) => inner.ClaimLaneHeadsAsync(scope, owner, max, lease, excludedTargets, ct);
        public virtual Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default) => inner.TryClaimLaneAsync(scope, laneKey, owner, lease, ct);
        public virtual Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(claim, lease, ct);
        public virtual Task<bool> TransitionAsync(InboxClaim claim, InboxTransition transition, CancellationToken ct = default) => inner.TransitionAsync(claim, transition, ct);
        public virtual Task ReleaseAsync(InboxClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(claim, ct);
        public virtual Task<bool> CompleteAsync(string scope, string envelopeId, bool outputsComplete, TimeSpan retention, CancellationToken ct = default) => inner.CompleteAsync(scope, envelopeId, outputsComplete, retention, ct);
        public virtual Task<bool> RenewHandoffAsync(string scope, string envelopeId, TimeSpan lease, CancellationToken ct = default) => inner.RenewHandoffAsync(scope, envelopeId, lease, ct);
        public virtual Task<InboxEntry?> GetAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.GetAsync(scope, envelopeId, ct);
        public virtual Task<InboxEntry?> FindByReceiptAsync(string scope, string receiptIdSha256, CancellationToken ct = default) => inner.FindByReceiptAsync(scope, receiptIdSha256, ct);
        public virtual Task<long?> LanePositionAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.LanePositionAsync(scope, envelopeId, ct);
        public virtual Task<InboxStats> StatsAsync(string scope, int topLanes = 10, CancellationToken ct = default) => inner.StatsAsync(scope, topLanes, ct);
        public virtual Task<InboxPage> ListAsync(string scope, string? status, string? cursor, int limit, CancellationToken ct = default) => inner.ListAsync(scope, status, cursor, limit, ct);
        public virtual Task<bool> RequeueAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.RequeueAsync(scope, envelopeId, ct);
        public virtual Task<bool> CancelAsync(string scope, string envelopeId, TimeSpan retention, CancellationToken ct = default) => inner.CancelAsync(scope, envelopeId, retention, ct);
        public virtual Task<bool> DeleteAsync(string scope, string envelopeId, CancellationToken ct = default) => inner.DeleteAsync(scope, envelopeId, ct);
        public virtual Task AppendOutputAsync(string scope, InboxOutput output, CancellationToken ct = default) => inner.AppendOutputAsync(scope, output, ct);
        public virtual Task<IReadOnlyList<InboxOutput>> ListOutputsAsync(string scope, string correlationId, DateTimeOffset since, CancellationToken ct = default) => inner.ListOutputsAsync(scope, correlationId, since, ct);
        public virtual Task<int> SweepHandedOffAsync(string scope, TimeSpan olderThan, TimeSpan retention, CancellationToken ct = default) => inner.SweepHandedOffAsync(scope, olderThan, retention, ct);
        public virtual Task<int> PurgeExpiredAsync(TimeSpan outputRetention, int max, CancellationToken ct = default) => inner.PurgeExpiredAsync(outputRetention, max, ct);
        public virtual Task<int> DeleteScopeAsync(string scope, CancellationToken ct = default) => inner.DeleteScopeAsync(scope, ct);
        public virtual Task<byte[]> GetScopeSecretAsync(string scope, CancellationToken ct = default) => inner.GetScopeSecretAsync(scope, ct);
        public virtual Task StartWakeupListenerAsync(Action<string> onReady, CancellationToken ct = default) => inner.StartWakeupListenerAsync(onReady, ct);
    }

    private sealed class StalledAdmission(IInboxStore inner, bool ignoreCancellation = false) : DelegatingInboxStore(inner)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<InboxAdmitResult> TryAdmitAsync(InboxEntry entry, InboxLimits limits, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            var token = ignoreCancellation ? CancellationToken.None : ct;
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return await base.TryAdmitAsync(entry, limits, token);
        }
    }

    [Fact]
    public async Task ShutdownStopsClaimingAndCancelsAStalledAdmissionAtGrace()
    {
        var store = new StalledAdmission(new InMemoryInboxStore());
        await using var inbox = new IngressInbox(new FakeEngine(Bundle(LaneSource)), store, new IngressBindingEntry(Inbox: "on"));
        inbox.Start();
        var pending = Admit(inbox, "old", "K");
        await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopped = inbox.StopAsync(TimeSpan.FromMilliseconds(100));
        Assert.False(inbox.Dispatcher.Running);
        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        var rejected = await Assert.ThrowsAsync<IngressRejectedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(IngressRejectedException.ShuttingDown, rejected.Code);
        Assert.Null(await store.GetAsync(inbox.Scope, "old"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiringScopeWaitsForInflightAdmissionBeforeRemountOrPurge(bool purge)
    {
        var store = new StalledAdmission(new InMemoryInboxStore(), ignoreCancellation: true);
        await using var inbox = new IngressInbox(new FakeEngine(Bundle(LaneSource)), store, new IngressBindingEntry(Inbox: "on"));
        var pending = Admit(inbox, "old", "K");
        await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await inbox.StopAsync(TimeSpan.Zero).WaitAsync(TimeSpan.FromSeconds(5));
        var stopped = purge ? inbox.DeleteScopeAsync() : inbox.DisposeAsync().AsTask();
        Assert.False(stopped.IsCompleted);
        await Assert.ThrowsAsync<IngressRejectedException>(() => Admit(inbox, "late", "K"));
        store.Resume.TrySetResult();
        await pending;
        await stopped;
        var entry = await store.GetAsync(inbox.Scope, "old");
        if (purge) Assert.Null(entry);
        else Assert.Equal(InboxStatus.Queued, entry!.Status);
    }

    private sealed class StalledRenewals(IInboxStore inner) : DelegatingInboxStore(inner)
    {
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<bool> RenewAsync(InboxClaim claim, TimeSpan lease, CancellationToken ct = default)
        {
            await Resume.Task.WaitAsync(ct);
            return await base.RenewAsync(claim, lease, ct);
        }
    }

    private sealed class SlowClaims(IInboxStore inner) : DelegatingInboxStore(inner)
    {
        public override async Task<InboxClaim?> TryClaimLaneAsync(string scope, string laneKey, string owner, TimeSpan lease, CancellationToken ct = default)
        {
            await Task.Delay(50, ct);
            return await base.TryClaimLaneAsync(scope, laneKey, owner, lease, ct);
        }
        public override async Task<IReadOnlyList<InboxClaim>> ClaimLaneHeadsAsync(string scope, string owner, int max, TimeSpan lease, IReadOnlyCollection<string>? excludedTargets = null, CancellationToken ct = default)
        {
            await Task.Delay(50, ct);
            return await base.ClaimLaneHeadsAsync(scope, owner, max, lease, excludedTargets, ct);
        }
    }

    private static FakeEngine ConcurrencyProbe(Action onEnter, Action onExit)
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        engine.Handler = async (_, ct) =>
        {
            onEnter();
            try { await Task.Delay(100, ct); }
            finally { onExit(); }
            return new IngressHandoff(InboxOutcome.Committed, [], "");
        };
        return engine;
    }

    [Fact]
    public async Task Dispatcher_InlineAndLoopClaimsShareTheReservedSlots_UnderConcurrentAdmissions()
    {
        int running = 0, max = 0;
        var engine = ConcurrencyProbe(() => InterlockedMax(ref max, Interlocked.Increment(ref running)), () => Interlocked.Decrement(ref running));
        await using var inbox = new IngressInbox(engine, new SlowClaims(new InMemoryInboxStore()), new IngressBindingEntry(Inbox: "on", DispatchConcurrency: 1));
        inbox.Start();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => Admit(inbox, $"A-{i}", $"K{i}"))));
        foreach (var i in Enumerable.Range(0, 8))
            Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync($"A-{i}", TimeSpan.FromSeconds(20)))!.Status);
        Assert.Equal(1, max);
        await Eventually(() => inbox.Dispatcher.Dispatching == 0, "every reserved slot to be returned");
    }

    [Fact]
    public async Task Dispatcher_ClaimBatchesNeverExceedATargetsRemainingCapacity()
    {
        int running = 0, max = 0;
        var engine = ConcurrencyProbe(() => InterlockedMax(ref max, Interlocked.Increment(ref running)), () => Interlocked.Decrement(ref running));
        var binding = new IngressBindingEntry(Inbox: "on", DispatchConcurrency: 16,
            Targets: new Dictionary<string, IngressTargetEntry> { ["Keyed"] = new(MaxConcurrency: 1) });
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), binding);
        foreach (var i in Enumerable.Range(0, 6)) await Admit(inbox, $"B-{i}", $"K{i}");
        inbox.Start();
        foreach (var i in Enumerable.Range(0, 6))
            Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync($"B-{i}", TimeSpan.FromSeconds(20)))!.Status);
        Assert.Equal(1, max);
    }

    [Fact]
    public async Task Dispatcher_IsFencedOutAfterATakeover_AndNeverMovesTheNewHoldersHead()
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Handler = async (_, _) =>
        {
            entered.TrySetResult();
            await releaseStale.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new IngressHandoff(InboxOutcome.Committed, [], "stale-pod");
        };
        var inner = new InMemoryInboxStore();
        var store = new StalledRenewals(inner);
        await using var inbox = new IngressInbox(engine, store, new IngressBindingEntry(Inbox: "on", LeaseSeconds: 0.3, DispatchConcurrency: 1));
        inbox.Start();
        var admitted = await Admit(inbox, "F-1", "K");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(500);
        var takeover = await inner.TryClaimLaneAsync(inbox.Scope, admitted.Entry.LaneKey, "other-pod", TimeSpan.FromSeconds(30));
        Assert.NotNull(takeover);
        Assert.Equal(2, takeover.Entry.Attempts);
        releaseStale.TrySetResult();
        store.Resume.TrySetResult();
        await Eventually(() => engine.Events.Contains("INGRESS_LEASE_LOST"), "the stale dispatcher to be fenced out");
        Assert.Equal(InboxStatus.Leased, (await inner.GetAsync(inbox.Scope, "F-1"))!.Status);

        Assert.True(await inner.TransitionAsync(takeover, new InboxTransition.HandOff(InboxOutcome.DuplicateIgnored, "other-pod")));
        var final = (await inner.GetAsync(inbox.Scope, "F-1"))!;
        Assert.Equal((InboxStatus.HandedOff, "other-pod"), (final.Status, final.ExecutedPod));
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("block_lane")]
    public async Task Dispatcher_RetriesWithBackoff_ThenDeadLetters_PerPoisonPolicy(string onPoison)
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        var attempts = new ConcurrentDictionary<string, int>();
        engine.Handler = (env, _) =>
        {
            attempts.AddOrUpdate(env.EnvelopeId, 1, (_, n) => n + 1);
            return env.EnvelopeId == "poison"
                ? throw new InvalidOperationException("transient store failure")
                : Task.FromResult(new IngressHandoff(InboxOutcome.Committed, [], ""));
        };
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(),
            new IngressBindingEntry(Inbox: "on", MaxAttempts: 3, RetryBackoffMinSeconds: 0.05, RetryBackoffMaxSeconds: 0.1, OnPoison: onPoison));
        await Admit(inbox, "poison", "K");
        await Admit(inbox, "next", "K");
        inbox.Start();

        var dead = (await inbox.WaitForTerminalAsync("poison", TimeSpan.FromSeconds(10)))!;
        Assert.Equal((InboxStatus.Dead, 3, "transient store failure"), (dead.Status, dead.Attempts, dead.LastError));
        Assert.Equal(3, attempts["poison"]);
        Assert.Contains("INGRESS_RETRY", engine.Events);
        Assert.Contains("INGRESS_DEAD", engine.Events);

        if (onPoison == "skip")
        {
            Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync("next", TimeSpan.FromSeconds(10)))!.Status);
            return;
        }
        await Task.Delay(400);
        Assert.Equal(InboxStatus.Queued, (await inbox.Store.GetAsync(inbox.Scope, "next"))!.Status);
        Assert.False(attempts.ContainsKey("next"));
        Assert.True(await inbox.Store.DeleteAsync(inbox.Scope, "poison"));
        inbox.Dispatcher.Signal();
        Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync("next", TimeSpan.FromSeconds(10)))!.Status);
    }

    [Fact]
    public async Task Dispatcher_FailsNonRetryableViolations_WithoutRetrying()
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        var calls = 0;
        engine.Handler = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new OrgSecurityViolationException("C001: ensures violated: total >= 0");
        };
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on"));
        await Admit(inbox, "bad", "K");
        inbox.Start();
        var failed = (await inbox.WaitForTerminalAsync("bad", TimeSpan.FromSeconds(10)))!;
        Assert.Equal((InboxStatus.Failed, InboxOutcome.EnsuresViolation), (failed.Status, failed.Outcome));
        Assert.Equal(422, IngressInbox.TerminalStatusCode(failed));
        Assert.Equal(1, calls);
        Assert.Equal(InboxOutcome.AclDenied, IngressDispatcher.ClassifyViolation("OrgFabric Routing ACL Deny: x"));
        Assert.Equal(InboxOutcome.BudgetExceeded, IngressDispatcher.ClassifyViolation("Budget 'b' exceeded before tool call"));
    }

    [Theory]
    [InlineData("handoff")]
    [InlineData("completed")]
    public async Task Dispatcher_FailsARootTheReceiversBudgetRefused(string laneRelease)
    {
        var engine = new FakeEngine(Bundle(LaneSource))
        {
            Handler = (_, _) => Task.FromResult(new IngressHandoff(InboxOutcome.BudgetExceeded, [], ""))
        };
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on", LaneRelease: laneRelease));
        await Admit(inbox, "over", "K");
        inbox.Start();
        var failed = (await inbox.WaitForTerminalAsync("over", TimeSpan.FromSeconds(10)))!;
        Assert.Equal((InboxStatus.Failed, InboxOutcome.BudgetExceeded, 1), (failed.Status, failed.Outcome, failed.Attempts));
        Assert.Equal(422, IngressInbox.TerminalStatusCode(failed));
        Assert.Equal("Budget exceeded for correlation 'c-over' at 'Keyed'.", IngressInbox.PublicError(failed));
    }

    [Theory]
    [InlineData("handoff", false, false)]
    [InlineData("handoff", true, true)]
    [InlineData("completed", false, false)]
    [InlineData("completed", true, true)]
    [InlineData("handoff", true, false)]
    public async Task Dispatcher_ClaimsCompleteOutputsOnlyWhenThisCallDeliveredTheWholeCascade(string laneRelease, bool delivered, bool incomplete)
    {
        var engine = new FakeEngine(Bundle(LaneSource))
        {
            Handler = (env, _) => Task.FromResult(new IngressHandoff(InboxOutcome.Committed, [], "", RootEnvelopeId: env.EnvelopeId, Incomplete: incomplete)),
            Deliver = (_, _) => Task.FromResult(delivered)
        };
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on", LaneRelease: laneRelease));
        await Admit(inbox, "H-1", "K");
        inbox.Start();
        await EventuallyAsync(async () => (await inbox.Store.GetAsync(inbox.Scope, "H-1"))?.Status == InboxStatus.Completed, "completion");
        var done = (await inbox.Store.GetAsync(inbox.Scope, "H-1"))!;
        Assert.Equal(delivered && !incomplete, done.OutputsComplete);
    }

    [Fact]
    public async Task Dispatcher_SweepLeavesALiveCascade_AndCompletesAnAbandonedOne()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new FakeEngine(Bundle(LaneSource))
        {
            Handler = (env, _) => Task.FromResult(new IngressHandoff(InboxOutcome.Committed, [], "", RootEnvelopeId: env.EnvelopeId)),
            Deliver = async (h, ct) =>
            {
                if (h.RootEnvelopeId != "live") throw new InvalidOperationException("deliverer crashed");
                await release.Task.WaitAsync(ct);
                return true;
            }
        };
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on", LeaseSeconds: 1.5));
        inbox.Dispatcher.HandoffSweepAge = TimeSpan.FromMilliseconds(50);
        inbox.Dispatcher.HousekeepingInterval = TimeSpan.FromMilliseconds(50);
        await Admit(inbox, "live", "K");
        await Admit(inbox, "abandoned", "L");
        inbox.Start();
        var swept = (await inbox.WaitForTerminalAsync("abandoned", TimeSpan.FromSeconds(10)))!;
        Assert.Equal((InboxStatus.Completed, false), (swept.Status, swept.OutputsComplete));
        await Task.Delay(1000);
        Assert.Equal(InboxStatus.HandedOff, (await inbox.Store.GetAsync(inbox.Scope, "live"))!.Status);
        release.TrySetResult();
        var done = (await inbox.WaitForTerminalAsync("live", TimeSpan.FromSeconds(10)))!;
        Assert.Equal((InboxStatus.Completed, true), (done.Status, done.OutputsComplete));
    }

    [Fact]
    public async Task Handoff_ReportsSkippedBatches_AndDuplicateReplaysWhoseFirstDeliveryIsPending()
    {
        var tool = new BlockingTool();
        tool.Release.TrySetResult();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        var env = new OrgEnvelope("env-skip", "c-skip", "Client", "Front", "Kick", Id("K"));
        var handoff = await engine.SubmitExternalWithHandoffAsync(env);
        Assert.Equal((env.EnvelopeId, false), (handoff.RootEnvelopeId, handoff.Incomplete));
        var batch = Assert.Single(handoff.Pending).Batch;
        Assert.True(await engine.ActorStore.TryClaimBatchAsync("Front", "K", batch.BatchId, "other-deliverer", TimeSpan.FromMinutes(1)));
        Assert.False(await engine.DeliverPendingAsync(handoff));

        var replay = await engine.SubmitExternalWithHandoffAsync(env);
        Assert.Equal((InboxOutcome.DuplicateIgnored, true), (replay.Outcome, replay.Incomplete));

        await engine.ActorStore.ReleaseBatchClaimAsync("Front", "K", batch.BatchId, "other-deliverer");
        Assert.True(await engine.DeliverPendingAsync(handoff));
        Assert.False((await engine.SubmitExternalWithHandoffAsync(env)).Incomplete);
    }

    [Fact]
    public async Task Inbox_ReceiptsReturnOnlyTheEntrysOwnOutputs_WhenAnotherClientReusesItsCorrelationId()
    {
        var tool = new BlockingTool();
        tool.Release.TrySetResult();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on"));
        inbox.Start();
        var mine = await inbox.AdmitAsync(new IngressSubmission(new OrgEnvelope("a-1", "shared", "Client", "Front", "Kick", Id("A")), "ha", "pod"));
        Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync("a-1", TimeSpan.FromSeconds(10)))!.Status);
        var theirs = await inbox.AdmitAsync(new IngressSubmission(new OrgEnvelope("b-1", "shared", "Client", "Front", "Kick", Id("B")), "hb", "pod"));
        Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync("b-1", TimeSpan.FromSeconds(10)))!.Status);

        foreach (var (receiptId, id) in new[] { (mine.ReceiptId, "A"), (theirs.ReceiptId, "B") })
        {
            var receipt = await inbox.ReceiptAsync((await inbox.FindByReceiptAsync(receiptId))!, receiptId);
            var output = Assert.Single((IEnumerable<Dictionary<string, object?>>)receipt["externalOutputs"]!);
            Assert.Equal(id, ((IReadOnlyDictionary<string, object?>)output["payload"]!)["id"]);
            Assert.Equal(true, receipt["outputsComplete"]);
        }

        // An output the reaper delivered without an inbox root belongs to no receipt, and no receipt can claim it has all of them.
        await inbox.Store.AppendOutputAsync(inbox.Scope, new InboxOutput("reaped", "shared", "Slow", "Done", Id("A"), InboxEntryCodec.Truncate(DateTimeOffset.UtcNow)));
        var after = await inbox.ReceiptAsync((await inbox.FindByReceiptAsync(mine.ReceiptId))!, mine.ReceiptId);
        Assert.Single((IEnumerable<Dictionary<string, object?>>)after["externalOutputs"]!);
        Assert.Equal(false, after["outputsComplete"]);
    }

    private sealed class FailsOnceTool : IOrgToolAdapter
    {
        private int _calls;
        public string ToolName => "SlowApi";
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
            => Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("transient tool outage")
                : Task.FromResult<object?>("OK");
    }

    private sealed class RecoveryClock : TimeProvider
    {
        public TaskCompletionSource ReaperScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == IngressDispatcher.OutboxReapInterval) ReaperScheduled.TrySetResult();
            return timer;
        }
    }

    [Fact]
    public async Task Inbox_ThatOwnsRecovery_RedeliversACascadeWhoseDeliveryFailedAfterTheHandoff()
    {
        var clock = new RecoveryClock();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [new FailsOnceTool()], new AutoRespondRoleTaskHandler());
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on"), timeProvider: clock, recoverOutboxes: true);
        inbox.Start();
        // Let the zero-age startup sweep finish before it can claim the new batch ahead of the normal cascade.
        await clock.ReaperScheduled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await inbox.AdmitAsync(new IngressSubmission(new OrgEnvelope("r-1", "c-r", "Client", "Front", "Kick", Id("R")), "hr", "pod"));
        await EventuallyAsync(async () => (await inbox.Store.GetAsync(inbox.Scope, "r-1"))?.Status == InboxStatus.HandedOff, "the handoff");
        await Eventually(() => engine.GetActorState("Slow", "R") is { } s && Equals(s["done"], 1), "the reaper to redeliver the cascade", timeoutMs: 20_000);
        // The actor commits its state before its outbox delivers the external emit.
        await Eventually(() => engine.GetExternalOutputs("c-r").Any(), "the redelivered cascade's external output");
        Assert.Single(engine.GetExternalOutputs("c-r"));
    }

    [Fact]
    public async Task Dispatcher_ReleasesUnfinishedLeasesOnShutdown_SoAPeerTakesOverAtOnce()
    {
        var engine = new FakeEngine(Bundle(LaneSource));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Handler = async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        var store = new InMemoryInboxStore();
        var inbox = new IngressInbox(engine, store, new IngressBindingEntry(Inbox: "on", LeaseSeconds: 60));
        inbox.Start();
        var admitted = await Admit(inbox, "long", "K");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(inbox.Dispatcher.Running);

        await inbox.StopAsync(TimeSpan.FromMilliseconds(100));
        Assert.False(inbox.Dispatcher.Running);
        Assert.Equal(InboxStatus.Queued, (await store.GetAsync(inbox.Scope, "long"))!.Status);
        var peer = await store.TryClaimLaneAsync(inbox.Scope, admitted.Entry.LaneKey, "peer", TimeSpan.FromSeconds(30));
        Assert.Equal("long", peer!.Entry.EnvelopeId);
        await Assert.ThrowsAsync<IngressRejectedException>(() => Admit(inbox, "after", "K"));
        await inbox.DisposeAsync();
    }

    [Fact]
    public async Task Inbox_LogsOutputsFromTheAwaitedHook_AndRejectsConflictsAndFullLanes()
    {
        var tool = new BlockingTool();
        tool.Release.TrySetResult();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        await using var inbox = new IngressInbox(engine, new InMemoryInboxStore(), new IngressBindingEntry(Inbox: "on", MaxLaneDepth: 1, MaxDepth: 2));
        var env = new OrgEnvelope("o-1", "corr-out", "Client", "Front", "Kick", Id("K"));
        var admitted = await inbox.AdmitAsync(new IngressSubmission(env, "h1", "pod"));
        Assert.StartsWith("rcpt_", admitted.ReceiptId);
        Assert.Equal(37, admitted.ReceiptId.Length);
        Assert.Equal(admitted.ReceiptId, (await inbox.AdmitAsync(new IngressSubmission(env, "h1", "pod"))).ReceiptId);
        Assert.Equal(409, (await Assert.ThrowsAsync<IngressRejectedException>(() => inbox.AdmitAsync(new IngressSubmission(env, "h2", "pod")))).StatusCode);
        var laneFull = await Assert.ThrowsAsync<IngressRejectedException>(() =>
            inbox.AdmitAsync(new IngressSubmission(env with { EnvelopeId = "o-2" }, "h", "pod")));
        Assert.Equal((429, IngressRejectedException.LaneFull), (laneFull.StatusCode, laneFull.Code));
        Assert.InRange(laneFull.RetryAfterSeconds!.Value, 1, 300);
        await inbox.AdmitAsync(new IngressSubmission(env with { EnvelopeId = "o-3", CorrelationId = "corr-other", Payload = Id("K2") }, "h", "pod"));
        var full = await Assert.ThrowsAsync<IngressRejectedException>(() =>
            inbox.AdmitAsync(new IngressSubmission(env with { EnvelopeId = "o-4", Payload = Id("K3") }, "h", "pod")));
        Assert.Equal((503, IngressRejectedException.ScopeFull), (full.StatusCode, full.Code));

        inbox.Start();
        var done = (await inbox.WaitForTerminalAsync("o-1", TimeSpan.FromSeconds(10)))!;
        Assert.Equal((InboxStatus.Completed, InboxOutcome.Committed, true), (done.Status, done.Outcome, done.OutputsComplete));
        var output = Assert.Single(await inbox.OutputsForAsync(done));
        Assert.Equal(("Slow", "Done", "K"), (output.Sender, output.MsgType, output.Payload["id"]));
        Assert.Equal(done.EnvelopeId, (await inbox.FindByReceiptAsync(admitted.ReceiptId))!.EnvelopeId);
        Assert.Null(await inbox.FindByReceiptAsync("rcpt_00000000000000000000000000000000"));
        var receipt = await inbox.ReceiptAsync(done, admitted.ReceiptId);
        Assert.Equal(("completed", "committed", true), (receipt["status"], receipt["outcome"], receipt["outputsComplete"]));
    }

    // ==================== HTTP ====================

    /// <summary>An HTTP tool endpoint that holds every call until released, for `[tools.SlowApi] backend = "http"`.</summary>
    private sealed class BlockingHttpTool : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private int _entered;
        public string Url { get; }
        public int Entered => Volatile.Read(ref _entered);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingHttpTool()
        {
            Url = $"http://127.0.0.1:{GetFreePort()}/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        Interlocked.Increment(ref _entered);
                        await Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        var bytes = Encoding.UTF8.GetBytes("""{"result":"OK"}""");
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    });
                }
            });
        }

        public string Bindings => $"""

            [tools.SlowApi]
            backend = "http"
            url = "{Url.TrimEnd('/')}"
            timeout_sec = 30
            """;

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop; } catch { }
        }
    }

    private sealed class Appliance : IAsyncDisposable
    {
        public required BuiltApplianceServer Server { get; init; }
        public required HttpClient Http { get; init; }
        public required string Dir { get; init; }
        public HttpClient? Admin { get; init; }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            Admin?.Dispose();
            try { await Server.App.StopAsync(); } catch { }
            await Server.DisposeAsync();
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    private static async Task<Appliance> StartAppliance(string toml, bool mockTools = false, bool adminPort = false, bool ui = false)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var specPath = Path.Combine(dir, "org.aorg");
        await File.WriteAllTextAsync(specPath, CascadeSource);
        var tomlPath = Path.Combine(dir, "aorg.toml");
        await File.WriteAllTextAsync(tomlPath, toml);
        var port = GetFreePort();
        int? admin = adminPort ? GetFreePort() : null;
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = specPath, BindingsPath = tomlPath, MockTools = mockTools, BindHost = "127.0.0.1", Port = port, AdminPort = admin, EnableUi = ui
        });
        await server.App.StartAsync();
        return new Appliance
        {
            Server = server,
            Dir = dir,
            Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(30) },
            Admin = admin is { } a ? new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{a}"), Timeout = TimeSpan.FromSeconds(30) } : null
        };
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static object Kick(string corr, string key, string? envelopeId = null) => envelopeId is null
        ? new { sender = "Client", correlationId = corr, payload = new { id = key } }
        : new { sender = "Client", correlationId = corr, envelopeId, payload = new { id = key } };

    private static async Task<JsonElement> Body(HttpResponseMessage resp) => JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task DefaultBindings_TurnTheInboxOn_AndTheUiDispatchGoesThroughAdmission()
    {
        await using var app = await StartAppliance("", mockTools: true, ui: true);
        Assert.NotNull(app.Server.Inbox);

        // No [ingress] section: synchronous clients still get today's 200 body, plus the receipt fields.
        var sync = await app.Http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("C0", "K0")));
        Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        var syncBody = await Body(sync);
        Assert.True(syncBody.GetProperty("ok").GetBoolean());
        Assert.Equal(("completed", "C0"), (syncBody.GetProperty("status").GetString(), syncBody.GetProperty("correlationId").GetString()));
        Assert.StartsWith("rcpt_", syncBody.GetProperty("receiptId").GetString());

        var events = new ConcurrentQueue<JsonElement>();
        using var sseClient = new HttpClient { BaseAddress = app.Http.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stream = await sseClient.GetStreamAsync("/api/stream", sseCts.Token);
        var reader = Task.Run(async () =>
        {
            using var lines = new StreamReader(stream);
            while (!sseCts.IsCancellationRequested && await lines.ReadLineAsync(sseCts.Token) is { } line)
                if (line.StartsWith("data: ", StringComparison.Ordinal))
                    events.Enqueue(JsonDocument.Parse(line[6..]).RootElement.Clone());
        });
        await Eventually(() => events.Any(e => e.GetProperty("eventType").GetString() == "connected"), "SSE connection");

        var resp = await app.Http.PostAsync("/api/dispatch", Json(new
        {
            correlationId = "UI-1", externalSender = "Client", targetActor = "Front", msgType = "Kick", payload = new { id = "UI-1" }
        }));
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var accepted = await Body(resp);
        Assert.Equal("UI-1", accepted.GetProperty("correlationId").GetString());
        Assert.StartsWith("rcpt_", accepted.GetProperty("receiptId").GetString());
        await Eventually(() => events.Any(e => e.GetProperty("eventType").GetString() == "run_completed"
            && e.GetProperty("payload").GetProperty("correlationId").GetString() == "UI-1"
            && e.GetProperty("payload").GetProperty("ok").GetBoolean()), "run_completed for the UI dispatch");
        await Eventually(() => events.Any(e => e.GetProperty("eventType").GetString() == "ingress_queue"), "an ingress_queue signal");
        var queueEvent = events.First(e => e.GetProperty("eventType").GetString() == "ingress_queue");
        Assert.Equal("local", queueEvent.GetProperty("orgId").GetString());
        var queue = queueEvent.GetProperty("payload");
        Assert.True(queue.TryGetProperty("depth", out _) && queue.TryGetProperty("oldestAge", out _));

        var refused = await app.Http.PostAsync("/api/dispatch", Json(new
        {
            correlationId = "UI-2", externalSender = "Client", targetActor = "Slow", msgType = "Kick", payload = new { id = "UI-2" }
        }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);

        var undeclared = await app.Http.PostAsync("/api/dispatch", Json(new
        {
            correlationId = "UI-3", externalSender = "Client", targetActor = "NoSuchActor", msgType = "Kick", payload = new { id = "UI-3" }
        }));
        Assert.Equal(HttpStatusCode.NotFound, undeclared.StatusCode);
        Assert.Equal("target_not_found", (await Body(undeclared)).GetProperty("code").GetString());
        await Eventually(() => events.Any(e => e.GetProperty("eventType").GetString() == "run_completed"
            && e.GetProperty("payload").GetProperty("correlationId").GetString() == "UI-3"
            && !e.GetProperty("payload").GetProperty("ok").GetBoolean()), "run_completed for the undeclared target");
        sseCts.Cancel();
        try { await reader; } catch (OperationCanceledException) { } catch (IOException) { }
    }

    [Fact]
    public async Task Appliance_SyncResponse_IsTodaysBodyPlusReceiptFields_AndInboxOffIsUnchanged()
    {
        await using var off = await StartAppliance("[ingress]\ninbox = \"off\"\n", mockTools: true);
        await using var on = await StartAppliance("[ingress]\ninbox = \"on\"\n", mockTools: true);
        Assert.Null(off.Server.Inbox);
        Assert.NotNull(on.Server.Inbox);

        var offResp = await off.Http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("C1", "K1", "env-1")));
        var onResp = await on.Http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("C1", "K1", "env-1")));
        Assert.Equal(HttpStatusCode.OK, offResp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, onResp.StatusCode);
        var offBody = await Body(offResp);
        var onBody = await Body(onResp);
        var offKeys = offBody.EnumerateObject().Select(p => p.Name).ToHashSet();
        var onKeys = onBody.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Equal(offKeys.Union(["receiptId", "status", "outcome"]).OrderBy(k => k), onKeys.OrderBy(k => k));
        foreach (var key in offKeys)
            Assert.Equal(offBody.GetProperty(key).GetRawText(), onBody.GetProperty(key).GetRawText());
        Assert.Equal("Done", onBody.GetProperty("externalOutputs")[0].GetProperty("msgType").GetString());
        Assert.Equal(("completed", "committed"), (onBody.GetProperty("status").GetString(), onBody.GetProperty("outcome").GetString()));
        Assert.Equal(1, on.Server.Engine!.GetActorState("Slow", "K1")!["done"]);

        var offHealth = (await Body(await off.Http.GetAsync("/healthz"))).GetProperty("ingress").GetProperty("inbox");
        Assert.False(offHealth.GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await off.Http.GetAsync("/v1/inbox/stats")).StatusCode);
        await on.Server.Inbox!.Dispatcher.RefreshStatsAsync();
        var onHealth = (await Body(await on.Http.GetAsync("/healthz"))).GetProperty("ingress").GetProperty("inbox");
        Assert.True(onHealth.GetProperty("enabled").GetBoolean());
        Assert.True(onHealth.GetProperty("dispatcherRunning").GetBoolean());
        Assert.Equal(0, onHealth.GetProperty("depth").GetInt64());
        Assert.True(onHealth.TryGetProperty("oldestAgeSec", out _));

        var replay = await on.Http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("C1", "K1", "env-1")));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("X-AutoOrg-Idempotent-Replay").Single());
        Assert.Equal(onBody.GetProperty("receiptId").GetString(), (await Body(replay)).GetProperty("receiptId").GetString());
        Assert.Equal(1, on.Server.Engine.GetActorState("Front", "K1")!["kicks"]);
        var conflict = await on.Http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("C1", "K9", "env-1")));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("idempotency_conflict", (await Body(conflict)).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await on.Http.PostAsync("/v1/ingress/External/Kick", Json(Kick("C2", "K2")))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await on.Http.PostAsync("/v1/ingress/Slow/Kick", Json(Kick("C2", "K2")))).StatusCode);

        var openApi = JsonNode.Parse(await on.Http.GetStringAsync("/openapi.json"))!;
        Assert.NotNull(openApi["paths"]!["/v1/inbox/{receiptId}"]);
        Assert.NotNull(openApi["paths"]!["/v1/ingress/{target}/{msgType}"]!["post"]!["responses"]!["202"]);
        Assert.Null(JsonNode.Parse(await off.Http.GetStringAsync("/openapi.json"))!["paths"]!["/v1/inbox/{receiptId}"]);
    }

    [Fact]
    public async Task Appliance_RespondAsync_PreferWait_LaneAndScopeLimits_AndDisconnectsDoNotCancel()
    {
        await using var tool = new BlockingHttpTool();
        await using var app = await StartAppliance("[ingress]\ninbox = \"on\"\nmax_lane_depth = 2\nmax_depth = 3\n" + tool.Bindings);

        var asyncReq = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/Slow/Work") { Content = Json(Kick("A1", "K")) };
        asyncReq.Headers.Add("Prefer", "respond-async");
        var accepted = await app.Http.SendAsync(asyncReq);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("respond-async", accepted.Headers.GetValues("Preference-Applied").Single());
        var acceptedBody = await Body(accepted);
        var receiptId = acceptedBody.GetProperty("receiptId").GetString()!;
        Assert.Equal($"/v1/inbox/{receiptId}", accepted.Headers.Location!.OriginalString);
        Assert.True(acceptedBody.GetProperty("accepted").GetBoolean());
        await Eventually(() => tool.Entered == 1, "the head to run");

        var waitReq = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/Slow/Work") { Content = Json(Kick("A2", "K")) };
        waitReq.Headers.Add("Prefer", "wait=0.3");
        var waited = await app.Http.SendAsync(waitReq);
        Assert.Equal(HttpStatusCode.Accepted, waited.StatusCode);
        Assert.Equal("wait=0.3", waited.Headers.GetValues("Preference-Applied").Single());
        Assert.Equal(1, (await Body(waited)).GetProperty("lanePosition").GetInt64());
        Assert.True(waited.Headers.RetryAfter?.Delta?.TotalSeconds >= 1);

        var laneFull = await app.Http.PostAsync("/v1/ingress/Slow/Work", Json(Kick("A3", "K")));
        Assert.Equal(HttpStatusCode.TooManyRequests, laneFull.StatusCode);
        Assert.Equal("lane_full", (await Body(laneFull)).GetProperty("code").GetString());
        Assert.InRange(laneFull.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 300);

        using (var abort = new CancellationTokenSource())
        {
            var sync = app.Http.PostAsync("/v1/ingress/Slow/Work", Json(Kick("A4", "K2", "env-disconnect")), abort.Token);
            await EventuallyAsync(async () => await app.Server.Inbox!.Store.GetAsync(app.Server.Inbox.Scope, "env-disconnect") is not null, "the sync request to be admitted");
            abort.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync);
        }
        var scopeFull = await app.Http.PostAsync("/v1/ingress/Slow/Work", Json(Kick("A5", "K3")));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, scopeFull.StatusCode);
        Assert.Equal("scope_full", (await Body(scopeFull)).GetProperty("code").GetString());
        Assert.NotNull(scopeFull.Headers.RetryAfter);

        tool.Release.TrySetResult();
        var pollReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/inbox/{receiptId}");
        pollReq.Headers.Add("Prefer", "wait=10");
        var receipt = await Body(await app.Http.SendAsync(pollReq));
        Assert.Equal(("completed", "committed"), (receipt.GetProperty("status").GetString(), receipt.GetProperty("outcome").GetString()));
        Assert.Equal("Done", receipt.GetProperty("externalOutputs")[0].GetProperty("msgType").GetString());
        Assert.True(receipt.GetProperty("outputsComplete").GetBoolean());

        await EventuallyAsync(async () => (await app.Server.Inbox!.Store.GetAsync(app.Server.Inbox.Scope, "env-disconnect"))?.Status == InboxStatus.Completed,
            "the disconnected request to finish anyway");
        Assert.Equal(1, app.Server.Engine!.GetActorState("Slow", "K2")!["done"]);
        await Eventually(() => app.Server.Engine.GetActorState("Slow", "K")?["done"] is 2, "both queued K entries to run");
    }

    [Fact]
    public async Task Appliance_ReceiptAuthorization_AndAdminEndpointsStayOffThePublicPort()
    {
        const string secret = "ingress-secret";
        await using var app = await StartAppliance($"[server]\ningress_hmac_secret = \"{secret}\"\n\n[ingress]\ninbox = \"on\"\nmode = \"async\"\n", mockTools: true, adminPort: true);
        string Ts() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

        var body = JsonSerializer.Serialize(Kick("R1", "K", "env-r1"));
        var post = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/Front/Kick") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var ts = Ts();
        post.Headers.Add("X-AutoOrg-Timestamp", ts);
        post.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeIngressSignature(secret, "POST", "/v1/ingress/Front/Kick", "Client", "R1", "env-r1", ts, Encoding.UTF8.GetBytes(body)));
        var accepted = await app.Http.SendAsync(post);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var receiptId = (await Body(accepted)).GetProperty("receiptId").GetString()!;
        var path = $"/v1/inbox/{receiptId}";

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Http.GetAsync(path)).StatusCode);
        HttpRequestMessage SignedGet(string p)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, p);
            var t = Ts();
            req.Headers.Add("X-AutoOrg-Timestamp", t);
            req.Headers.Add("X-AutoOrg-Signature", SignedRoleTaskVerifier.ComputeIngressSignature(secret, "GET", p, "External", "", "", t, []));
            return req;
        }
        await EventuallyAsync(async () => (await Body(await app.Http.SendAsync(SignedGet(path)))).GetProperty("status").GetString() == "completed", "the receipt to complete");
        var unknown = await app.Http.SendAsync(SignedGet("/v1/inbox/rcpt_ffffffffffffffffffffffffffffffff"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("Unknown or expired receipt", await unknown.Content.ReadAsStringAsync());

        foreach (var (method, adminPath) in new[]
        {
            (HttpMethod.Get, "/v1/inbox"), (HttpMethod.Get, "/v1/inbox/stats"), (HttpMethod.Post, "/v1/inbox/env-r1/requeue"),
            (HttpMethod.Post, "/v1/inbox/env-r1/cancel"), (HttpMethod.Delete, "/v1/inbox/env-r1"), (HttpMethod.Delete, $"/v1/inbox/{receiptId}")
        })
        {
            var resp = await app.Http.SendAsync(new HttpRequestMessage(method, adminPath));
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            Assert.Contains("Not found on public port", await resp.Content.ReadAsStringAsync());
        }

        var stats = await Body(await app.Admin!.GetAsync("/v1/inbox/stats"));
        Assert.True(stats.GetProperty("dispatcherRunning").GetBoolean());
        var list = await Body(await app.Admin.GetAsync("/v1/inbox?status=completed"));
        Assert.Equal("env-r1", list.GetProperty("entries")[0].GetProperty("envelopeId").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Admin.GetAsync("/v1/inbox?status=bogus")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await app.Admin.PostAsync("/v1/inbox/env-r1/requeue", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Admin.PostAsync("/v1/inbox/nope/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Admin.DeleteAsync("/v1/inbox/env-r1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Http.SendAsync(SignedGet(path))).StatusCode);
    }

    [Fact]
    public void PublicPortClassifier_OnlyExposesReceiptReads()
    {
        Assert.True(ServerSecurityPolicy.IsPublicDataPlanePath("GET", new PathString("/v1/inbox/rcpt_abc")));
        Assert.True(ServerSecurityPolicy.IsPublicDataPlanePath("GET", new PathString("//v1/inbox/rcpt_abc/")));
        Assert.True(ServerSecurityPolicy.IsPublicDataPlanePath("GET", new PathString("/v1/orgs/org-a/inbox/rcpt_abc")));
        foreach (var (method, path) in new[]
        {
            ("DELETE", "/v1/inbox/rcpt_abc"), ("POST", "/v1/inbox/rcpt_abc"), ("GET", "/v1/inbox/stats"), ("GET", "/v1/inbox"),
            ("GET", "/v1/inbox/env-1"), ("POST", "/v1/inbox/rcpt_abc/requeue"), ("POST", "/v1/inbox/rcpt_abc/cancel"), ("GET", "/v1/inbox/RCPT_abc"),
            ("GET", "/v1/orgs/org-a/inbox"), ("GET", "/v1/orgs/org-a/inbox/stats"), ("GET", "/v1/orgs/org-a/inbox/env-1"),
            ("DELETE", "/v1/orgs/org-a/inbox/rcpt_abc"), ("POST", "/v1/orgs/org-a/inbox/rcpt_abc/requeue"), ("POST", "/v1/orgs/org-a/inbox/env-1/cancel")
        })
            Assert.False(ServerSecurityPolicy.IsPublicDataPlanePath(method, new PathString(path)), $"{method} {path}");
        Assert.False(ServerSecurityPolicy.IsPublicDataPlanePath(new PathString("/v1/inbox/rcpt_abc")));
        Assert.False(ServerSecurityPolicy.IsPublicDataPlanePath(new PathString("/v1/orgs/org-a/inbox/rcpt_abc")));
        Assert.True(ServerSecurityPolicy.IsPublicDataPlanePath("POST", new PathString("/v1/ingress/A/B")));
    }

    [Fact]
    public async Task PluginActorStoresWithoutAnInboxStore_FailFastWithInboxOn_AndRunSynchronouslyWithAuto()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-cp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        ActorStateStoreFactory.Register("plugin_actors_only", (_, _) => new InMemoryActorStateStore());
        ReminderStoreFactory.Register("plugin_actors_only", (_, _) => new InMemoryReminderStore());
        try
        {
            var spec = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(spec, CascadeSource);
            var on = Path.Combine(dir, "on.toml");
            await File.WriteAllTextAsync(on, "[actors]\nbackend = \"plugin_actors_only\"\n\n[ingress]\ninbox = \"on\"\n");
            var appliance = await Assert.ThrowsAnyAsync<NotSupportedException>(() => ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = on, MockTools = true, BindHost = "127.0.0.1", Port = GetFreePort()
            }));
            Assert.Contains("needs an inbox store", appliance.Message);
            var api = await Assert.ThrowsAnyAsync<NotSupportedException>(() => ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = on, BindHost = "127.0.0.1", Port = GetFreePort()
            }));
            Assert.Contains("needs an inbox store", api.Message);

            var auto = Path.Combine(dir, "auto.toml");
            await File.WriteAllTextAsync(auto, "[actors]\nbackend = \"plugin_actors_only\"\n");
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = auto, MockTools = true, BindHost = "127.0.0.1", Port = GetFreePort()
            });
            Assert.Null(server.Inbox);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Rendezvous_OwnerDeliversHandedOffBatchesImmediately_InsteadOfWaitingForTheReaper()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-rdv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, CascadeSource);
            var p1 = GetFreePort();
            var p2 = GetFreePort();
            var ring = new[] { new ClusterPeer("node-1", $"http://127.0.0.1:{p1}"), new ClusterPeer("node-2", $"http://127.0.0.1:{p2}") };
            await using var node1 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, MockTools = true, ClusterMode = "rendezvous", BindHost = "127.0.0.1", Port = p1, PodIp = "node-1", PodName = "node-1", StaticPeers = ring
            });
            await using var node2 = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = specPath, MockTools = true, ClusterMode = "rendezvous", BindHost = "127.0.0.1", Port = p2, PodIp = "node-2", PodName = "node-2", StaticPeers = ring
            });
            await node1.App.StartAsync();
            await node2.App.StartAsync();
            var key = Enumerable.Range(1, 500).Select(i => $"k-{i}").First(k =>
                OrgClusterRouter.PickOwner("Front", k, ring).PeerId == "node-1" && OrgClusterRouter.PickOwner("Slow", k, ring).PeerId == "node-2");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p1}") };
            (await http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("RDV", key)))).EnsureSuccessStatusCode();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Eventually(() => node2.Engine!.GetExternalOutputs("RDV").Count == 1, "the owner to deliver its batch", timeoutMs: 2500);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), "the owner batch waited for the stale-batch reaper");
            Assert.Equal(1, node2.Engine!.GetActorState("Slow", key)!["done"]);
            await node1.App.StopAsync();
            await node2.App.StopAsync();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>
    /// The inbox root (Front) is owned by node-2 and its descendant (Slow, blocked on a tool) by node-1, the ingress pod.
    /// Completion, the sync answer, and the next lane entry must all wait for the owner's whole cascade.
    /// </summary>
    [Theory]
    [InlineData("completed")]
    [InlineData("handoff")]
    public async Task Rendezvous_ForwardedInboxRoot_CompletesOnlyAfterTheOwnersCascade(string laneRelease)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-inbox-rdv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await using var tool = new BlockingHttpTool();
        try
        {
            var specPath = Path.Combine(dir, "org.aorg");
            await File.WriteAllTextAsync(specPath, CascadeSource);
            var tomlPath = Path.Combine(dir, "aorg.toml");
            await File.WriteAllTextAsync(tomlPath, $"[ingress]\ninbox = \"on\"\nlane_release = \"{laneRelease}\"\n" + tool.Bindings);
            var p1 = GetFreePort();
            var p2 = GetFreePort();
            var ring = new[] { new ClusterPeer("node-1", $"http://127.0.0.1:{p1}"), new ClusterPeer("node-2", $"http://127.0.0.1:{p2}") };
            AutoOrgServerOptions Node(string id, int port) => new()
            {
                SpecPath = specPath, BindingsPath = tomlPath, ClusterMode = "rendezvous", BindHost = "127.0.0.1", Port = port, PodIp = id, PodName = id, StaticPeers = ring
            };
            await using var node1 = await ApplianceHostBuilder.BuildAsync(Node("node-1", p1));
            await using var node2 = await ApplianceHostBuilder.BuildAsync(Node("node-2", p2));
            await node1.App.StartAsync();
            await node2.App.StartAsync();
            var key = Enumerable.Range(1, 500).Select(i => $"k-{i}").First(k =>
                OrgClusterRouter.PickOwner("Front", k, ring).PeerId == "node-2" && OrgClusterRouter.PickOwner("Slow", k, ring).PeerId == "node-1");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p1}"), Timeout = TimeSpan.FromSeconds(30) };

            var sync = http.PostAsync("/v1/ingress/Front/Kick", Json(Kick("RDV1", key, "env-rdv-1")));
            await Eventually(() => tool.Entered == 1, "the owner's cascade to reach the blocked tool");
            var second = new HttpRequestMessage(HttpMethod.Post, "/v1/ingress/Front/Kick") { Content = Json(Kick("RDV2", key, "env-rdv-2")) };
            second.Headers.Add("Prefer", "respond-async");
            Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(second)).StatusCode);
            await Task.Delay(500);
            Assert.False(sync.IsCompleted, "the sync answer did not wait for the owner's cascade");
            var inbox = node1.Inbox!;
            Assert.NotEqual(InboxStatus.Completed, (await inbox.Store.GetAsync(inbox.Scope, "env-rdv-1"))!.Status);
            if (laneRelease == "completed")
            {
                Assert.Equal(1, tool.Entered);
                Assert.Equal(InboxStatus.Queued, (await inbox.Store.GetAsync(inbox.Scope, "env-rdv-2"))!.Status);
            }

            tool.Release.TrySetResult();
            var resp = await sync;
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await Body(resp);
            Assert.Equal("completed", body.GetProperty("status").GetString());
            Assert.Equal("Done", body.GetProperty("externalOutputs")[0].GetProperty("msgType").GetString());
            Assert.True((await inbox.Store.GetAsync(inbox.Scope, "env-rdv-1"))!.OutputsComplete);
            Assert.Equal(InboxStatus.Completed, (await inbox.WaitForTerminalAsync("env-rdv-2", TimeSpan.FromSeconds(15)))!.Status);
            Assert.Equal(2, node1.Engine!.GetActorState("Slow", key)!["done"]);
            await node1.App.StopAsync();
            await node2.App.StopAsync();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task StandaloneHost_InboxMode_Answers202WithAReceipt_AndHonorsPreferWait()
    {
        var tool = new BlockingTool();
        await using var engine = new OrgFabricEngine(Bundle(CascadeSource), ProofPolicy.DevBfs, Config(), [tool], new AutoRespondRoleTaskHandler());
        var port = GetFreePort();
        await using var host = new OrgHttpIngressHost(engine, port, inboxBinding: new IngressBindingEntry(Inbox: "on", MaxLaneDepth: 2));
        host.Start();
        using var http = new HttpClient();
        HttpRequestMessage Post(string id, string? prefer = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/ingress/Slow/Work") { Content = new StringContent(JsonSerializer.Serialize(new { id }), Encoding.UTF8, "application/json") };
            req.Headers.Add("X-Sender", "Client");
            if (prefer is not null) req.Headers.Add("Prefer", prefer);
            return req;
        }

        var first = await http.SendAsync(Post("K"));
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var receipt = (await Body(first)).GetProperty("receiptId").GetString()!;
        Assert.Equal($"/inbox/{receipt}", first.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(Post("K"))).StatusCode);
        var shed = await http.SendAsync(Post("K"));
        Assert.Equal(HttpStatusCode.TooManyRequests, shed.StatusCode);
        Assert.Equal("lane_full", (await Body(shed)).GetProperty("code").GetString());

        tool.Release.TrySetResult();
        var waited = await http.SendAsync(Post("K2", "wait=10"));
        Assert.Equal(HttpStatusCode.OK, waited.StatusCode);
        Assert.Equal("completed", (await Body(waited)).GetProperty("status").GetString());
        Assert.Equal("wait=10", waited.Headers.GetValues("Preference-Applied").Single());
        var respondAsync = await http.SendAsync(Post("K3", "respond-async"));
        Assert.Equal(HttpStatusCode.Accepted, respondAsync.StatusCode);
        Assert.Equal("respond-async", respondAsync.Headers.GetValues("Preference-Applied").Single());
        var plain = await http.SendAsync(Post("K4"));
        Assert.Equal(HttpStatusCode.Accepted, plain.StatusCode);
        Assert.False(plain.Headers.Contains("Preference-Applied"));
        var read = await Body(await http.GetAsync($"{host.BaseUrl}/inbox/{receipt}"));
        Assert.Contains(read.GetProperty("status").GetString(), new[] { "handed_off", "completed" });
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{host.BaseUrl}/inbox/rcpt_nope")).StatusCode);
        await Eventually(() => engine.GetActorState("Slow", "K")?["done"] is 2, "both K entries to run");
        await Eventually(() => engine.GetActorState("Slow", "K3") is not null && engine.GetActorState("Slow", "K4") is not null, "K3 and K4 to run");
    }

    [Fact]
    public async Task Issue58_RootEnvelopeId_SurvivesActorMaterializationAndReaperRecovery()
    {
        const string src = """
            org LineageOrg version "1.0.0"
                msg Start(id: Id)
                msg Done(id: Id)
                actor Worker[id: Id] {
                    state { count: Int = 0 }
                    on s: Start from Client {
                        count = count + 1
                        emit Done(s.id) -> External
                    }
                }
            """;
        var bundle = Bundle(src);
        var store = new InMemoryActorStateStore();
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], new AutoRespondRoleTaskHandler(), actorStateStore: store);

        // Commit only (simulate crash before outbox delivery)
        var handoff = await engine.SubmitExternalWithHandoffAsync(
            new OrgEnvelope("root-1", "C-1", "Client", "Worker", "Start", new Dictionary<string, object?> { ["id"] = "K1" }));
        Assert.Single(handoff.Pending);
        Assert.Equal("root-1", handoff.Pending[0].Batch.Effects[0].Envelope!.RootEnvelopeId);

        // Fresh engine recovers the persisted batch (reaper path, no AsyncLocal _inboxRoot)
        await using var reaper = new OrgFabricEngine(bundle, ProofPolicy.DevBfs,
            new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [], new AutoRespondRoleTaskHandler(), actorStateStore: store);
        var recovered = await reaper.RecoverPendingOutboxesAsync();
        Assert.True(recovered >= 1);
        var ext = Assert.Single(reaper.GetExternalOutputs("C-1"));
        Assert.Equal("root-1", ext.RootEnvelopeId);
    }

    [Fact]
    public void Issue58_LaneConcurrency_AllowedForReentrantActorAndStripesDeterministically()
    {
        const string src = """
            org ReentrantOrg version "1.0.0"
                msg Work(id: Id)
                reentrant actor Fast[id: Id] {
                    state { n: Int = 0 }
                    on w: Work from Client { n = n + 1 }
                }
                actor Serial[id: Id] {
                    state { n: Int = 0 }
                    on w: Work from Client { n = n + 1 }
                }
            """;
        var spec = Bundle(src).Spec;
        var okCfg = OrgBindingsLoader.Parse("[ingress.targets.Fast]\nlane_concurrency = 4");
        OrgBindingsLoader.ValidateAgainstSpec(okCfg, spec);
        var badCfg = OrgBindingsLoader.Parse("[ingress.targets.Serial]\nlane_concurrency = 2");
        Assert.Throws<OrgBindingsValidationException>(() => OrgBindingsLoader.ValidateAgainstSpec(badCfg, spec));

        var payload = new Dictionary<string, object?> { ["id"] = "K1" };
        var lanes = Enumerable.Range(0, 20)
            .Select(i => IngressLane.For(spec, "Fast", payload, $"env-{i}", "C1", laneConcurrency: 4))
            .Distinct(StringComparer.Ordinal).ToList();
        Assert.True(lanes.Count > 1 && lanes.Count <= 4);
        Assert.Equal(lanes[0], IngressLane.For(spec, "Fast", payload, "env-0", "C1", laneConcurrency: 4));
        Assert.All(lanes, l => Assert.Equal("Fast", IngressLane.TargetOf(l)));
    }

    [Fact]
    public void Issue58_ServerOptions_CliIngressOverrides_ApplyAndValidate()
    {
        var opts = AutoOrgServerOptions.ParseArgs(["--ingress-inbox", "off", "--ingress-mode", "async"]);
        Assert.Equal(("off", "async"), (opts.IngressInboxOverride, opts.IngressModeOverride));
        var applied = opts.ApplyIngressOverrides(new IngressBindingEntry(Inbox: "on", Mode: "sync"));
        Assert.Equal(("off", "async"), (applied.Inbox, applied.Mode));

        Assert.Throws<ArgumentException>(() => AutoOrgServerOptions.ParseArgs(["--ingress-inbox", "bogus"]));
        Assert.Throws<ArgumentException>(() => AutoOrgServerOptions.ParseArgs(["--ingress-mode", "turbo"]));
    }

    [Fact]
    public async Task Issue58_ExactDepth_RejectedOnPartitionedDocumentStore()
    {
        var docs = new InMemoryInboxDocumentStore();
        var store = new DocumentInboxStore(docs);
        var limits = new InboxLimits(MaxLaneDepth: 10, MaxDepth: 1, ExactDepth: true);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            store.TryAdmitAsync(InboxStoreContract.Entry("ExactOrg", "e-1", "K1", "b1"), limits));
    }
}
