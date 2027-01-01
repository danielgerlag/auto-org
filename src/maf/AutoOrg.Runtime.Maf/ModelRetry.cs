using System.ClientModel.Primitives;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// How the host repeats a failed model call within a turn. It always covers HTTP 429 and 503. A driver must keep its SDK
/// from retrying anything this policy covers, or the two multiply.
/// </summary>
/// <param name="AllTransient">
/// The provider's SDK doesn't retry agent turns at all, so lost connections and other server errors are repeated here too.
/// </param>
public sealed record ModelRetryPolicy(int MaxRetries = 3, bool AllTransient = false)
{
    private static readonly TimeSpan MinDelay = TimeSpan.FromSeconds(0.5), MaxDelay = TimeSpan.FromSeconds(60);

    public static ModelRetryPolicy Default { get; } = new();

    /// <summary>A controlled scheduler owns the wait and disables wall-clock jitter.</summary>
    public Func<TimeSpan, CancellationToken, Task>? WaitAsync { get; init; }

    internal bool Covers(ModelFailure failure)
        => failure.StatusCode is 429 or 503 || (AllTransient && (failure.IsTransient || failure.StatusCode is 500 or 502 or 504));

    /// <summary>What the provider asked for, or 2, 4, 8... seconds.</summary>
    internal static TimeSpan DelayBefore(int attempt, TimeSpan? retryAfter, bool jitter = true)
    {
        var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempt, 6)));
        delay = (delay < MinDelay ? MinDelay : delay) + TimeSpan.FromSeconds(jitter ? Random.Shared.NextDouble() * 0.5 : 0);
        return delay < MaxDelay ? delay : MaxDelay;
    }

    /// <summary>Reads <c>retry-after-ms</c>, then <c>Retry-After</c> in seconds or as a date.</summary>
    public static TimeSpan? ParseRetryAfter(Func<string, string?> header)
    {
        if (Number(header("retry-after-ms")) is { } ms) return TimeSpan.FromMilliseconds(ms);
        var text = header("Retry-After");
        if (Number(text) is { } seconds) return TimeSpan.FromSeconds(seconds);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            && at - DateTimeOffset.UtcNow is var wait && wait > TimeSpan.Zero ? wait : null;

        // Larger values are pointless, because no delay exceeds a minute, and could overflow a TimeSpan.
        static double? Number(string? text)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? Math.Min(value, 1e9) : null;
    }
}

/// <summary>
/// The retry policy for the <c>System.ClientModel</c> client (OpenAI and compatible) that serves agent turns. It still
/// retries lost connections and other server errors, but leaves HTTP 429 and 503 to the host.
/// </summary>
public sealed class HostRetriedClientPolicy : ClientRetryPolicy
{
    protected override bool ShouldRetry(PipelineMessage message, Exception? exception)
        => !IsLeftToHost(message) && base.ShouldRetry(message, exception);

    protected override ValueTask<bool> ShouldRetryAsync(PipelineMessage message, Exception? exception)
        => IsLeftToHost(message) ? ValueTask.FromResult(false) : base.ShouldRetryAsync(message, exception);

    private static bool IsLeftToHost(PipelineMessage message) => message.Response?.Status is 429 or 503;
}

/// <summary>Repeats model calls that fail for a reason <paramref name="policy"/> covers.</summary>
/// <param name="onRetry">Gets the cause, the delay and the number of the retry.</param>
internal sealed class RetryingChatClient(
    IChatClient inner, ModelRetryPolicy policy, TimeProvider time, Action<string, TimeSpan, int> onRetry) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = messages as IReadOnlyCollection<ChatMessage> ?? messages.ToList();
        for (var attempt = 1; ; attempt++)
        {
            ModelFailure failure;
            try
            {
                return await base.GetResponseAsync(sent, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt <= policy.MaxRetries && !cancellationToken.IsCancellationRequested
                && policy.Covers(ModelFailure.Of(ex)))
            {
                failure = ModelFailure.Of(ex);
            }
            var delay = ModelRetryPolicy.DelayBefore(attempt, failure.RetryAfter, policy.WaitAsync is null);
            onRetry(failure.StatusCode is { } status ? $"HTTP {status}" : failure.Code, delay, attempt);
            await (policy.WaitAsync?.Invoke(delay, cancellationToken) ?? Task.Delay(delay, time, cancellationToken)).ConfigureAwait(false);
        }
    }
}
