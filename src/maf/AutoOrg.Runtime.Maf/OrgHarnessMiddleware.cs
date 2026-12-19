using System.Globalization;
using System.Net;
using Microsoft.Extensions.AI;

using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

public sealed class OrgHarnessBudgetExceededException(string agentName, string reason) : Exception($"Harness ceiling exceeded on '{agentName}': {reason}")
{
    public string AgentName { get; } = agentName;
    public string Reason { get; } = reason;
}

/// <summary>
/// Hard runtime middleware wrapping any Microsoft.Extensions.AI `IChatClient` (both ChatCompletions and Responses).
/// Enforces `max_turns` and `max_tokens` OUTSIDE the LLM so TLA+'s deterministic escalation liveness holds
/// even if a model spins in an infinite tool-call loop, and retries transient HTTP 429/503 rate-limit responses.
/// </summary>
public sealed class OrgHarnessEnforcingChatClient(
    IChatClient innerClient,
    string agentName,
    int maxTurns,
    int maxTotalTokens = 250_000,
    Action<int, int>? onTurnUsage = null,
    Action<int, TimeSpan, int>? onRateLimitRetry = null,
    int maxRateLimitRetries = 3,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null) : DelegatingChatClient(innerClient)
{
    private const double MaxRetryDelaySeconds = 60.0;
    private int _turnsUsed;
    private long _tokensUsed;
    private long _inputTokens;
    private long _outputTokens;

    public int TurnsUsed => _turnsUsed;
    public long TokensUsed => Interlocked.Read(ref _tokensUsed);
    public long InputTokens => Interlocked.Read(ref _inputTokens);
    public long OutputTokens => Interlocked.Read(ref _outputTokens);

    public static bool IsTerminalActionTool(string? name) =>
        !string.IsNullOrEmpty(name) &&
        (name.StartsWith("emit_", StringComparison.Ordinal) || name.StartsWith("escalate_", StringComparison.Ordinal));

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int turn = Interlocked.Increment(ref _turnsUsed);
        if (turn > maxTurns)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard max_turns={maxTurns}");

        long usedBefore = Interlocked.Read(ref _tokensUsed);
        if (usedBefore >= maxTotalTokens)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard token budget={maxTotalTokens}");

        IEnumerable<ChatMessage> effectiveMessages = messages;
        ChatOptions? effectiveOptions = options;

        bool isFinalTurn = maxTurns >= 2 && turn == maxTurns;
        bool isWrapUpWarning = !isFinalTurn &&
            ((maxTurns >= 3 && turn == maxTurns - 1) ||
             (maxTotalTokens > 0 && usedBefore >= (long)(maxTotalTokens * 0.80)));

        if (isFinalTurn)
        {
            effectiveMessages = PrependOrMergeSystemNotice(
                messages,
                "[AutoOrg Harness] Final turn reached. Stop calling exploratory tools and emit your required output message now.");

            if (options?.Tools is { Count: > 0 } tools && tools.Any(t => IsTerminalActionTool(t.Name)))
            {
                effectiveOptions = options.Clone();
                effectiveOptions.Tools = tools.Where(t => IsTerminalActionTool(t.Name)).ToList();
            }
        }
        else if (isWrapUpWarning)
        {
            effectiveMessages = PrependOrMergeSystemNotice(
                messages,
                $"[AutoOrg Harness] Budget notice: {maxTurns - turn} turn(s) remaining ({usedBefore}/{maxTotalTokens} tokens used). Wrap up exploration and emit your output message soon.");
        }

        ChatResponse response;
        int attempt = 0;
        while (true)
        {
            try
            {
                response = await base.GetResponseAsync(effectiveMessages, effectiveOptions, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (attempt < maxRateLimitRetries && TryGetTransientStatus(ex, out int statusCode, out TimeSpan? retryAfter))
            {
                attempt++;
                var delay = ComputeRetryDelay(retryAfter, attempt);
                onRateLimitRetry?.Invoke(statusCode, delay, attempt);
                await (delayAsync ?? Task.Delay)(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        long inDelta = response.Usage?.InputTokenCount ?? 0;
        long outDelta = response.Usage?.OutputTokenCount ?? 0;
        if (inDelta > 0) Interlocked.Add(ref _inputTokens, inDelta);
        if (outDelta > 0) Interlocked.Add(ref _outputTokens, outDelta);
        if (inDelta > 0 || outDelta > 0) onTurnUsage?.Invoke((int)inDelta, (int)outDelta);
        long delta = inDelta + outDelta;
        if (Interlocked.Add(ref _tokensUsed, delta) > maxTotalTokens)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard token budget={maxTotalTokens} (used={_tokensUsed})");

        return response;
    }

    internal static bool TryGetTransientStatus(Exception ex, out int statusCode, out TimeSpan? retryAfter)
    {
        retryAfter = null;
        if (ex is HttpRequestException hre && hre.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            statusCode = (int)hre.StatusCode.Value;
            return true;
        }

        var statusProp = ex.GetType().GetProperty("Status");
        if (statusProp?.PropertyType == typeof(int) && statusProp.GetValue(ex) is int code && (code == 429 || code == 503))
        {
            statusCode = code;
            retryAfter = TryExtractRetryAfterFromClientResult(ex);
            return true;
        }

        if (ex.InnerException is not null)
            return TryGetTransientStatus(ex.InnerException, out statusCode, out retryAfter);

        statusCode = 0;
        return false;
    }

    private static TimeSpan? TryExtractRetryAfterFromClientResult(Exception ex)
    {
        try
        {
            var raw = ex.GetType().GetMethod("GetRawResponse", Type.EmptyTypes)?.Invoke(ex, null);
            var headers = raw?.GetType().GetProperty("Headers")?.GetValue(raw);
            var tryGet = headers?.GetType().GetMethod("TryGetValue", [typeof(string), typeof(string).MakeByRefType()]);
            if (tryGet is null) return null;

            object?[] msArgs = ["retry-after-ms", null];
            if (Equals(tryGet.Invoke(headers, msArgs), true) &&
                msArgs[1] is string msVal &&
                double.TryParse(msVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) &&
                ms > 0)
                return TimeSpan.FromMilliseconds(ms);

            object?[] secArgs = ["Retry-After", null];
            if (Equals(tryGet.Invoke(headers, secArgs), true) && secArgs[1] is string secVal)
            {
                if (double.TryParse(secVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
                    return TimeSpan.FromSeconds(sec);
                if (DateTimeOffset.TryParse(secVal, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
                {
                    var delta = when - DateTimeOffset.UtcNow;
                    if (delta > TimeSpan.Zero) return delta;
                }
            }
        }
        catch
        {
            // Ignore reflection errors and fall back to exponential backoff.
        }
        return null;
    }

    private static List<ChatMessage> PrependOrMergeSystemNotice(IEnumerable<ChatMessage> messages, string notice)
    {
        var list = messages.ToList();
        if (list.Count > 0 && list[0].Role == ChatRole.System)
        {
            var existing = list[0].Text ?? "";
            list[0] = new ChatMessage(ChatRole.System, string.IsNullOrEmpty(existing) ? notice : $"{existing}\n\n{notice}");
        }
        else
        {
            list.Insert(0, new ChatMessage(ChatRole.System, notice));
        }
        return list;
    }

    private static TimeSpan ComputeRetryDelay(TimeSpan? retryAfter, int attempt)
    {
        double seconds = retryAfter is { TotalSeconds: > 0 }
            ? retryAfter.Value.TotalSeconds
            : Math.Pow(2, attempt);
        seconds = Math.Clamp(seconds, 0.5, MaxRetryDelaySeconds);
        double jitter = Random.Shared.NextDouble() * 0.5;
        return TimeSpan.FromSeconds(Math.Min(MaxRetryDelaySeconds, seconds + jitter));
    }
}
