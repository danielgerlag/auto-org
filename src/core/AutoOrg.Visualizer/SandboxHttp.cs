using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

/// <summary>
/// Shared Mission Control &amp; Server HTTP endpoints for inspecting and managing portable agent sandboxes.
/// Enforces read auth on GET endpoints, admin auth on mutating lifecycle endpoints, strict path-jailing,
/// bounded previews, zero-secret profile redaction, and XSS-safe `nosniff` file downloads.
/// </summary>
public static class SandboxHttp
{
    public const long MaxPreviewBytes = 256 * 1024;

    public static string SanitizeDownloadFileName(string? rawName)
    {
        var leaf = Path.GetFileName(rawName ?? "download");
        var sb = new System.Text.StringBuilder(leaf.Length);
        foreach (var ch in leaf)
        {
            if (ch <= 0x1F || ch == 0x7F || ch is '"' or '\\' or ';' or '/' or ':')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        var cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) ? "download" : cleaned;
    }

    private static bool IsTruthyQuery(HttpContext ctx, string key)
    {
        var v = ctx.Request.Query[key].ToString();
        return string.Equals(v, "1", StringComparison.Ordinal)
               || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IResult> HandleListAsync(AgentSandboxManager? mgr, HttpContext ctx, CancellationToken ct)
    {
        if (mgr is null)
            return Results.Json(new { enabled = false, backend = (string?)null, summary = new { total = 0, running = 0, snapshotted = 0, migrated = 0, egressDenied = 0 }, profiles = Array.Empty<object>(), sandboxes = Array.Empty<object>() });

        var agentFilter = ctx.Request.Query["agent"].ToString();
        var stateFilter = ctx.Request.Query["state"].ToString();
        var profileFilter = ctx.Request.Query["profile"].ToString();
        var q = ctx.Request.Query["q"].ToString();

        var leases = await mgr.Provider.ListLeasesAsync(string.IsNullOrWhiteSpace(agentFilter) ? null : agentFilter, ct).ConfigureAwait(false);
        var events = mgr.Provider.GetAuditEvents(limit: 500);
        int egressDenied = events.Count(e => string.Equals(e.Kind, "egress_deny", StringComparison.OrdinalIgnoreCase));

        var filtered = leases.Where(l =>
            (string.IsNullOrWhiteSpace(stateFilter) || string.Equals(l.State, stateFilter, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(profileFilter) || string.Equals(l.ProfileName, profileFilter, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(q)
                || l.AgentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || l.ThreadKey.Contains(q, StringComparison.OrdinalIgnoreCase)
                || l.SandboxId.Contains(q, StringComparison.OrdinalIgnoreCase)
                || l.ProfileName.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(l => l.LastActiveUtc ?? DateTimeOffset.MinValue)
            .ToList();

        return Results.Json(new
        {
            enabled = true,
            backend = mgr.Provider.BackendName,
            backendDescription = mgr.Provider.BackendDescription,
            summary = new
            {
                total = leases.Count,
                running = leases.Count(l => string.Equals(l.State, "running", StringComparison.OrdinalIgnoreCase)),
                snapshotted = leases.Count(l => string.Equals(l.State, "snapshotted", StringComparison.OrdinalIgnoreCase)),
                migrated = leases.Count(l => l.MigrationCount > 0),
                egressDenied
            },
            profiles = mgr.Binding.ProfileMap.Values.Select(RedactProfile).ToList(),
            sandboxes = filtered
        });
    }

    private static async Task<IResult> HandleDetailAsync(AgentSandboxManager? mgr, string agent, string threadKey, CancellationToken ct)
    {
        if (mgr is null) return Results.NotFound(new { error = "Sandboxes are not configured for this organization." });
        var lease = await mgr.LeaseStore.LoadAsync(agent, threadKey, ct).ConfigureAwait(false);
        if (lease is null) return Results.NotFound(new { error = $"Sandbox lease '{agent}/{threadKey}' not found." });
        var profile = mgr.TryGetProfile(lease.ProfileName);
        return Results.Json(new { lease, profile = profile is not null ? RedactProfile(profile) : null, recentEvents = mgr.Provider.GetAuditEvents(agent, threadKey, limit: 100) });
    }

    private static async Task<IResult> HandleFilesAsync(AgentSandboxManager? mgr, string agent, string threadKey, HttpContext ctx, CancellationToken ct)
    {
        if (mgr is null) return Results.NotFound(new { error = "Sandboxes are not configured." });
        var relPath = ctx.Request.Query["path"].ToString();
        var download = IsTruthyQuery(ctx, "download");
        var read = IsTruthyQuery(ctx, "read");
        try
        {
            if (download || read)
            {
                if (string.IsNullOrWhiteSpace(relPath))
                    return Results.BadRequest(new { error = "Query parameter 'path' is required." });
                var file = await mgr.Provider.ReadWorkspaceFileAsync(agent, threadKey, relPath, MaxPreviewBytes, ct).ConfigureAwait(false);
                if (file is null) return Results.NotFound(new { error = $"File '{relPath}' not found." });

                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                if (download)
                {
                    var safeName = SanitizeDownloadFileName(file.Value.FileName);
                    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{safeName}\"";
                    return Results.Bytes(file.Value.Bytes, "application/octet-stream");
                }
                return Results.Bytes(file.Value.Bytes, "text/plain; charset=utf-8");
            }

            var entries = await mgr.Provider.ListWorkspaceFilesAsync(agent, threadKey, string.IsNullOrWhiteSpace(relPath) ? "." : relPath, ct).ConfigureAwait(false);
            if (entries is null) return Results.NotFound(new { error = $"Workspace for '{agent}/{threadKey}' not found." });
            return Results.Json(new { path = string.IsNullOrWhiteSpace(relPath) ? "." : relPath, entries });
        }
        catch (SandboxException ex) when (ex.Code == SandboxErrorCode.PathJailViolation)
        {
            return Results.Json(new { error = ex.Message, code = "PATH_JAIL_VIOLATION" }, statusCode: 400);
        }
        catch (SandboxException ex) when (ex.Code == SandboxErrorCode.NotFound)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (SandboxException ex)
        {
            return Results.Json(new { error = ex.Message, code = ex.Code.ToString() }, statusCode: 400);
        }
    }

    private static IResult HandleEvents(AgentSandboxManager? mgr, string agent, string threadKey, HttpContext ctx)
    {
        if (mgr is null) return Results.NotFound(new { error = "Sandboxes are not configured." });
        int limit = int.TryParse(ctx.Request.Query["limit"].ToString(), out var l) ? Math.Clamp(l, 1, 500) : 200;
        return Results.Json(new { events = mgr.Provider.GetAuditEvents(agent, threadKey, limit) });
    }

    private static async Task<IResult> HandleSnapshotAsync(AgentSandboxManager? mgr, string agent, string threadKey, CancellationToken ct)
    {
        if (mgr is null) return Results.NotFound(new { error = "Sandboxes are not configured." });
        var updated = await mgr.SnapshotAsync(agent, threadKey, ct).ConfigureAwait(false);
        return updated is null ? Results.NotFound(new { error = $"Sandbox '{agent}/{threadKey}' not found." }) : Results.Json(new { ok = true, lease = updated });
    }

    private static IResult HandleRevoke(AgentSandboxManager? mgr, string agent, string threadKey)
    {
        if (mgr is null) return Results.NotFound(new { error = "Sandboxes are not configured." });
        return Results.Json(new { ok = true, revoked = mgr.Provider.RevokeActiveIdentity(agent, threadKey) });
    }

    private static async Task<IResult> HandleDestroyAsync(AgentSandboxManager? mgr, string agent, string threadKey, HttpContext ctx, CancellationToken ct)
    {
        if (mgr is null) return Results.NotFound(new { error = "Sandboxes are not configured." });
        bool purge = IsTruthyQuery(ctx, "purge");
        var destroyed = await mgr.DestroyAsync(agent, threadKey, purge, ct).ConfigureAwait(false);
        return destroyed ? Results.Json(new { ok = true, destroyed = true, purged = purge }) : Results.NotFound(new { error = $"Sandbox '{agent}/{threadKey}' not found." });
    }

    public static void Map(
        WebApplication app,
        string prefix,
        Func<AgentSandboxManager?> getManager,
        Func<HttpContext, bool>? authorizeRead,
        Func<HttpContext, bool>? authorizeAdmin)
    {
        var basePath = prefix.TrimEnd('/');

        app.MapGet($"{basePath}/sandboxes", (HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Task.FromResult(Unauthorized()) : HandleListAsync(getManager(), ctx, ct));

        // Query-parameterized lease routes (supports composite threadKeys containing '/' or '\\' safely behind any proxy)
        app.MapGet($"{basePath}/sandboxes/lease", (HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Task.FromResult(Unauthorized()) : HandleDetailAsync(getManager(), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ct));
        app.MapGet($"{basePath}/sandboxes/lease/files", (HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Task.FromResult(Unauthorized()) : HandleFilesAsync(getManager(), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ctx, ct));
        app.MapGet($"{basePath}/sandboxes/lease/events", (HttpContext ctx) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : HandleEvents(getManager(), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ctx));
        app.MapPost($"{basePath}/sandboxes/lease/snapshot", (HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Task.FromResult(Unauthorized()) : HandleSnapshotAsync(getManager(), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ct));
        app.MapPost($"{basePath}/sandboxes/lease/revoke-identity", (HttpContext ctx) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : HandleRevoke(getManager(), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString()));
        app.MapDelete($"{basePath}/sandboxes/lease", (HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Task.FromResult(Unauthorized()) : HandleDestroyAsync(getManager(), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ctx, ct));

        // RESTful path-segment routes
        app.MapGet($"{basePath}/sandboxes/{{agent}}/{{threadKey}}", (string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Task.FromResult(Unauthorized()) : HandleDetailAsync(getManager(), agent, threadKey, ct));
        app.MapGet($"{basePath}/sandboxes/{{agent}}/{{threadKey}}/files", (string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Task.FromResult(Unauthorized()) : HandleFilesAsync(getManager(), agent, threadKey, ctx, ct));
        app.MapGet($"{basePath}/sandboxes/{{agent}}/{{threadKey}}/events", (string agent, string threadKey, HttpContext ctx) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : HandleEvents(getManager(), agent, threadKey, ctx));
        app.MapPost($"{basePath}/sandboxes/{{agent}}/{{threadKey}}/snapshot", (string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Task.FromResult(Unauthorized()) : HandleSnapshotAsync(getManager(), agent, threadKey, ct));
        app.MapPost($"{basePath}/sandboxes/{{agent}}/{{threadKey}}/revoke-identity", (string agent, string threadKey, HttpContext ctx) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : HandleRevoke(getManager(), agent, threadKey));
        app.MapDelete($"{basePath}/sandboxes/{{agent}}/{{threadKey}}", (string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Task.FromResult(Unauthorized()) : HandleDestroyAsync(getManager(), agent, threadKey, ctx, ct));
    }

    public static void MapPerOrg(
        WebApplication app,
        Func<string, CancellationToken, Task<AgentSandboxManager?>> resolveManager,
        Func<HttpContext, bool>? authorizeRead,
        Func<HttpContext, bool>? authorizeAdmin)
    {
        app.MapGet("/v1/orgs/{orgId}/sandboxes", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : await HandleListAsync(await resolveManager(orgId, ct).ConfigureAwait(false), ctx, ct).ConfigureAwait(false));

        // Query-parameterized lease routes
        app.MapGet("/v1/orgs/{orgId}/sandboxes/lease", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : await HandleDetailAsync(await resolveManager(orgId, ct).ConfigureAwait(false), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ct).ConfigureAwait(false));
        app.MapGet("/v1/orgs/{orgId}/sandboxes/lease/files", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : await HandleFilesAsync(await resolveManager(orgId, ct).ConfigureAwait(false), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ctx, ct).ConfigureAwait(false));
        app.MapGet("/v1/orgs/{orgId}/sandboxes/lease/events", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : HandleEvents(await resolveManager(orgId, ct).ConfigureAwait(false), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ctx));
        app.MapPost("/v1/orgs/{orgId}/sandboxes/lease/snapshot", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : await HandleSnapshotAsync(await resolveManager(orgId, ct).ConfigureAwait(false), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ct).ConfigureAwait(false));
        app.MapPost("/v1/orgs/{orgId}/sandboxes/lease/revoke-identity", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : HandleRevoke(await resolveManager(orgId, ct).ConfigureAwait(false), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString()));
        app.MapDelete("/v1/orgs/{orgId}/sandboxes/lease", async (string orgId, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : await HandleDestroyAsync(await resolveManager(orgId, ct).ConfigureAwait(false), ctx.Request.Query["agent"].ToString(), ctx.Request.Query["thread"].ToString(), ctx, ct).ConfigureAwait(false));

        // RESTful path-segment routes
        app.MapGet("/v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}", async (string orgId, string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : await HandleDetailAsync(await resolveManager(orgId, ct).ConfigureAwait(false), agent, threadKey, ct).ConfigureAwait(false));
        app.MapGet("/v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/files", async (string orgId, string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : await HandleFilesAsync(await resolveManager(orgId, ct).ConfigureAwait(false), agent, threadKey, ctx, ct).ConfigureAwait(false));
        app.MapGet("/v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/events", async (string orgId, string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeRead is not null && !authorizeRead(ctx) ? Unauthorized() : HandleEvents(await resolveManager(orgId, ct).ConfigureAwait(false), agent, threadKey, ctx));
        app.MapPost("/v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/snapshot", async (string orgId, string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : await HandleSnapshotAsync(await resolveManager(orgId, ct).ConfigureAwait(false), agent, threadKey, ct).ConfigureAwait(false));
        app.MapPost("/v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}/revoke-identity", async (string orgId, string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : HandleRevoke(await resolveManager(orgId, ct).ConfigureAwait(false), agent, threadKey));
        app.MapDelete("/v1/orgs/{orgId}/sandboxes/{agent}/{threadKey}", async (string orgId, string agent, string threadKey, HttpContext ctx, CancellationToken ct) =>
            authorizeAdmin is not null && !authorizeAdmin(ctx) ? Unauthorized() : await HandleDestroyAsync(await resolveManager(orgId, ct).ConfigureAwait(false), agent, threadKey, ctx, ct).ConfigureAwait(false));
    }

    public static object RedactProfile(SandboxProfileEntry p) => new
    {
        name = p.Name,
        image = p.Image,
        devcontainer = p.DevcontainerPath,
        hasSetupScript = !string.IsNullOrWhiteSpace(p.SetupScript),
        workdir = p.Workdir,
        persistUserToolchains = p.PersistUserToolchains,
        cpu = p.Cpu,
        memoryMb = p.MemoryMb,
        diskMb = p.DiskMb,
        egress = p.Egress,
        allowedHosts = p.AllowedHosts ?? Array.Empty<string>(),
        envKeys = p.Env?.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray() ?? Array.Empty<string>(),
        seedFiles = (p.SeedFiles ?? Array.Empty<SandboxSeedFileEntry>()).Select(s => new
        {
            src = s.SourcePath ?? s.FileStoreScope,
            dest = s.DestinationPath,
            readOnly = s.ReadOnly
        }).ToArray(),
        // NEVER expose secret values — only rule names, hosts, and header names!
        credentialRules = (p.Credentials ?? Array.Empty<SandboxCredentialRuleEntry>()).Select(c => new
        {
            name = c.Name,
            hosts = c.Hosts,
            header = c.Header,
            scheme = c.Scheme,
            secretSource = !string.IsNullOrWhiteSpace(c.SecretEnv) ? $"env:{c.SecretEnv}" : "configured"
        }).ToArray(),
        cloudIdentity = p.CloudIdentity is null ? null : new
        {
            awsRoleArn = p.CloudIdentity.AwsRoleArn,
            azureManagedIdentityClientId = p.CloudIdentity.AzureManagedIdentityClientId,
            gcpServiceAccount = p.CloudIdentity.GcpServiceAccount,
            tokenTtlSeconds = p.CloudIdentity.TokenTtlSeconds
        }
    };

    private static IResult Unauthorized() => Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
}
