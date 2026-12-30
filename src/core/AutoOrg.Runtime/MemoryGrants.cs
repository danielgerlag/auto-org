using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>Who may use which shared memory under one bundle.</summary>
public sealed class MemoryGrants
{
    internal static readonly MemoryGrants None = new([], []);

    private readonly Dictionary<string, MemoryGroupDecl> _groups;
    private readonly ILookup<string, MemoryGroupBinding> _memberships;

    public MemoryGrants(OrgSpec spec) : this(
        spec.MemoryGroups,
        [
            .. spec.Agents.SelectMany(agent => agent.MemoryGroups, (agent, group) => (agent.Name, group)),
            .. spec.Actors.SelectMany(actor => actor.MemoryGroups, (actor, group) => (actor.Name, new MemoryGroupBinding(group, null)))
        ])
    {
    }

    private MemoryGrants(IEnumerable<MemoryGroupDecl> groups, IEnumerable<(string Principal, MemoryGroupBinding Group)> memberships)
    {
        _groups = groups.ToDictionary(g => g.Name, StringComparer.Ordinal);
        _memberships = memberships.ToLookup(m => m.Principal, m => m.Group, StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="principal"/> is a member of one of the groups in <paramref name="claimed"/> that grants
    /// <paramref name="mode"/>. The claim comes from the bundle the work began under, and can only narrow what this one grants.
    /// </summary>
    public bool Allow(string principal, IEnumerable<MemoryGroupBinding> claimed, string storeName, string mode)
        => claimed.Any(claim => Permits(claim, mode)
            && _groups.TryGetValue(claim.GroupName, out var group)
            && group.Grants.TryGetValue(storeName, out var modes)
            && (modes.Contains(mode) || (mode == "append" && modes.Contains("write")))
            && _memberships[principal].Any(member => member.GroupName == claim.GroupName && Permits(member, mode)));

    private static bool Permits(MemoryGroupBinding membership, string mode)
        => membership.AttenuatedPerms is null || membership.AttenuatedPerms.Contains(mode);
}
