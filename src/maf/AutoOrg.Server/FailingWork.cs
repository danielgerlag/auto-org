using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>
/// Outbox batches that people should hear about, grouped by what fails: an outage of one tool is one thing, however many
/// batches it holds up. A batch that failed only a few times isn't here yet.
/// </summary>
/// <param name="Stopped">It was given up. Otherwise it is still retried.</param>
/// <param name="Since">When the first of them failed.</param>
internal sealed record FailingWork(string Effect, bool Stopped, DateTimeOffset? Since, IReadOnlyList<ActorDeliveryBatch> Batches)
{
    public static async Task<IReadOnlyList<FailingWork>> FindAsync(OrgFabricEngine engine, CancellationToken ct)
        => Group((await engine.ListFailedOutboxBatchesAsync(ct).ConfigureAwait(false)).Select(info => info.Batch));

    internal static IReadOnlyList<FailingWork> Group(IEnumerable<ActorDeliveryBatch> batches)
        => batches.Where(b => b.Dead || OutboxRetryPolicy.IsLate(b.Attempts))
            .GroupBy(b => (Effect: Describe(b.CurrentEffect), b.Dead))
            .Select(g => new FailingWork(g.Key.Effect, g.Key.Dead, g.Min(b => b.FirstFailedAtUtc), g.ToList()))
            .ToList();

    public static string Describe(OutboxEffect? effect) => effect switch
    {
        InvokeIrreversibleToolOutbox tool => $"{tool.ToolName}.{tool.OpName}",
        EmitMessageOutbox emit => $"emit {emit.MsgType} -> {emit.Target}",
        RoleTaskOutbox task => $"assign {task.TaskName} -> {task.RoleName}",
        AppendMemoryOutbox append => $"append {append.MemoryName}",
        CurateMemoryOutbox curate => $"curate {curate.MemoryName}",
        null => "replay",
        _ => effect.GetType().Name
    };
}
