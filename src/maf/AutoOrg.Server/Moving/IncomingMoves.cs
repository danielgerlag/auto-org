using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>An organization that another host offered. See <see cref="OutgoingMove"/> for why the two never both run it.</summary>
internal sealed record IncomingMove(string TransferId, string OrgId, string Title, string Sha256, string ReleaseSha256, string WithdrawalSha256, string Phase, string ProposalId, DateTimeOffset OfferedAt, string? Note = null)
{
    public const string Offered = "offered", Accepting = "accepting", Accepted = "accepted", Declined = "declined", Arriving = "arriving", Done = "done";
}

/// <summary>
/// Takes organizations in. An offer is only stored. The person accepts it with their passkey, and it starts when the host it
/// comes from proves, with the release, that it has let go.
/// </summary>
internal sealed class IncomingMoves(DesktopProfile profile, IOrgRegistryStore registry, Func<string, CancellationToken, Task<DesktopOrg?>> resolve)
{
    private const int MaxOffers = 20;
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromDays(7);

    private sealed record Parcel(string Json);
    private sealed record Offer(string Name, string Parcel, string Sha256, string ReleaseSha256, string WithdrawalSha256);

    private static string NameOf(string id) => $"moves/{id}";
    private static string ParcelName(string id) => $"parcels/{id}";
    private static bool IsId(string id) => id.Length == 34 && id.StartsWith("m_", StringComparison.Ordinal) && id[2..].All(char.IsAsciiHexDigitLower);

    private static IncomingMove? Find(HostOwner owner, string id) => IsId(id) ? owner.Store.Read<IncomingMove>(NameOf(id)) : null;

    private static IncomingMove? Advance(HostOwner owner, string id, Func<IncomingMove, bool> when, Func<IncomingMove, IncomingMove> change)
        => owner.Store.Update<IncomingMove>(NameOf(id), m => m is not null && when(m) ? change(m) : null);

    public void Map(WebApplication app, Func<HttpContext, HostOwner> of, Func<string, string> link)
    {
        static async Task<IResult> TryAsync(Func<Task<IResult>> work)
        {
            try { return await work(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or OrgBindingsValidationException or DeploymentConflictException)
            {
                return Results.Json(new { ok = false, code = "invalid", error = ex.Message }, statusCode: 422);
            }
        }
        IResult Answer(IncomingMove move, HostOwner owner) => Results.Json(new
        {
            ok = true, phase = move.Phase, orgId = owner.Outside(move.OrgId), approvalUrl = link($"/owner/proposals/{move.ProposalId}"), note = move.Note
        });
        static IResult Unknown() => Results.Json(new { ok = false, code = "unknown_transfer", error = "This server doesn't have that organization." }, statusCode: 404);

        app.MapPost("/desktop/moves/check", (HttpContext ctx, CancellationToken ct) => TryAsync(async () =>
        {
            var asked = await ctx.Request.ReadFromJsonAsync<OrgParcelCheck>(ct) ?? throw new ArgumentException("Say what to check.");
            await RequireFreeAsync(of(ctx), asked.Name, ct);
            ControlPlaneHostBuilder.ParseBundleFromRequest(new() { ["aorgSource"] = asked.Source }, ProofPolicy.DevBfs, ProofTrustOptions.None);
            if (!string.IsNullOrWhiteSpace(asked.Bindings)) profile.ParseDeployedBindings(asked.Bindings);
            return Results.Json(new { ok = true });
        }));

        app.MapPut("/desktop/moves/{id}", (string id, HttpContext ctx, CancellationToken ct) => TryAsync(async () =>
        {
            var (owner, offer) = (of(ctx), await ctx.Request.ReadFromJsonAsync<Offer>(ct) ?? throw new ArgumentException("The offer is empty."));
            if (!IsId(id)) throw new ArgumentException("That isn't a transfer.");
            // The same offer can arrive twice at once, at two replicas. The second one gets the answer of the first.
            await using var turn = await OffersAsync(owner, ct);
            if (Find(owner, id) is { } known)
                return known.Sha256 == offer.Sha256 && known.ReleaseSha256 == offer.ReleaseSha256 && known.WithdrawalSha256 == offer.WithdrawalSha256 ? Answer(known, owner) : throw new ArgumentException("A different organization was already sent under this transfer.");
            Prune(owner);
            await RequireFreeAsync(owner, offer.Name, ct);
            var json = OrgParcel.Decompress(offer.Parcel, offer.Sha256);
            var parcel = OrgParcel.Open(json, profile).Parcel;
            if (offer is not { ReleaseSha256.Length: 64, WithdrawalSha256.Length: 64 }) throw new ArgumentException("The offer can't be released.");

            var move = new IncomingMove(id, owner.Inside(offer.Name), parcel.Title, offer.Sha256, offer.ReleaseSha256, offer.WithdrawalSha256, IncomingMove.Offered, ChangeProposalStore.NewId(), DateTimeOffset.UtcNow);
            owner.Store.Update<Parcel>(ParcelName(id), _ => new(json));
            owner.Proposals.Add(new ChangeProposal(move.ProposalId, "", $"move:{id}", $"Take in {parcel.Title} from another computer", Points(owner, move, parcel),
                "POST", $"/desktop/moves/{id}/accept", JsonSerializer.Serialize(new { sha256 = offer.Sha256 }), 0, null, DateTimeOffset.UtcNow));
            owner.Store.Update<IncomingMove>(NameOf(id), _ => move);
            CrashPoint.Reach("offer-stored");
            return Answer(move, owner);
        }));

        app.MapGet("/desktop/moves/{id}", async (string id, HttpContext ctx, CancellationToken ct) =>
        {
            var owner = of(ctx);
            if (Find(owner, id) is not { } move) return Unknown();
            // Declining a proposal knows nothing about moves, so it is noticed here.
            if (move.Phase == IncomingMove.Offered && owner.Proposals.Find(move.ProposalId)?.Status is null or ChangeProposal.Declined or ChangeProposal.Superseded or ChangeProposal.Failed)
                move = Advance(owner, id, m => m.Phase == IncomingMove.Offered, m => m with { Phase = IncomingMove.Declined }) ?? Find(owner, id)!;
            // Its owner agreed, and this server stopped before it was written down completely.
            if (move.Phase == IncomingMove.Accepting) move = await FinishAcceptingAsync(owner, move, ct);
            return Answer(move, owner);
        });

        // Only an approved request gets here.
        app.MapPost("/desktop/moves/{id}/accept", (string id, HttpContext ctx, CancellationToken ct) => TryAsync(async () =>
        {
            var owner = of(ctx);
            if (Find(owner, id) is not { Phase: IncomingMove.Offered } move) return Unknown();
            await using (await owner.Store.LockAsync($"org/{move.OrgId}", ct))
            {
                await RequireFreeAsync(owner, owner.Outside(move.OrgId), ct);
                if (Advance(owner, id, m => m.Phase == IncomingMove.Offered, m => m with { Phase = IncomingMove.Accepting }) is null) return Unknown();
            }
            CrashPoint.Reach("accepting");
            await FinishAcceptingAsync(owner, move, ct);
            return Results.Json(new { ok = true });
        }));

        app.MapPost("/desktop/moves/{id}/activate", (string id, HttpContext ctx, CancellationToken ct) => TryAsync(async () =>
        {
            var owner = of(ctx);
            var release = await ReleaseAsync(ctx, ct);
            if (Find(owner, id) is not { } move) return Unknown();
            if (!ServerSecurityPolicy.FixedTimeEquals(OrgParcel.Hash(release), move.ReleaseSha256)) throw new ArgumentException("That doesn't release the organization.");
            return Answer(await ActivateAsync(owner, move, ct), owner);
        }));

        app.MapPost("/desktop/moves/{id}/withdraw", (string id, HttpContext ctx, CancellationToken ct) => TryAsync(async () =>
        {
            var owner = of(ctx);
            var release = await ReleaseAsync(ctx, ct);
            // One that is still being stored must not be called unknown: nobody would take it back later.
            await using var offers = await OffersAsync(owner, ct);
            if (Find(owner, id) is not { } move) return Unknown();
            if (!ServerSecurityPolicy.FixedTimeEquals(OrgParcel.Hash(release), move.WithdrawalSha256)) throw new ArgumentException("Only the computer it comes from can take it back.");
            await using var turn = await owner.Store.LockAsync($"org/{move.OrgId}", ct);
            if (Advance(owner, id, m => m.Phase is IncomingMove.Offered or IncomingMove.Accepting or IncomingMove.Accepted or IncomingMove.Declined, m => m with { Phase = IncomingMove.Declined }) is null) throw new InvalidOperationException("It already belongs to this server.");
            owner.Proposals.Close(move.ProposalId, ChangeProposal.Superseded, "The organization stayed where it was.");
            // This can come long after the move was cancelled. The name may be held for a newer one by then.
            if (!IsHeld(owner, move.OrgId) && await registry.GetAsync(move.OrgId, ct) is { Status: OrgDeploymentRecord.Arriving } held) await registry.DeleteIfCurrentAsync(held, ct);
            owner.Store.Delete(ParcelName(id));
            return Results.Json(new { ok = true });
        }));
    }

    /// <summary>One change to what is offered at a time, over all replicas. Taken before the lock of an organization.</summary>
    private static Task<IAsyncDisposable> OffersAsync(HostOwner owner, CancellationToken ct) => owner.Store.LockAsync("offers", ct);

    private static async Task<string> ReleaseAsync(HttpContext ctx, CancellationToken ct)
        => (await ctx.Request.ReadFromJsonAsync<Dictionary<string, string>>(ct))?.GetValueOrDefault("release") ?? "";

    internal sealed record OrgParcelCheck(string Name, string Source, string? Bindings);

    /// <summary>Whether a move that its owner agreed to has the name. Two can't have it at once.</summary>
    private static bool IsHeld(HostOwner owner, string orgId)
        => owner.Store.List<IncomingMove>("moves/").Any(m => m.Phase is IncomingMove.Accepting or IncomingMove.Accepted or IncomingMove.Arriving && m.OrgId == orgId);

    private async Task RequireFreeAsync(HostOwner owner, string name, CancellationToken ct)
    {
        if (!OrgIdValidator.IsValid(name) || !OrgIdValidator.IsValid(owner.Inside(name))) throw new ArgumentException($"'{name}' can't be used as an id here. Use up to {64 - owner.Prefix.Length} letters, digits, - or _.");
        if (IsHeld(owner, owner.Inside(name)) || await registry.GetAsync(owner.Inside(name), ct) is not null) throw new ArgumentException($"There is already an organization '{name}' on this server. Choose another id for the move.");
    }

    /// <summary>Offers nobody took up don't stay for ever.</summary>
    private static void Prune(HostOwner owner)
    {
        var open = owner.Store.List<IncomingMove>("moves/").Where(m => m.Phase is IncomingMove.Offered or IncomingMove.Declined).ToList();
        foreach (var old in open.Where(m => m.OfferedAt + OfferLifetime < DateTimeOffset.UtcNow))
        {
            if (Advance(owner, old.TransferId, m => m.Phase is IncomingMove.Offered or IncomingMove.Declined, m => m with { Phase = IncomingMove.Declined }) is null) continue;
            owner.Proposals.Close(old.ProposalId, ChangeProposal.Superseded);
            owner.Store.Delete(ParcelName(old.TransferId));
        }
        if (open.Count(m => m.Phase == IncomingMove.Offered) >= MaxOffers) throw new InvalidOperationException("Too many organizations are already waiting to be taken in.");
    }

    private List<ProposalPoint> Points(HostOwner owner, IncomingMove move, OrgParcel parcel)
    {
        var spec = AorgParser.ParseSelfContained(parcel.Source);
        var live = parcel.ToolMode == OrgDeploymentRecord.LiveMode;
        var points = new List<ProposalPoint>
        {
            new("info", $"It becomes '{owner.Outside(move.OrgId)}' here and stops for good where it is now."),
            new("warning", "What it remembers comes from the other computer. This server checked that it fits the organization, not that it is true.",
                $"{parcel.Actors.Count} records, {parcel.Tasks.Count} waiting decisions, {parcel.Reminders.Count} reminders")
        };
        if (parcel.FailedDeliveries > 0) points.Add(new("warning", $"{parcel.FailedDeliveries} deliveries that had failed for good are left behind."));
        if (!live) points.Add(new("info", "It is a draft: its tools are simulated."));
        else
        {
            points.Add(new("danger", "It is live: its tools act for real as soon as it starts here."));
            points.AddRange(ConsentSummary.ForGoLive(spec, profile.ParseDeployedBindings(parcel.Bindings ?? ""), parcel.Bindings));
            points.AddRange(owner.Connections.EventPoints(parcel.Bindings, spec));
            if (NotReady(owner, move.OrgId, parcel) is { } problem) points.Add(new("warning", $"It can't start yet, and will wait here: {problem}"));
        }
        points.Add(new("info", "The whole organization, as written", parcel.Source, Long: true));
        if (!string.IsNullOrWhiteSpace(parcel.Bindings)) points.Add(new("info", "All its connections", parcel.Bindings, Long: true));
        return points;
    }

    private string? NotReady(HostOwner owner, string orgId, OrgParcel parcel)
    {
        if (parcel.ToolMode != OrgDeploymentRecord.LiveMode) return null;
        var missing = DesktopProfile.SecretNames(parcel.Bindings).Except(owner.Connections.Secrets.List().Select(s => s.Name)).ToList();
        if (missing.Count > 0) return $"store {string.Join(", ", missing)} on the connections page first";
        var record = new OrgDeploymentRecord(orgId, 0, "active", parcel.Title, "", "", "", "", parcel.Source, parcel.Bindings, default) { ToolMode = OrgDeploymentRecord.LiveMode };
        return owner.Connections.LiveProblem(record, AorgParser.ParseSelfContained(parcel.Source));
    }

    private async Task<IncomingMove> FinishAcceptingAsync(HostOwner owner, IncomingMove move, CancellationToken ct)
    {
        await using var turn = await owner.Store.LockAsync($"org/{move.OrgId}", ct);
        if (Find(owner, move.TransferId) is not { Phase: IncomingMove.Accepting } current) return Find(owner, move.TransferId)!;
        var held = await registry.GetAsync(move.OrgId, ct);
        // Someone used the name after an interruption. The other computer still has the organization, and keeps it.
        if (held is not null and not { Status: OrgDeploymentRecord.Arriving })
            return Advance(owner, move.TransferId, m => m.Phase == IncomingMove.Accepting, m => m with { Phase = IncomingMove.Declined }) ?? Find(owner, move.TransferId)!;
        if (held is null)
        {
            var (parcel, bundle, _) = OrgParcel.Open(owner.Store.Read<Parcel>(ParcelName(move.TransferId))!.Json, profile);
            // Holds the name. In this state it runs nowhere, and nothing but the steps here can change it.
            await registry.SaveAsync(new OrgDeploymentRecord(move.OrgId, 0, OrgDeploymentRecord.Arriving, bundle.Spec.Name, bundle.Spec.Version, bundle.ContractSha256, bundle.LawSha256, bundle.ToManifestJson(),
                parcel.Source, parcel.Bindings, DateTimeOffset.UtcNow) { ToolMode = parcel.ToolMode }, "deploy", ct);
            CrashPoint.Reach("accepted");
        }
        return Advance(owner, current.TransferId, m => m.Phase == IncomingMove.Accepting, m => m with { Phase = IncomingMove.Accepted }) ?? Find(owner, move.TransferId)!;
    }

    private async Task<IncomingMove> ActivateAsync(HostOwner owner, IncomingMove move, CancellationToken ct)
    {
        if (move.Phase == IncomingMove.Done) return move;
        await using var turn = await owner.Store.LockAsync($"org/{move.OrgId}", ct);
        move = Find(owner, move.TransferId)!;
        if (move.Phase == IncomingMove.Done) return move;
        if (move.Phase is not (IncomingMove.Accepted or IncomingMove.Arriving)) throw new InvalidOperationException("Its owner hasn't accepted it here.");
        var record = await registry.GetAsync(move.OrgId, ct) ?? throw new InvalidOperationException("The organization isn't here any more.");
        string? note = null;
        // Once it runs, its state is its own: putting the parcel in again would undo what happened since.
        if (record.Status == OrgDeploymentRecord.Arriving)
        {
            Advance(owner, move.TransferId, m => m.Phase == IncomingMove.Accepted, m => m with { Phase = IncomingMove.Arriving });
            var contents = OrgParcel.Open(owner.Store.Read<Parcel>(ParcelName(move.TransferId))!.Json, profile);
            await UnpackAsync(record, contents, owner, ct);
            var problem = NotReady(owner, move.OrgId, contents.Parcel);
            note = problem is not null ? $"It waits, because it can't work yet: {problem}. Then resume it." : null;
            await registry.SaveAsync(record with { Status = problem is not null ? OrgDeploymentRecord.NeedsSetup : contents.Parcel.Paused ? "paused" : "active" }, "move:arrive", CancellationToken.None);
            CrashPoint.Reach("started");
        }
        var done = Advance(owner, move.TransferId, m => m.Phase == IncomingMove.Arriving, m => m with { Phase = IncomingMove.Done, Note = note }) ?? Find(owner, move.TransferId)!;
        owner.Store.Delete(ParcelName(move.TransferId));
        await resolve(move.OrgId, CancellationToken.None);
        return done;
    }

    /// <summary>Every write replaces what an interrupted attempt left, so this can run any number of times before the organization starts.</summary>
    private async Task UnpackAsync(OrgDeploymentRecord record, OrgParcel.Contents contents, HostOwner owner, CancellationToken ct)
    {
        var hosted = profile.Hosted!;
        var scope = profile.StateScope(record);
        var actors = new NamespacedActorStateStore(scope, hosted.Actors);
        foreach (var entry in contents.Actors) await actors.CommitAsync(entry.ActorName, entry.Key, entry.State, ct: ct);
        CrashPoint.Reach("unpacking");
        var tasks = new PostgresDeferredRoleTaskStore(hosted.Database.Db);
        foreach (var task in contents.Parcel.Tasks) await tasks.UpsertAsync(task with { Scope = scope }, ct);
        var threads = new NamespacedThreadStore(scope, hosted.Threads);
        foreach (var thread in contents.Parcel.Threads) await threads.SaveAsync(thread.Agent, thread.Key, thread.Session, ct);
        var reminders = new NamespacedReminderStore(scope, hosted.Reminders);
        foreach (var r in contents.Parcel.Reminders)
            await reminders.ScheduleAsync(r.Actor, r.Key, r.Name, r.CorrelationId, r.DueAt - DateTimeOffset.UtcNow is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero, r.PeriodMs is { } period ? TimeSpan.FromMilliseconds(period) : null, ct);
        hosted.History.Import(scope, owner.Key, contents.Parcel.Flights);
        EventListener.Unpack(owner.Store, record, string.IsNullOrWhiteSpace(record.BindingsToml) ? null : profile.ParseDeployedBindings(record.BindingsToml), contents.Parcel.Events);
    }
}
