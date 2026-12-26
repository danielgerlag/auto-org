using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoOrg.Server;

/// <summary>One thing the owner should know before agreeing. Level: `danger`, `warning` or `info`. A long detail starts folded.</summary>
public sealed record ProposalPoint(string Level, string Text, string? Detail = null, bool Long = false);

/// <summary>
/// A request the agent made that only the owner can carry out: the exact HTTP request, and the deployment it was made
/// against. It applies only while that deployment is still current.
/// </summary>
public sealed record ChangeProposal(
    string Id,
    string OrgId,
    string Kind,
    string Title,
    IReadOnlyList<ProposalPoint> Points,
    string Method,
    string PathAndQuery,
    string Body,
    long Generation,
    string? Incarnation,
    DateTimeOffset CreatedAt,
    string Status = ChangeProposal.Pending,
    string? Outcome = null,
    DateTimeOffset? ApplyingSince = null)
{
    /// <summary>What the organization connects to, as the owner is shown it.</summary>
    public string? Connections { get; init; }

    public const string Pending = "pending";
    public const string Applying = "applying";
    public const string Applied = "applied";
    public const string Declined = "declined";
    public const string Superseded = "superseded";
    public const string Stale = "stale";
    public const string Failed = "failed";
}

internal sealed partial class ChangeProposalStore(IHostStore store)
{
    private const int RetainedClosed = 200;
    /// <summary>Longer than an approved request can take, so an older one was interrupted.</summary>
    private static readonly TimeSpan ApplyLimit = TimeSpan.FromMinutes(6);

    [GeneratedRegex(@"^p_[0-9a-f]{32}\z")]
    private static partial Regex ValidId();

    private static string NameOf(string id) => $"proposals/{id}";

    /// <summary>Adds a proposal. A newer request of the same kind for the same org replaces the one still waiting.</summary>
    public ChangeProposal Add(ChangeProposal proposal)
    {
        var all = List();
        foreach (var old in all.Where(p => p.Status == ChangeProposal.Pending && p.OrgId == proposal.OrgId && p.Kind == proposal.Kind))
            Close(old.Id, ChangeProposal.Superseded);
        foreach (var old in all.Where(p => p.Status is not (ChangeProposal.Pending or ChangeProposal.Applying)).Skip(RetainedClosed))
            store.Delete(NameOf(old.Id));
        store.Update<ChangeProposal>(NameOf(proposal.Id), _ => proposal);
        return proposal;
    }

    public ChangeProposal? Find(string id) => ValidId().IsMatch(id) && store.TryRead<ChangeProposal>(NameOf(id)) is { } found ? Settled(found) : null;

    public IReadOnlyList<ChangeProposal> List() => store.List<ChangeProposal>("proposals/p_").Select(Settled).OrderByDescending(p => p.CreatedAt).ToList();

    /// <summary>What was being carried out when its process stopped is never tried again: it may have happened.</summary>
    private static ChangeProposal Settled(ChangeProposal p) => p.Status == ChangeProposal.Applying && p.ApplyingSince + ApplyLimit < DateTimeOffset.UtcNow
        ? p with { Status = ChangeProposal.Failed, Outcome = "The server stopped while this was being carried out. Check the organization, and ask again if it didn't happen." }
        : p;

    /// <summary>Claims a waiting proposal for carrying out. False when another approval already did.</summary>
    public bool TryApply(string id) => Move(id, ChangeProposal.Pending, p => p with { Status = ChangeProposal.Applying, ApplyingSince = DateTimeOffset.UtcNow }) is not null;

    public void Finish(string id, string status, string? outcome) => Move(id, ChangeProposal.Applying, p => p with { Status = status, Outcome = outcome });

    /// <summary>Closes a proposal if it is still waiting. Returns null when something else closed it first.</summary>
    public ChangeProposal? Close(string id, string status, string? outcome = null) => Move(id, ChangeProposal.Pending, p => p with { Status = status, Outcome = outcome });

    private ChangeProposal? Move(string id, string from, Func<ChangeProposal, ChangeProposal> change)
        => ValidId().IsMatch(id) ? store.Update<ChangeProposal>(NameOf(id), p => p?.Status == from ? change(p) : null) : null;

    public static string NewId() => $"p_{Guid.NewGuid():N}";
}
