using System.ClientModel;
using System.Data.Common;
using System.Net.Sockets;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Implemented by provider exceptions, so the host can tell a model failure worth retrying from one that isn't without
/// knowing the provider's SDK. Exceptions built on <see cref="ClientResultException"/> or <see cref="HttpRequestException"/>
/// don't need it, unless they hide the HTTP status.
/// </summary>
public interface ITransientModelError
{
    string ErrorCode { get; }
    int? StatusCode { get; }

    /// <summary>True when an outbox batch may run the turn again later.</summary>
    bool IsTransient => ModelFailure.IsTransientStatus(StatusCode);

    /// <summary>How long the provider asked to wait.</summary>
    TimeSpan? RetryAfter => null;
}

/// <summary>What a failed model call means. The retry in the turn, the batch retry and the error log all use this.</summary>
internal sealed record ModelFailure(string Code, int? StatusCode, bool IsTransient, TimeSpan? RetryAfter = null)
{
    public static ModelFailure Of(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case ITransientModelError model:
                    return new(model.ErrorCode, model.StatusCode, model.IsTransient, model.RetryAfter);
                case ClientResultException { Status: > 0 } result:
                    var headers = result.GetRawResponse()?.Headers;
                    return OfStatus(cause, result.Status,
                        ModelRetryPolicy.ParseRetryAfter(name => headers is not null && headers.TryGetValue(name, out var value) ? value : null));
                case HttpRequestException { StatusCode: { } status }:
                    return OfStatus(cause, (int)status, null);
                case HttpRequestException or TimeoutException or OperationCanceledException or SocketException or IOException:
                case DbException { IsTransient: true }:
                    return new(error.GetType().Name, null, IsTransient: true);
            }
        }
        return new(error.GetType().Name, null, IsTransient: false);
    }

    private static ModelFailure OfStatus(Exception cause, int status, TimeSpan? retryAfter)
        => new(cause.GetType().Name, status, IsTransientStatus(status), retryAfter);

    public static bool IsTransientStatus(int? status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    public static string Describe(string agentName, string deployment, string corrId, string msgType, Exception error)
    {
        var failure = Of(error);
        var status = failure.StatusCode is { } code ? $" (HTTP {code})" : "";
        var detail = error.InnerException is { } inner
            ? $"{OneLine(error.Message)} | {inner.GetType().Name}: {OneLine(inner.Message)}"
            : OneLine(error.Message);
        return $"[autoorg.agent] agent '{agentName}' ({deployment}) failed on {msgType} [corr={corrId}]: {failure.Code}{status}: {detail}";
    }

    public static string Summarize(Exception error)
    {
        var message = OneLine(error.Message);
        return message.Length == 0 ? error.GetType().Name : $"{error.GetType().Name}: {message}";
    }

    private static string OneLine(string? text) => (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
}
