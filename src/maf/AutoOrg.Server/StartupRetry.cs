using AutoOrg.Plugin.Abstractions;
using System.Diagnostics;
using System.Net.Sockets;

namespace AutoOrg.Server;

/// <summary>
/// Retries server construction while a dependency such as PostgreSQL is not reachable yet,
/// with exponential backoff (1s, 2s, 4s, ... capped at 15s) inside a fixed budget.
/// Authentication, configuration, and spec errors are not retried.
/// </summary>
public static class StartupRetry
{
    public const int DefaultBudgetSeconds = 120;

    public static TimeSpan BudgetFromEnvironment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return TimeSpan.FromSeconds(DefaultBudgetSeconds);
        if (!int.TryParse(raw, out var seconds) || seconds < 0)
            throw new ArgumentException($"AORG_STARTUP_RETRY_SEC must be a non-negative integer, got '{raw}'.");
        return TimeSpan.FromSeconds(seconds);
    }

    public static Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> build,
        TimeSpan budget,
        TextWriter log,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<TimeSpan>? elapsed = null,
        CancellationToken ct = default)
        => RunWithPluginsAsync(build, budget, log, () => null, delay, elapsed, ct);

    internal static async Task<T> RunWithPluginsAsync<T>(
        Func<CancellationToken, Task<T>> build,
        TimeSpan budget,
        TextWriter log,
        Func<ServerProviders?> plugins,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<TimeSpan>? elapsed = null,
        CancellationToken ct = default,
        Func<ValueTask>? beforeRetry = null)
    {
        delay ??= Task.Delay;
        var clock = Stopwatch.StartNew();
        elapsed ??= () => clock.Elapsed;
        var wait = TimeSpan.FromSeconds(1);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await build(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (StoreErrorHttp.IsTransientStoreError(ex, out _, plugins()) && elapsed() + wait <= budget)
            {
                if (beforeRetry is not null) await beforeRetry().ConfigureAwait(false);
                log.WriteLine($"[aorg-server] startup attempt {attempt} failed: {Innermost(ex).Message} Retrying in {wait.TotalSeconds:0}s.");
                await delay(wait, ct).ConfigureAwait(false);
                wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 15));
            }
        }
    }

    public static bool IsTransient(Exception ex)
        => StoreErrorHttp.IsTransientStoreError(ex, out _);

    private static Exception Innermost(Exception ex)
    {
        var e = ex;
        while (e.InnerException is not null) e = e.InnerException;
        return e;
    }
}
