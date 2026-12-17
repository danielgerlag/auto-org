using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using SimpleSupportDesk.Contracts;

namespace SimpleSupportDesk;

// Plane 3 Leaf Implementation: implements the Roslyn-generated Plane 2 `IPaymentApiTool` interface.
// Zero boilerplate, zero string dictionaries, and automatic idempotency key from Plane 1's Outbox!
public sealed class PaymentApiTool : IPaymentApiTool
{
    public ConcurrentDictionary<string, (string TicketId, int AmountUsd)> Payouts { get; } = new(StringComparer.Ordinal);

    public Task<string> IssueRefundAsync(OrgCallContext ctx, string ticketId, int amountUsd, CancellationToken ct = default)
    {
        var key = ctx.IdempotencyKey ?? $"{ticketId}:{amountUsd}";
        Payouts.TryAdd(key, (ticketId, amountUsd));
        return Task.FromResult($"Refunded ${amountUsd} for {ticketId} (idempotencyKey={key})");
    }
}

public sealed class AutoManagerRoleTaskHandler : IRoleTaskHandler
{
    public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest req, CancellationToken ct = default)
        => Task.FromResult(new RoleTaskResponse(
            new Dictionary<string, object?> { ["approved"] = true, ["reason"] = $"Approved refund for {req.CorrelationId}" },
            "manager@example.com",
            Reason: $"Approved refund for {req.CorrelationId}"));
}
