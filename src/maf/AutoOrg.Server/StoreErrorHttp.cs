using AutoOrg.Plugin.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Net.Sockets;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

/// <summary>
/// Maps transient database and store failures (PostgreSQL connection/resource exhaustion such as
/// <c>53300</c>, connection pool timeouts, and process-local pool saturation) to structured HTTP 503
/// responses with <c>Retry-After</c>, and ensures no endpoint falls through to an empty-body HTTP 500.
/// </summary>
public static class StoreErrorHttp
{
    public const string StoreUnavailableCode = "store_unavailable";
    public const string StoreUnavailableMessage = "The store is temporarily unavailable.";

    public static bool IsTransientStoreError(Exception ex, out int retryAfterSeconds)
        => IsTransientStoreError(ex, out retryAfterSeconds, null);

    internal static bool IsTransientStoreError(HttpContext context, Exception ex, out int retryAfterSeconds)
        => IsTransientStoreError(ex, out retryAfterSeconds, context.RequestServices?.GetService<ServerProviders>());

    internal static bool IsTransientStoreError(Exception ex, out int retryAfterSeconds, ServerProviders? plugins)
    {
        retryAfterSeconds = 1;
        var stack = new Stack<Exception>();
        stack.Push(ex);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            switch (current)
            {
                case StoreBusyException sat:
                    retryAfterSeconds = sat.RetryAfterSeconds;
                    return true;
                case FileStoreException { Kind: FileStoreErrorKind.Unavailable }:
                case FileInUseException:
                    return true;
                case System.Data.Common.DbException db when (plugins?.Storage.Values ?? ServerPlugins.StorageProviders).Any(p => p.IsTransient(db))
                    || (db.SqlState is null && db.IsTransient):
                case SocketException:
                case TimeoutException:
                    retryAfterSeconds = 1;
                    return true;
                case AggregateException agg:
                    foreach (var inner in agg.InnerExceptions) stack.Push(inner);
                    continue;
            }
            if (current.InnerException is not null)
                stack.Push(current.InnerException);
        }
        return false;
    }

    public static IResult UnavailableResult(
        HttpContext ctx,
        int retryAfterSeconds,
        string? correlationId = null,
        string? orgId = null,
        string? message = null)
    {
        var retry = Math.Max(1, retryAfterSeconds);
        ctx.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = false,
            ["code"] = StoreUnavailableCode,
            ["error"] = message ?? StoreUnavailableMessage
        };
        if (correlationId is not null) body["correlationId"] = correlationId;
        if (orgId is not null) body["orgId"] = orgId;
        return Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    public static void UseStructuredErrorHandling(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            try
            {
                await next().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                // Client disconnected; do not log or write a response.
            }
            catch (Exception ex) when (!ctx.Response.HasStarted)
            {
                if (IsTransientStoreError(ctx, ex, out var retryAfter))
                {
                    app.Logger.LogWarning(ex, "Transient store error handling {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    ctx.Response.Headers.RetryAfter = Math.Max(1, retryAfter).ToString(CultureInfo.InvariantCulture);
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        ok = false,
                        code = StoreUnavailableCode,
                        error = ex is FileInUseException file ? $"{file.FileName} is in use by another program. Try again." : StoreUnavailableMessage
                    }).ConfigureAwait(false);
                    return;
                }

                app.Logger.LogError(ex, "Unhandled error handling {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    ok = false,
                    code = "internal_error",
                    error = "Internal server error."
                }).ConfigureAwait(false);
            }
        });
    }
}
