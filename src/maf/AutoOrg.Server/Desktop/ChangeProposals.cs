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
    string? Outcome = null)
{
    /// <summary>What the organization connects to, as the owner is shown it.</summary>
    public string? Connections { get; init; }

    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Declined = "declined";
    public const string Superseded = "superseded";
    public const string Stale = "stale";
    public const string Failed = "failed";
}

internal sealed partial class ChangeProposalStore
{
    private const int RetainedClosed = 200;
    private readonly string _dir;
    private readonly object _gate = new();

    public ChangeProposalStore(string ownerDirectory)
    {
        _dir = DirectoryIn(ownerDirectory);
        DesktopFiles.CreatePrivateDirectory(_dir);
    }

    public static string DirectoryIn(string ownerDirectory) => Path.Combine(ownerDirectory, "proposals");

    [GeneratedRegex(@"^p_[0-9a-f]{32}\z")]
    private static partial Regex ValidId();

    /// <summary>Adds a proposal. A newer request of the same kind for the same org replaces the one still waiting.</summary>
    public ChangeProposal Add(ChangeProposal proposal)
    {
        lock (_gate)
        {
            var all = List();
            foreach (var old in all.Where(p => p.Status == ChangeProposal.Pending && p.OrgId == proposal.OrgId && p.Kind == proposal.Kind))
                Write(old with { Status = ChangeProposal.Superseded });
            foreach (var old in all.Where(p => p.Status != ChangeProposal.Pending).OrderByDescending(p => p.CreatedAt).Skip(RetainedClosed))
                File.Delete(PathFor(old.Id));
            Write(proposal);
            return proposal;
        }
    }

    public ChangeProposal? Find(string id) => ValidId().IsMatch(id) ? Read(PathFor(id)) : null;

    /// <summary>A proposal that can't be read can't be approved, and doesn't stand in the way of the others.</summary>
    private static ChangeProposal? Read(string path)
    {
        try { return DesktopFiles.ReadJson<ChangeProposal>(path); }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"[aorg-server] {ex.Message}");
            return null;
        }
    }

    public IReadOnlyList<ChangeProposal> List()
    {
        lock (_gate)
            return Directory.EnumerateFiles(_dir, "p_*.json")
                .Select(Read).OfType<ChangeProposal>()
                .OrderByDescending(p => p.CreatedAt).ToList();
    }

    /// <summary>Closes a proposal if it is still waiting. Returns null when something else closed it first.</summary>
    public ChangeProposal? Close(string id, string status, string? outcome = null)
    {
        lock (_gate)
        {
            if (Find(id) is not { Status: ChangeProposal.Pending } current) return null;
            var closed = current with { Status = status, Outcome = outcome };
            Write(closed);
            return closed;
        }
    }

    public static string NewId() => $"p_{Guid.NewGuid():N}";

    private void Write(ChangeProposal proposal) => DesktopFiles.WritePrivateJson(PathFor(proposal.Id), proposal);
    private string PathFor(string id) => Path.Combine(_dir, $"{id}.json");
}
