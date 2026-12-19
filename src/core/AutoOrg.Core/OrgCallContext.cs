namespace AutoOrg.Core;

/// <summary>
/// Lightweight invocation metadata passed to Plane 3 typed tool and extern fn adapters.
/// Zero framework/SDK dependencies.
/// </summary>
public sealed record OrgCallContext(
    string CorrelationId,
    string CallerPrincipal,
    string? IdempotencyKey = null,
    string? CallerKey = null);
