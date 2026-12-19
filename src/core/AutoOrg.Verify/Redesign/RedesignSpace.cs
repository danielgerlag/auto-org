using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Verify.Redesign;

/// <summary>Structural slot kinds a redesign space may open.</summary>
public static class RedesignSlotKinds
{
    /// <summary>Route a decision row to another result that the same decision already returns.</summary>
    public const string Route = "route";
    /// <summary>Delegate an actor-to-actor `emit` to another actor that accepts the message from the sender.</summary>
    public const string Delegate = "delegate";
    /// <summary>Assign a role task to another declared role (and accept its response from that role).</summary>
    public const string Reviewer = "reviewer";
    /// <summary>Escalate to another declared role.</summary>
    public const string Escalation = "escalation";

    public static readonly IReadOnlyList<string> All = [Route, Delegate, Reviewer, Escalation];
}

/// <summary>
/// One explicitly permitted structural alternative. Sites are located by name: <c>decision</c> + 1-based <c>row</c> for
/// <see cref="RedesignSlotKinds.Route"/>; <c>actor</c> + <c>handler</c> (message type) + an optional 1-based
/// <c>occurrence</c> for the statement kinds, narrowed by <c>message</c> (delegate) or <c>task</c> (reviewer).
/// <c>alternatives</c> name existing results, actors or roles; they are never inserted as free-form source.
/// </summary>
public sealed record RedesignSlot(
    string Id,
    string Kind,
    IReadOnlyList<string> Alternatives,
    string? Decision = null,
    int? Row = null,
    string? Actor = null,
    string? Handler = null,
    string? Message = null,
    string? Task = null,
    int? Occurrence = null);

/// <summary>
/// The human-authored search space for `aorg redesign`: which structural alternatives may be proposed, who must approve a
/// promotion, and how much measured improvement is required. Protected law (verify blocks, roles, approvals, policies,
/// learn blocks) cannot be addressed by any slot kind.
/// </summary>
public sealed record RedesignSpace(
    string Schema,
    string ApprovalRole,
    IReadOnlyList<RedesignSlot> Slots,
    double MinImprovement = 0.0,
    bool AllowRegressions = false,
    int MaxCandidates = 64)
{
    public const string SchemaV1 = "autoorg.redesign.space/v1";
    public const int HardCandidateLimit = 4096;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static RedesignSpace Parse(string json)
    {
        RedesignSpace? space;
        try { space = JsonSerializer.Deserialize<RedesignSpace>(json, Json); }
        catch (JsonException ex) { throw new RedesignException($"Invalid redesign space: {ex.Message}"); }
        if (space is null) throw new RedesignException("Invalid redesign space: empty document.");
        space.Validate();
        return space;
    }

    private void Validate()
    {
        if (!string.Equals(Schema, SchemaV1, StringComparison.Ordinal))
            throw new RedesignException($"Unsupported redesign space schema '{Schema}'; expected '{SchemaV1}'.");
        if (string.IsNullOrWhiteSpace(ApprovalRole))
            throw new RedesignException("Redesign space must name an `approvalRole`.");
        if (Slots.Count == 0) throw new RedesignException("Redesign space declares no slots.");
        if (!double.IsFinite(MinImprovement) || MinImprovement < 0 || MinImprovement >= 1)
            throw new RedesignException("`minImprovement` must be in [0, 1).");
        if (MaxCandidates < 1 || MaxCandidates > HardCandidateLimit)
            throw new RedesignException($"`maxCandidates` must be between 1 and {HardCandidateLimit}.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in Slots)
        {
            if (s is null) throw new RedesignException("Redesign space contains a null slot.");
            if (string.IsNullOrWhiteSpace(s.Id) || !ids.Add(s.Id))
                throw new RedesignException($"Slot ids must be non-empty and unique ('{s.Id}').");
            if (!RedesignSlotKinds.All.Contains(s.Kind))
                throw new RedesignException($"Slot '{s.Id}' has unknown kind '{s.Kind}'. Expected {string.Join(", ", RedesignSlotKinds.All)}.");
            if (s.Alternatives.Count == 0 || s.Alternatives.Any(string.IsNullOrWhiteSpace))
                throw new RedesignException($"Slot '{s.Id}' must list at least one non-empty alternative.");
            if (s.Occurrence is < 1) throw new RedesignException($"Slot '{s.Id}': `occurrence` is 1-based.");
            if (s.Kind == RedesignSlotKinds.Route)
            {
                if (string.IsNullOrWhiteSpace(s.Decision) || s.Row is null or < 1)
                    throw new RedesignException($"Route slot '{s.Id}' needs `decision` and a 1-based `row`.");
            }
            else if (string.IsNullOrWhiteSpace(s.Actor) || string.IsNullOrWhiteSpace(s.Handler))
                throw new RedesignException($"Slot '{s.Id}' needs `actor` and `handler`.");
            if (s.Kind == RedesignSlotKinds.Delegate && string.IsNullOrWhiteSpace(s.Message))
                throw new RedesignException($"Delegate slot '{s.Id}' needs `message`.");
            if (s.Kind == RedesignSlotKinds.Reviewer && string.IsNullOrWhiteSpace(s.Task))
                throw new RedesignException($"Reviewer slot '{s.Id}' needs `task`.");
        }
    }
}

/// <summary>A redesign input or check failed; the workflow fails closed.</summary>
public sealed class RedesignException(string message) : Exception(message);
