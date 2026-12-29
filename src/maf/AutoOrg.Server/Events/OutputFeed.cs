using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>
/// What organizations send to the outside, in order, for whoever follows them. It is the same as what `get_status` shows for
/// one piece of work, and includes what no piece of work caused, such as a reminder.
/// </summary>
internal static class OutputFeed
{
    public const string TypesPath = "/desktop/outputs";
    public const double MaxWaitSeconds = 25;
    private const int MaxOutputs = 100;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The messages an organization can send to the outside, with their schemas.</summary>
    public static IReadOnlyList<(string Message, JsonObject Schema)> Of(OrgSpec spec)
    {
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        var sent = spec.Actors.SelectMany(a => a.Handlers).SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<EmitStmt>().Where(e => e.Targets.Contains(ExternalIngressGuard.ExternalTarget)).Select(e => e.MsgType)
            .Concat(spec.Agents.SelectMany(a => a.Emits).Where(e => e.Targets.Contains(ExternalIngressGuard.ExternalTarget)).Select(e => e.MsgType)).ToHashSet(StringComparer.Ordinal);
        return spec.Messages.Where(m => sent.Contains(m.Name)).OrderBy(m => m.Name, StringComparer.Ordinal).Select(m => (m.Name, (JsonObject)ServerOpenApi.Standalone(ServerOpenApi.BuildMessageSchema(m, enums))!)).ToList();
    }

    /// <summary>
    /// The last few, newest last, cut to a readable length. What another app or a reminder started has no receipt to follow, so
    /// this is where an AI app reads how it ended. Null when the organization keeps no feed.
    /// </summary>
    public static async Task<IReadOnlyList<object>?> LatelyAsync(DesktopOrg org, CancellationToken ct)
    {
        const int count = 10, length = 500;
        if (org.Inbox?.Store is not { } store || !Keeps(store.Capabilities)) return null;
        var found = new List<NumberedOutput>();
        long at = Math.Max(0, (await store.ListOutputsAfterAsync(org.Record.OrgId, null, 1, ct: ct)).Next - count);
        for (var more = true; more && found.Count < count;)
        {
            var page = await store.ListOutputsAfterAsync(org.Record.OrgId, at, count - found.Count, ct: ct);
            found.AddRange(page.Outputs);
            (at, more) = (page.Next, page.HasMore);
        }
        return found.Select(o =>
        {
            var data = InboxEntryCodec.SerializePayload(o.Output.Payload);
            return (object)new { message = o.Output.MsgType, at = InboxEntryCodec.FormatTimestamp(o.Output.EmittedAtUtc), data = data.Length <= length ? data : data[..length] + "…" };
        }).ToList();
    }

    /// <summary>
    /// Names a place in one run of an organization. A draft, the live organization, and one made later under the same id each
    /// have their own feed, so a place in one means nothing in another.
    /// </summary>
    private static string RunOf(OrgDeploymentRecord record, DesktopProfile profile)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile.StateScope(record))))[..12];

    private static bool TryPlace(string text, out string run, out long seq)
    {
        (run, seq) = (text.Split('.')[0], 0);
        return text.Split('.') is [{ Length: 12 }, var number] && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    public static void Map(WebApplication app, DesktopProfile profile, Func<string, CancellationToken, Task<(DesktopOrg? Org, IResult? Error)>> find)
    {
        app.MapGet(TypesPath, async (HttpContext ctx, CancellationToken ct) =>
        {
            var owner = OwnerGate.CallerOf(ctx).Owner;
            var types = new List<object>();
            foreach (var record in await owner.OrgsAsync(ct))
            {
                DesktopOrg? org;
                try { (org, _) = await find(record.OrgId, ct); }
                // One organization that can't be read must not hide the others.
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    app.Logger.LogWarning(ex, "Can't list what {OrgId} sends", record.OrgId);
                    continue;
                }
                if (org?.Inbox is null || !Keeps(org.Inbox.Store.Capabilities)) continue;
                types.AddRange(Of(org.Engine.ActiveBundle.Spec).Select(o => new { orgId = owner.Outside(record.OrgId), org.Record.OrgName, draft = org.Record.IsDraft, message = o.Message, schema = o.Schema }));
            }
            return Results.Json(new { types }, Json);
        });

        app.MapGet("/desktop/orgs/{orgId}/outputs", async (string orgId, string? message, string? after, int? limit, string? wait, long? oldest, CancellationToken aborted) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(aborted, app.Lifetime.ApplicationStopping);
            var ct = stop.Token;
            var (org, error) = await find(orgId, ct);
            if (org is null) return error!;
            if (message is not null && Of(org.Engine.ActiveBundle.Spec).All(o => o.Message != message))
                return Results.Json(new { ok = false, code = "unknown_output", error = $"This organization doesn't send '{message}' to the outside." }, statusCode: 404);
            if (org.Inbox?.Store is not { } store || !Keeps(store.Capabilities))
                return Results.Json(new { ok = false, code = "no_feed", error = "This organization keeps no feed of what it sends." }, statusCode: 409);

            var run = RunOf(org.Record, profile);
            long? from = null;
            var truncated = false;
            if (!string.IsNullOrEmpty(after))
            {
                if (!TryPlace(after, out var theirs, out var seq))
                    return Results.Json(new { ok = false, code = "invalid_place", error = "'after' isn't a place that this server gave out." }, statusCode: 400);
                // Everything in this run is new to somebody who followed another one.
                (from, truncated) = theirs == run ? (seq, false) : (0, true);
            }
            var seconds = double.TryParse(wait, CultureInfo.InvariantCulture, out var asked) && double.IsFinite(asked) ? Math.Clamp(asked, 0, MaxWaitSeconds) : 0;
            var until = DateTimeOffset.UtcNow.AddSeconds(seconds);
            var pause = TimeSpan.FromMilliseconds(profile.Hosted is null ? 300 : 1_000);
            var most = Math.Clamp(limit ?? MaxOutputs, 1, MaxOutputs);
            if (oldest is { } age && from is not null)
            {
                // What is too old for the caller is passed over, up to the first output that isn't. What is stored from now
                // on is new to everybody, whenever it was sent.
                var since = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(age, 0, DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()));
                var end = (await store.ListOutputsAfterAsync(orgId, null, 1, message, ct)).Next;
                for (var more = true; more;)
                {
                    var page = await store.ListOutputsAfterAsync(orgId, from, MaxOutputs, message, ct);
                    truncated |= page.Truncated;
                    if (page.Outputs.TakeWhile(o => o.Seq <= end && o.Output.EmittedAtUtc < since).ToList() is not { Count: > 0 } old) break;
                    (from, truncated, more) = (old[^1].Seq, true, page.HasMore && old.Count == page.Outputs.Count);
                }
            }
            while (true)
            {
                var (found, at, more, gap) = await store.ListOutputsAfterAsync(orgId, from, most, message, ct);
                truncated |= gap;
                if (found.Count > 0 || more || truncated || DateTimeOffset.UtcNow >= until)
                {
                    string Place(long seq) => string.Create(CultureInfo.InvariantCulture, $"{run}.{seq}");
                    return Results.Json(new
                    {
                        // Where this answer starts. After a gap that is right before the oldest output that it has.
                        start = Place(from is { } known && !truncated ? known : found.Count > 0 ? found[0].Seq - 1 : at),
                        outputs = found.Select(o => new
                        {
                            id = o.Output.EnvelopeId, message = o.Output.MsgType, at = InboxEntryCodec.FormatTimestamp(o.Output.EmittedAtUtc), place = Place(o.Seq),
                            payload = JsonNode.Parse(InboxEntryCodec.SerializePayload(o.Output.Payload))
                        }),
                        next = Place(at), more, truncated
                    }, Json);
                }
                // What was looked through so far needn't be looked through again.
                from = at;
                await Task.Delay(pause, ct);
            }
        });
    }

    private static bool Keeps(string capabilities) => capabilities.Split(';').Contains(IInboxStore.OrderedOutputs);
}
