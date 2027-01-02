using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;

// Apply the same failure and checkpoint history as Python through the durable codec.
// Read the saved document back before asking which call an operator can confirm.
var policy = new OutboxRetryPolicy();
while (Console.ReadLine() is { } line)
{
    using var input = JsonDocument.Parse(line);
    var document = input.RootElement.GetProperty("entry").GetRawText();
    var rows = new List<object>();
    foreach (var step in input.RootElement.GetProperty("steps").EnumerateArray())
    {
        if (step.TryGetProperty("checkpoint", out var cursor))
            document = ActorStateCodec.AdvanceBatchCursor(document, "batch", cursor.GetInt32())!;
        var at = step.GetProperty("at").GetDateTimeOffset();
        document = ActorStateCodec.RecordBatchFailure(document, "batch",
            new BatchFailure("failure", at, step.GetProperty("dead").GetBoolean() ? null : at.AddSeconds(1),
                Effect: step.GetProperty("effect").GetInt32(), NotSent: step.GetProperty("unsent").GetBoolean()), out _);
        var batch = ActorStateCodec.DeserializeEntry(document).PendingBatches.Single();
        rows.Add(new
        {
            cursor = batch.DeliveredThrough, attempts = batch.Attempts, failed = batch.CurrentIndex,
            neverSent = batch.NeverSent, confirm = batch.FailedCall?.IdempotencyKey,
            first = batch.FirstFailedAtUtc, cutoff = batch.FirstFailedAtUtc + policy.Window,
            next = batch.NextAttemptAtUtc, remaining = batch.Effects.Skip(batch.CurrentIndex + 1).Select(e => e.EffectId),
            keys = batch.Effects.Select(e => ((InvokeIrreversibleToolOutbox)e.Effect).IdempotencyKey)
        });
    }
    Console.WriteLine(JsonSerializer.Serialize(rows));
}
