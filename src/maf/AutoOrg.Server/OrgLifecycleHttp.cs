using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// The deployments of a control plane (`/v1/orgs`): list, inspect, deploy, compare, upgrade, pause, resume and delete. Every
/// change is saved to the registry first, and the mounts follow it.
/// </summary>
internal sealed class OrgLifecycleHttp(
    WebApplication app,
    ServerSecurityPolicy security,
    AutoOrgServerOptions options,
    IOrgRegistryStore registry,
    OrgMounts mounts,
    OrgBindingsConfig? baseBindings,
    string? baseBindingsDir,
    OwnerGate? gate)
{
    private readonly ProofTrustOptions _proofTrust = options.BuildProofTrust();

    /// <summary>Answers a deployment that changed underneath a request with 409, and one whose store is out of reach with 503.</summary>
    public static void UseErrorHandling(WebApplication app) => app.Use(async (ctx, next) =>
    {
        try { await next(); }
        catch (DeploymentConflictException ex)
        {
            ctx.Response.StatusCode = StatusCodes.Status409Conflict;
            await ctx.Response.WriteAsJsonAsync(new { ok = false, error = ex.Message });
        }
        catch (ConservationUnavailable ex)
        {
            await StoreErrorHttp.UnavailableResult(ctx, 5, message: ex.Message).ExecuteAsync(ctx);
        }
    });

    public void MapEndpoints()
    {
        app.MapRead(security, "/v1/orgs", ListAsync);
        app.MapRead(security, "/v1/orgs/{orgId}", ctx => WithRecordAsync(ctx, DescribeAsync));
        app.MapAdmin(security, "POST", "/v1/orgs/{orgId}/deploy", DeployAsync);
        app.MapRead(security, "/v1/orgs/{orgId}/diff", DiffAsync, method: "POST");
        app.MapAdmin(security, "POST", "/v1/orgs/{orgId}/upgrade", UpgradeAsync);
        app.MapAdmin(security, "POST", "/v1/orgs/{orgId}/pause", ctx => WithRecordAsync(ctx, (_, record) => SetStatusAsync(record, "paused", "pause", ctx.RequestAborted)));
        app.MapAdmin(security, "POST", "/v1/orgs/{orgId}/resume", ctx => WithRecordAsync(ctx, (_, record) => SetStatusAsync(record, "active", "resume", ctx.RequestAborted)));
        app.MapAdmin(security, "DELETE", "/v1/orgs/{orgId}", ctx => WithRecordAsync(ctx, DeleteAsync));
    }

    private async Task<IResult> WithRecordAsync(HttpContext ctx, Func<HttpContext, OrgDeploymentRecord, Task<IResult>> handler)
    {
        var orgId = ctx.RouteValue("orgId");
        if (!OrgIdValidator.IsValid(orgId)) return OrgMounts.InvalidId(orgId).ToResult();
        return await registry.GetAsync(orgId, ctx.RequestAborted) is { } record ? await handler(ctx, record) : OrgMounts.Unknown(orgId).ToResult();
    }

    private async Task<IResult> ListAsync(HttpContext ctx)
    {
        var orgs = await (gate is null ? registry.ListAsync(ctx.RequestAborted) : OwnerGate.CallerOf(ctx).Owner.OrgsAsync(ctx.RequestAborted));
        return Results.Json(new
        {
            orgs = orgs.Select(o => new
            {
                o.OrgId, o.Generation, o.Status, o.OrgName, o.OrgVersion,
                o.ContractSha256, o.LawSha256, o.UpdatedAt, o.ToolMode
            })
        });
    }

    private async Task<IResult> DescribeAsync(HttpContext ctx, OrgDeploymentRecord record)
    {
        var history = await registry.GetHistoryAsync(record.OrgId, ctx.RequestAborted);
        return Results.Json(new
        {
            record.OrgId, record.Generation, record.Status, record.OrgName, record.OrgVersion,
            record.ContractSha256, record.LawSha256, record.UpdatedAt, record.ToolMode, deleteRevision = DeleteRevision(record), history
        });
    }

    /// <summary>What a caller sends back to delete exactly the deployment it looked at.</summary>
    private string? DeleteRevision(OrgDeploymentRecord record) =>
        registry.SupportsConditionalDelete && !string.IsNullOrEmpty(record.Incarnation)
            ? $"{record.Generation}:{record.Incarnation}" : null;

    private async Task<IResult> DeployAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        var rawBody = await ctx.ReadBodyAsync();
        var orgId = ctx.RouteValue("orgId");
        if (!OrgIdValidator.IsValid(orgId)) return OrgMounts.InvalidId(orgId).ToResult();
        return await WithRequestAsync(rawBody, async request =>
        {
            var (bundle, rawAorg) = DeploymentRequests.ParseBundle(request, options.EffectiveProofPolicy, _proofTrust);
            var bindingsToml = request["bindingsToml"]?.GetValue<string>();
            var bindings = CheckBindings(bindingsToml, bundle.Spec);

            var previous = bundle.Spec.Verifications.Any(v => v.ConservationClaims.Count > 0)
                ? await registry.GetAsync(orgId, ct) : null;
            var candidate = new OrgDeploymentRecord(
                OrgId: orgId,
                Generation: 0,
                Status: "active",
                OrgName: bundle.Spec.Name,
                OrgVersion: bundle.Spec.Version,
                ContractSha256: bundle.ContractSha256,
                LawSha256: bundle.LawSha256,
                BundleJson: bundle.ToManifestJson(),
                RawAorgSource: rawAorg,
                BindingsToml: bindingsToml,
                UpdatedAt: DateTimeOffset.UtcNow)
            {
                ToolMode = gate?.ToolModeFor(ctx),
                ConservationStoreId = mounts.DeploymentStoreId(bundle, bindings?.Actors, bindingsToml, previous)
            };
            if (candidate.RequiresFreshState && previous is not { ConservationInboxLocator: null })
                candidate = candidate with { ConservationInboxLocator = await mounts.InboxLocatorAsync(bindings?.Actors, ct) };
            await mounts.ValidateMountAsync(candidate, previous, ct);
            var saved = await registry.SaveAsync(candidate, "deploy", ct);

            await mounts.EnsureOrgUpToDateAsync(orgId, ct);
            return Results.Json(new
            {
                ok = true, saved.OrgId, saved.Generation, saved.Status,
                saved.OrgName, saved.OrgVersion, saved.ContractSha256, saved.LawSha256
            });
        });
    }

    private async Task<IResult> DiffAsync(HttpContext ctx)
    {
        var rawBody = await ctx.ReadBodyAsync();
        var (org, refusal) = await mounts.FindAsync(ctx);
        if (org is null) return refusal!.ToResult();
        if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var request, out var parseError))
            return GuardedRoutes.Refused(StatusCodes.Status400BadRequest, parseError);

        try
        {
            var (candidate, _) = DeploymentRequests.ParseBundle(request!, options.EffectiveProofPolicy, _proofTrust);
            var current = org.Engine.ActiveBundle;
            var diff = StateMigrator.ClassifyUpgrade(current.Spec, candidate.Spec);
            return Results.Json(new
            {
                orgId = org.OrgId,
                currentVersion = current.Spec.Version,
                candidateVersion = candidate.Spec.Version,
                currentContractSha256 = current.ContractSha256,
                candidateContractSha256 = candidate.ContractSha256,
                currentLawSha256 = current.LawSha256,
                candidateLawSha256 = candidate.LawSha256,
                classification = diff.Classification,
                canHotSwap = diff.Classification is "NO_SEMANTIC_CHANGE" or "HOT_SWAP_SAFE" or "MIGRATION_SAFE",
                detail = diff.Detail
            });
        }
        catch (Exception ex)
        {
            return GuardedRoutes.Refused(StatusCodes.Status422UnprocessableEntity, ex.Message);
        }
    }

    private async Task<IResult> UpgradeAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        var rawBody = await ctx.ReadBodyAsync();
        var (org, refusal) = await mounts.FindAsync(ctx);
        if (org is null) return refusal!.ToResult();
        return await WithRequestAsync(rawBody, async request =>
        {
            var policy = options.EffectiveProofPolicy;
            var (bundle, rawAorg) = DeploymentRequests.ParseBundle(request, policy, _proofTrust);
            if (!bundle.CanHotSwapFrom(org.Engine.ActiveBundle, policy, _proofTrust, out var reason))
                return GuardedRoutes.Refused(StatusCodes.Status409Conflict, $"Upgrade rejected: {reason}");

            var upgradePolicy = (request["policy"]?.GetValue<string>() ?? "").ToLowerInvariant() is "drain" or "drain_in_flight"
                ? UpgradePolicy.DrainInFlight : UpgradePolicy.MigrateInPlace;
            var previous = org.Record;
            var bindingsToml = request["bindingsToml"]?.GetValue<string>() ?? previous.BindingsToml;
            var bindings = CheckBindings(bindingsToml, bundle.Spec);
            // With the same bindings the running engine is upgraded. It must not refuse a bundle that is already registered.
            if ((bindingsToml ?? "") == (previous.BindingsToml ?? "")) org.Engine.CheckUpgrade(bundle);

            var candidate = previous with
            {
                OrgName = bundle.Spec.Name,
                OrgVersion = bundle.Spec.Version,
                ContractSha256 = bundle.ContractSha256,
                LawSha256 = bundle.LawSha256,
                BundleJson = bundle.ToManifestJson(),
                RawAorgSource = string.IsNullOrEmpty(rawAorg) ? previous.RawAorgSource : rawAorg,
                BindingsToml = bindingsToml,
                ConservationStoreId = mounts.DeploymentStoreId(bundle, bindings?.Actors, bindingsToml, previous),
                UpgradePolicyName = upgradePolicy.ToString()
            };
            await mounts.ValidateMountAsync(candidate, previous, ct);
            var saved = await registry.SaveAsync(candidate, $"upgrade:{upgradePolicy}", ct);

            await mounts.EnsureOrgUpToDateAsync(org.OrgId, ct);
            return Results.Json(new
            {
                ok = true, saved.OrgId, saved.Generation, saved.OrgVersion,
                saved.ContractSha256, saved.LawSha256, policy = upgradePolicy.ToString()
            });
        });
    }

    /// <summary>Reads a deploy or upgrade request, and answers 422 when what it asks for can't run here.</summary>
    private static async Task<IResult> WithRequestAsync(string rawBody, Func<JsonObject, Task<IResult>> handler)
    {
        if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var request, out var parseError))
            return GuardedRoutes.Refused(StatusCodes.Status400BadRequest, parseError);
        try
        {
            return await handler(request!);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OrgBundleIntegrityException or OrgBindingsValidationException or ArgumentException or UnauthorizedAccessException)
        {
            return GuardedRoutes.Refused(StatusCodes.Status422UnprocessableEntity, ex.Message);
        }
    }

    /// <summary>The bindings a deployment would run with: its own when it has some, otherwise the server's.</summary>
    private OrgBindingsConfig? CheckBindings(string? toml, OrgSpec spec)
    {
        if (string.IsNullOrWhiteSpace(toml))
        {
            // The desktop app gives each organization its own bindings instead.
            if (baseBindings is not null && options.Desktop is null) OrgBindingsLoader.ValidateAgainstSpec(baseBindings, spec);
            return baseBindings;
        }
        var bindings = options.Desktop?.CheckDeployedBindings(toml, spec) ?? DeploymentRequests.ParseBindings(toml);
        DeploymentRequests.ValidateBindings(bindings, baseBindingsDir);
        var authConfig = OrgRuntimeConfig.FromParsed(bindings, spec, baseBindingsDir);
        if (options.Desktop is null)
        {
            foreach (var store in bindings.MemoryBindings.Values)
                if (!options.Plugins!.Memory.ContainsKey(store.Backend))
                    throw new OrgBindingsValidationException($"Memory provider '{store.Backend}' is not installed.");
            if (authConfig.Messaging is { } messaging)
            {
                MessagingHost.Validate(spec, messaging);
                foreach (var connection in messaging.Connections.Values)
                    if (!options.Plugins!.Messaging.ContainsKey(connection.Provider))
                        throw new OrgBindingsValidationException($"Messaging provider '{connection.Provider}' is not installed.");
            }
        }
        foreach (var auth in options.Plugins!.Models.Where(m => bindings.Providers.ContainsKey(m.Name)
                     || bindings.ModelTiers.Values.Any(t => t.Provider.Equals(m.Name, StringComparison.OrdinalIgnoreCase))
                     || bindings.DecisionTiers.Values.Any(t => t.Provider.Equals(m.Name, StringComparison.OrdinalIgnoreCase)))
                     .OfType<AutoOrg.Runtime.Maf.IModelAuthenticationProvider>())
            auth.ValidateAuthentication(authConfig);
        return bindings;
    }

    private async Task<IResult> SetStatusAsync(OrgDeploymentRecord record, string status, string action, CancellationToken ct)
    {
        if (record.RequiresFreshState) mounts.RequireConservationOwner();
        var saved = await registry.SaveAsync(record with { Status = status }, action, ct);
        await mounts.EnsureOrgUpToDateAsync(record.OrgId, ct);
        return Results.Json(new { ok = true, saved.OrgId, saved.Generation, saved.Status });
    }

    private async Task<IResult> DeleteAsync(HttpContext ctx, OrgDeploymentRecord record)
    {
        if (ctx.Request.Query.TryGetValue("expectedRevision", out var expected) &&
            (expected.Count != 1 || DeleteRevision(record) is not { } revision || expected[0] != revision))
            throw new DeploymentConflictException();
        return await mounts.DeleteAsync(record, ctx.RequestAborted) switch
        {
            OrgDeletion.PurgePending => Results.Json(new { ok = true, deleted = record.OrgId, inboxPurgePending = true }, statusCode: StatusCodes.Status202Accepted),
            OrgDeletion.Deleted => Results.Json(new { ok = true, deleted = record.OrgId }),
            _ => OrgMounts.Unknown(record.OrgId).ToResult()
        };
    }
}
