using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Runtime.Maf;
using SalesOrg.Contracts;

namespace SalesOrg;

public sealed record LedgerEntry(string DealId, string Sku, int Qty, int TotalUsd, string Memo, string IdempotencyKey);
public sealed record SentEmail(string DealId, string LeadName, string Subject, string Body);

/// <summary>
/// Simulated company ERP books (Inventory Stock + General Ledger + Outbound Email log) with idempotency tracking.
/// </summary>
public sealed class CompanyBooks
{
    public ConcurrentDictionary<string, int> StockBySku { get; } = new(StringComparer.Ordinal)
    {
        ["CLOUD-PRO"] = 25,
        ["EDGE-BOX"] = 2
    };

    public ConcurrentBag<SentEmail> SentEmails { get; } = [];
    public ConcurrentBag<LedgerEntry> LedgerEntries { get; } = [];
    public ConcurrentDictionary<string, string> IdempotencyCache { get; } = new(StringComparer.Ordinal);
    public int TotalBookedRevenueUsd => LedgerEntries.Sum(e => e.TotalUsd);
}

public sealed class StockLookupTool(CompanyBooks books) : IStockLookupTool
{
    public Task<int> CheckStockAsync(OrgCallContext ctx, string sku, CancellationToken ct = default)
        => Task.FromResult(books.StockBySku.TryGetValue(sku, out var qty) ? qty : 0);
}

public sealed class EmailApiTool(CompanyBooks books) : IEmailApiTool
{
    public Task<string> SendCampaignEmailAsync(OrgCallContext ctx, string dealId, string leadName, string subject, string body, CancellationToken ct = default)
    {
        var key = ctx.IdempotencyKey ?? $"{dealId}:email";
        return Task.FromResult(books.IdempotencyCache.GetOrAdd(key, _ =>
        {
            books.SentEmails.Add(new SentEmail(dealId, leadName, subject, body));
            return $"Sent campaign email to {leadName}: \"{subject}\"";
        }));
    }
}

public sealed class InventoryApiTool(CompanyBooks books) : IInventoryApiTool
{
    public Task<string> DecrementStockAsync(OrgCallContext ctx, string dealId, string sku, int qty, CancellationToken ct = default)
    {
        var key = ctx.IdempotencyKey ?? $"{dealId}:stock:{sku}:{qty}";
        return Task.FromResult(books.IdempotencyCache.GetOrAdd(key, _ =>
        {
            var remaining = books.StockBySku.AddOrUpdate(sku, 0, (_, cur) => cur - qty);
            return $"Decremented {sku} by {qty} (remaining={remaining})";
        }));
    }
}

public sealed class LedgerApiTool(CompanyBooks books) : ILedgerApiTool
{
    public Task<string> PostRevenueAsync(OrgCallContext ctx, string dealId, string sku, int qty, int totalUsd, string memo, CancellationToken ct = default)
    {
        var key = ctx.IdempotencyKey ?? $"{dealId}:ledger";
        return Task.FromResult(books.IdempotencyCache.GetOrAdd(key, _ =>
        {
            books.LedgerEntries.Add(new LedgerEntry(dealId, sku, qty, totalUsd, memo, key));
            return $"Posted ${totalUsd} revenue for {dealId} ({qty}x {sku}) — {memo}";
        }));
    }
}

public sealed class SalesExterns : IOrgExternDispatcher
{
    public Task<object?> InvokeAsync(string fnName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        if (fnName != "calc_net_total") throw new KeyNotFoundException(fnName);
        var qty = Convert.ToInt32(args["qty"]);
        var unit = Convert.ToInt32(args["unit_price_usd"]);
        var disc = Convert.ToInt32(args["discount_pct"]);
        var gross = qty * unit;
        var net = (int)Math.Round(gross * (100 - disc) / 100.0);
        return Task.FromResult<object?>(Math.Max(0, net));
    }
}

public sealed class SalesVpRoleTaskHandler : IRoleTaskHandler
{
    public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest req, CancellationToken ct = default)
        => Task.FromResult(new RoleTaskResponse(new Dictionary<string, object?> { ["approved"] = true }, "vp.sales@acme.example", Reason: $"VP approved enterprise discount for {req.CorrelationId}"));
}

/// <summary>
/// Plane 3 plugin discovered by `aorg viz --tools-assembly .../SalesOrg.dll` (zero viz boilerplate in Program.cs!).
/// </summary>
public sealed class SalesOrgToolModule : IOrgToolModule
{
    private readonly CompanyBooks _books = new();

    public IReadOnlyList<IOrgToolAdapter> CreateTools(IReadOnlyDictionary<string, string> options) =>
    [
        TypedContractBridge.AdaptTool<IStockLookupTool>(new StockLookupTool(_books)),
        TypedContractBridge.AdaptTool<IEmailApiTool>(new EmailApiTool(_books)),
        TypedContractBridge.AdaptTool<IInventoryApiTool>(new InventoryApiTool(_books)),
        TypedContractBridge.AdaptTool<ILedgerApiTool>(new LedgerApiTool(_books))
    ];

    public IOrgExternDispatcher CreateExterns(IReadOnlyDictionary<string, string> options) => new SalesExterns();
    public IRoleTaskHandler CreateRoleTaskHandler(IReadOnlyDictionary<string, string> options) => new SalesVpRoleTaskHandler();
}
