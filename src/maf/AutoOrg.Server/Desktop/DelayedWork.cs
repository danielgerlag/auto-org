using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>What the owner did about one delivery.</summary>
/// <param name="SentAgain">How often they let it go on, by sending it again or by saying that its call went through.</param>
internal sealed record OwnerChoice(string Delivery, bool Stopped, int SentAgain);

/// <summary>Kept so that the owner is told about what they sent again, and not about what they stopped, also after a restart.</summary>
internal sealed record OwnerChoices(IReadOnlyList<OwnerChoice> Items)
{
    private const string Document = "delivery-choices";
    private const int Remembered = 1_000;

    public OwnerChoice? Find(string delivery) => Items.FirstOrDefault(i => i.Delivery == delivery);
    public static string NameOf(string orgId, string batchId) => $"{orgId}/{batchId}";

    public static OwnerChoices In(IHostStore store) => store.TryRead<OwnerChoices>(Document) ?? new([]);

    public static void Write(IHostStore store, OwnerChoice choice) => store.Update<OwnerChoices>(Document,
        known => new([.. (known?.Items ?? []).Where(i => i.Delivery != choice.Delivery).TakeLast(Remembered - 1), choice]));
}

/// <summary>
/// The owner's page for work that failed: what is still retried, and what was given up. It shows the outbox batches behind
/// `/v1/orgs/{orgId}/outbox`, and turns the owner's choice into one request to those routes for their passkey to sign.
/// </summary>
internal static class DelayedWork
{
    public const string Page = "/owner/delayed";
    private const int MaxShown = 100;

    public static async Task<IResult> ListAsync(HostOwner owner, Func<string, CancellationToken, Task<DesktopOrg?>> resolve, int from, CancellationToken ct)
    {
        var found = new List<(DesktopOrg Org, OrgFabricEngine.FailedOutboxBatchInfo Item)>();
        foreach (var record in await owner.OrgsAsync(ct).ConfigureAwait(false))
            if (await resolve(record.OrgId, ct).ConfigureAwait(false) is { } org)
                found.AddRange((await org.Engine.ListFailedOutboxBatchesAsync(ct).ConfigureAwait(false)).Select(item => (org, item)));
        return Results.Json(new
        {
            enrolled = owner.Passkey.Current is not null,
            from, total = found.Count,
            items = found.OrderBy(f => f.Item.Batch.FirstFailedAtUtc).ThenBy(f => f.Item.Batch.BatchId, StringComparer.Ordinal).Skip(from).Take(MaxShown).Select(f => Describe(f.Org.Record, f.Item, owner.Connections.RedactorFor(f.Org.Record)))
        });
    }

    private static object Describe(OrgDeploymentRecord org, OrgFabricEngine.FailedOutboxBatchInfo item, SecretRedactor redactor)
    {
        var (batch, effect) = (item.Batch, item.Batch.CurrentEffect);
        return new
        {
            orgId = org.OrgId, orgName = org.OrgName, draft = org.ToolMode != OrgDeploymentRecord.LiveMode,
            batchId = batch.BatchId, version = batch.Version, stopped = batch.Dead, needsConfirmation = item.NeedsConfirmation,
            effect = batch.CurrentReplay is { } replay ? Sentence(replay) : batch.CurrentName,
            details = (batch.CurrentReplay?.Payload ?? Details(effect)).ToDictionary(d => d.Key, d => redactor.Redact(Show(d.Value))),
            // The owner's pages are exempt from the redaction of answers, so this is the only one here. The key contains what the caller sent.
            reference = effect is InvokeIrreversibleToolOutbox tool ? redactor.Redact(tool.IdempotencyKey) : null,
            lastError = batch.LastError is { } error ? redactor.Redact(error) : null,
            isCall = batch.FailedCall is not null,
            after = batch.EffectsAfterCurrent.Select(e => (Text: Sentence(e), Details: Details(e)))
                .Concat(batch.ReplaysAfterCurrent.Select(r => (Text: Sentence(r), Details: r.Payload.AsEnumerable())))
                .Select(a => new { text = redactor.Redact(a.Text), details = a.Details.ToDictionary(d => d.Key, d => redactor.Redact(Show(d.Value))) }),
            firstFailedAt = batch.FirstFailedAtUtc, nextAttemptAt = batch.NextAttemptAtUtc, givesUpAt = batch.Dead ? null : item.GivesUpAtUtc
        };
    }

    private static string Sentence(OrgEnvelope replay) => $"Handles {replay.MsgType} from {replay.Sender}, which was waiting";

    private static string Sentence(OutboxEffect effect) => effect switch
    {
        InvokeIrreversibleToolOutbox tool => $"Calls {tool.ToolName}.{tool.OpName}",
        EmitMessageOutbox { Target: "External" } emit => $"Sends the result {emit.MsgType}",
        EmitMessageOutbox emit => $"Sends {emit.MsgType} to {emit.Target}",
        RoleTaskOutbox task => $"Asks {task.RoleName} to decide {task.TaskName}",
        EscalateOutbox escalation => $"Alerts {escalation.RoleName}: {escalation.Reason}",
        AppendMemoryOutbox append => $"Adds an entry to {append.MemoryName}",
        CurateMemoryOutbox curate => $"Accepts an entry in {curate.MemoryName}",
        ScheduleTimerOutbox timer => $"Starts the timer {timer.TimerName}",
        CancelTimerOutbox timer => $"Cancels the timer {timer.TimerName}",
        ScheduleReminderOutbox reminder => $"Sets the reminder {reminder.ReminderName}",
        CancelReminderOutbox reminder => $"Cancels the reminder {reminder.ReminderName}",
        _ => ActorDeliveryBatch.NameOf(effect)
    };

    private static IEnumerable<KeyValuePair<string, object?>> Details(OutboxEffect? effect) => effect switch
    {
        InvokeIrreversibleToolOutbox tool => tool.NamedArgs,
        EmitMessageOutbox emit => emit.Payload,
        RoleTaskOutbox task => task.ContextArgs,
        AppendMemoryOutbox append => [new("entry", append.Entry)],
        CurateMemoryOutbox curate => [new("entry", curate.Entry)],
        _ => []
    };

    private static string Show(object? value) => value switch
    {
        null => "—",
        string text => text,
        bool or JsonElement or JsonNode or System.Collections.IEnumerable => JsonSerializer.Serialize(value),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    /// <summary>
    /// The request that carries out what the owner chose, or why there is none. After the retry window, sending again needs
    /// their word that they checked. It becomes part of the request, so it is part of what they sign.
    /// </summary>
    public static async Task<(string Method, string? PathAndQuery, IResult? Refusal)> RequestForAsync(DesktopOrg org, JsonObject choice, CancellationToken ct)
    {
        var batchId = choice.Text("batchId") ?? "";
        var item = (await org.Engine.ListFailedOutboxBatchesAsync(ct).ConfigureAwait(false)).FirstOrDefault(i => i.Batch.BatchId == batchId);
        if (item is null) return ("", null, Refuse(StatusCodes.Status404NotFound, "gone", "This is no longer waiting. It got through, or somebody removed it."));
        if (choice.Text("version") != item.Batch.Version)
            return ("", null, Refuse(StatusCodes.Status409Conflict, "changed", "This changed while you looked at it. Nothing was done. Look at it again."));
        var route = (choice.Text("do"), item.Batch.Dead) switch
        {
            ("retry", false) => "retrying/{0}/retry",
            ("stop", false) => "retrying/{0}/stop",
            ("resend", true) => "dead/{0}/requeue",
            ("went-through", true) when item.Batch.FailedCall is not null => "dead/{0}/confirm-call",
            ("drop", true) => "dead/{0}",
            _ => null
        };
        if (route is null) return ("", null, Refuse(StatusCodes.Status400BadRequest, "invalid", "That can't be done with this."));
        var checkedFirst = choice["confirmed"] is JsonValue value && value.TryGetValue<bool>(out var yes) && yes;
        var sends = choice.Text("do") is "retry" or "resend";
        if (sends && item.NeedsConfirmation && !checkedFirst)
            return ("", null, Refuse(StatusCodes.Status409Conflict, "confirmation_required", "This may already have happened. Check that before you send it again."));
        // Only when it is needed: it starts the retry window again, which is wrong while the receiver still knows the call.
        var confirm = sends && item.Batch.Dead && item.NeedsConfirmation ? "&confirm=true" : "";
        return (choice.Text("do") == "drop" ? "DELETE" : "POST", $"/v1/orgs/{Uri.EscapeDataString(org.Record.OrgId)}/outbox/{string.Format(CultureInfo.InvariantCulture, route, Uri.EscapeDataString(batchId))}?version={item.Batch.Version}{confirm}", null);
    }

    private static IResult Refuse(int status, string code, string error) => Results.Json(new { ok = false, code, error }, statusCode: status);
}
