using System.Text.Json.Nodes;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

/// <summary>Promotes or discards what waits for a curator.</summary>
public static class MemoryCuration
{
    public static IResult? Apply(ScopedMemoryBroker memory, string storeName, string curator, JsonObject body,
        string action, out int promoted)
    {
        promoted = 0;
        try { return ApplyToStore(memory, storeName, curator, body, action, out promoted); }
        catch (UnknownMemoryStoreException) { return UnknownStore(storeName); }
    }

    private static IResult? ApplyToStore(ScopedMemoryBroker memory, string storeName, string curator, JsonObject body,
        string action, out int promoted)
    {
        promoted = 0;
        var promote = action != "discard";
        int? index = body["index"] is JsonValue value && value.TryGetValue<int>(out var i) ? i : null;
        if (body.TryGetPropertyValue("expectedProposal", out var expected))
        {
            if (index is not >= 0 || expected is not JsonObject proposal ||
                proposal["proposedBy"] is not JsonValue by || !by.TryGetValue<string>(out var author) ||
                proposal["entry"] is not JsonValue text || !text.TryGetValue<string>(out var entry) ||
                action is not ("promote" or "discard"))
                return Results.BadRequest(new { ok = false, error = "Expected a nonnegative index, proposedBy and entry strings, and promote or discard." });
            if (!memory.TryCurateStagedAtIndex(storeName, index.Value, (author, entry), promote))
                return Results.Conflict(new { ok = false, error = "Proposal changed or conditional curation is unsupported." });
            promoted = promote ? 1 : 0;
        }
        else if (index is int position)
            promoted = memory.CurateStagedAtIndex(curator, storeName, position, promote);
        else if (promote)
            promoted = memory.CurateStagedProposals(curator, storeName);
        else
            memory.ClearStaged(storeName);
        return null;
    }

    /// <summary>The answer for a store the active bundle doesn't have.</summary>
    public static IResult UnknownStore(string storeName) => Results.NotFound(new { error = $"Unknown memory store '{storeName}'." });
}
