using System.Collections.Immutable;
using System.Data.Common;
using System.Net.Sockets;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>What a failed delivery says about trying again.</summary>
public enum DeliveryFailureKind
{
    /// <summary>The cause may pass by itself, so the delivery is repeated for the whole <see cref="OutboxRetryPolicy.Window"/>.</summary>
    Temporary,
    /// <summary>Unknown, or too costly to repeat for long. At most <see cref="OutboxRetryPolicy.MaxAttempts"/> of these.</summary>
    Limited,
    /// <summary>A retry can't succeed.</summary>
    Permanent
}

/// <summary>When a failed outbox delivery is tried again, and when it needs a person. From `[delivery] failure_*`.</summary>
public sealed record OutboxRetryPolicy
{
    private const int FirstWarning = 5;
    private const int WarningInterval = 12;

    /// <summary>The wait after the first failure. It doubles after each further one.</summary>
    public TimeSpan BackoffMin { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromMinutes(5);
    public bool Jitter { get; init; } = true;

    /// <summary>
    /// How long after its first failure a delivery may be repeated. Keep it shorter than the tools remember idempotency keys:
    /// a call repeated after that can take effect twice.
    /// </summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromHours(23);

    /// <summary>How many <see cref="DeliveryFailureKind.Limited"/> failures one delivery may have.</summary>
    public int MaxAttempts { get; init; } = 8;

    public static OutboxRetryPolicy From(DeliveryBindingEntry? binding)
    {
        binding ??= DeliveryBindingEntry.Default;
        return new()
        {
            BackoffMin = TimeSpan.FromSeconds(binding.FailureBackoffMinSeconds),
            BackoffMax = TimeSpan.FromSeconds(binding.FailureBackoffMaxSeconds),
            Window = TimeSpan.FromHours(binding.FailureWindowHours),
            MaxAttempts = binding.FailureMaxAttempts
        };
    }

    /// <summary>When to try again after a failure at <paramref name="now"/>. Null when the delivery needs a person.</summary>
    /// <param name="attempts">Failed attempts so far, with this one.</param>
    /// <param name="limitedAttempts">How many of them were <see cref="DeliveryFailureKind.Limited"/>, with this one.</param>
    /// <param name="firstFailedAt">When the first of them failed. Null when this is the first.</param>
    public DateTimeOffset? NextAttempt(
        DeliveryFailureKind kind, int attempts, int limitedAttempts, DateTimeOffset? firstFailedAt, DateTimeOffset now)
    {
        if (kind == DeliveryFailureKind.Permanent || (kind == DeliveryFailureKind.Limited && limitedAttempts >= MaxAttempts)) return null;
        var seconds = Math.Min(BackoffMax.TotalSeconds, BackoffMin.TotalSeconds * Math.Pow(2, Math.Clamp(attempts - 1, 0, 40)));
        // The jitter is small, so that the waits still grow. It spreads the retries of everything that one outage stopped.
        var next = now + TimeSpan.FromSeconds(seconds * (Jitter ? 0.8 + Random.Shared.NextDouble() * 0.2 : 1));
        return next < (firstFailedAt ?? now) + Window ? next : null;
    }

    /// <summary>Whether a tool may have forgotten the idempotency key of a call that first failed then.</summary>
    public bool IsWindowOver(DateTimeOffset? firstFailedAt, DateTimeOffset now) => firstFailedAt is { } first && now >= first + Window;

    /// <summary>
    /// Whether to warn after this many failed attempts: once early, about 15 seconds in with the default waits, and then
    /// about every hour. It depends only on the count, so replicas and restarts don't repeat a warning.
    /// </summary>
    public static bool WarnsAfter(int attempts) => IsLate(attempts) && (attempts - FirstWarning) % WarningInterval == 0;

    /// <summary>Whether the first warning has been given, so that people should hear about the delay.</summary>
    public static bool IsLate(int attempts) => attempts >= FirstWarning;
}

/// <summary>A batch wasn't delivered again, because its tool may have forgotten the idempotency key.</summary>
public sealed class OutboxRetryWindowException(DateTimeOffset firstFailedAt, string? lastError) : Exception(
    $"Not sent again: it first failed at {firstFailedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}, so the receiver may have forgotten its idempotency key. "
    + $"Check whether it took effect before you requeue it. Last error: {lastError}");

/// <summary>
/// An exception with this says that the same call can succeed later, so it is repeated for the whole
/// <see cref="OutboxRetryPolicy.Window"/>. For adapters whose errors <see cref="DeliveryFailures"/> doesn't know. For an
/// exception type that isn't yours, use <see cref="DeliveryFailures.RecognizeTemporary"/>.
/// </summary>
public interface ITemporaryFailure;

public class StoreBusyException(string message, int retryAfterSeconds = 1) : Exception(message), ITemporaryFailure
{
    public int RetryAfterSeconds { get; } = Math.Max(1, retryAfterSeconds);
}

/// <summary>Sorts delivery failures by whether they can pass.</summary>
public static class DeliveryFailures
{
    private const string AgentTurnKey = "autoorg.agent_turn", NotSentKey = "autoorg.not_sent", KindKey = "autoorg.failure_kind";
    private static ImmutableArray<Func<Exception, bool>> _recognizers = [];

    /// <summary>Adds a check for the temporary failures of an SDK that this assembly doesn't reference.</summary>
    public static void RecognizeTemporary(Func<Exception, bool> isTemporary)
        => ImmutableInterlocked.Update(ref _recognizers, (all, added) => all.Add(added), isTemporary);

    /// <summary>Marks the failure of an agent's turn, which costs model tokens each time it is repeated.</summary>
    public static void MarkAgentTurn(Exception error) => error.Data[AgentTurnKey] = true;

    /// <summary>
    /// Stores the answer of <see cref="KindOf"/> in the error, for a caller in another process. Serialization keeps an
    /// exception's data, but loses for example the HTTP status.
    /// </summary>
    public static void MarkKind(Exception error, DeliveryFailureKind kind) => error.Data[KindKey] = kind.ToString();

    /// <summary>Marks a tool call that failed before its adapter was reached, so it can't have taken effect.</summary>
    public static void MarkNotSent(Exception error) => error.Data[NotSentKey] = true;

    public static bool WasNotSent(Exception error) => error.Data.Contains(NotSentKey);

    public static bool IsAgentTurn(Exception? error)
        => error is not null && (error.Data.Contains(AgentTurnKey) || IsAgentTurn(error.InnerException));

    public static DeliveryFailureKind KindOf(Exception error)
    {
        if (IsAgentTurn(error)) return DeliveryFailureKind.Limited;
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause.Data[KindKey] is string marked && Enum.TryParse<DeliveryFailureKind>(marked, out var kind)) return kind;
            if (_recognizers.Any(isTemporary => isTemporary(cause))) return DeliveryFailureKind.Temporary;
            switch (cause)
            {
                case OutboxRetryWindowException:
                    return DeliveryFailureKind.Permanent;
                case HttpRequestException { StatusCode: { } status }:
                    return KindOfStatus((int)status);
                case FileNotFoundException or DirectoryNotFoundException or PathTooLongException:
                    return DeliveryFailureKind.Limited;
                case HttpRequestException { HttpRequestError: not HttpRequestError.Unknown }:
                case ITemporaryFailure or TimeoutException or OperationCanceledException or SocketException or IOException:
                case DbException { IsTransient: true }:
                    return DeliveryFailureKind.Temporary;
            }
        }
        return DeliveryFailureKind.Limited;
    }

    /// <summary>
    /// A status that a deployment, a credential or a concurrent request can cause (a redirect, 401, 403, 404, 407, 409, 423)
    /// is <see cref="DeliveryFailureKind.Limited"/>. The other 4xx reject the request as it is written.
    /// </summary>
    public static DeliveryFailureKind KindOfStatus(int status) => status switch
    {
        408 or 425 or 429 => DeliveryFailureKind.Temporary,
        401 or 403 or 404 or 407 or 409 or 423 => DeliveryFailureKind.Limited,
        >= 400 and < 500 or 501 or 505 => DeliveryFailureKind.Permanent,
        >= 500 => DeliveryFailureKind.Temporary,
        _ => DeliveryFailureKind.Limited
    };
}
