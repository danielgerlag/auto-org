using System.Data.Common;
using System.Net;
using System.Net.Sockets;

namespace AutoOrg.Runtime.Maf;

/// <summary>Classifies and describes model call failures.</summary>
internal static class ModelErrors
{
    public static string DescribeAgentFailure(string agentName, string deployment, string corrId, string msgType, Exception ex)
    {
        var (code, statusCode) = Describe(ex);
        var statusSuffix = statusCode is int sc ? $" (HTTP {sc})" : "";
        var inner = ex.InnerException;
        var detail = inner is null
            ? OneLine(ex.Message)
            : $"{OneLine(ex.Message)} | {inner.GetType().Name}: {OneLine(inner.Message)}";
        return $"[autoorg.agent] agent '{agentName}' ({deployment}) failed on {msgType} [corr={corrId}]: {code}{statusSuffix}: {detail}";
    }

    private static (string Code, int? StatusCode) Describe(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is ITransientModelError tme)
                return (tme.ErrorCode, tme.StatusCode);
            if (cur is HttpRequestException hre && hre.StatusCode is { } sc)
                return (hre.GetType().Name, (int)sc);
        }
        return (ex.GetType().Name, null);
    }

    public static bool IsTransient(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is ITransientModelError tme)
                return tme.IsTransient;
            if (cur is HttpRequestException hre)
            {
                if (hre.StatusCode is null
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout)
                    return true;
            }
            if (cur is TimeoutException or OperationCanceledException or SocketException or IOException)
                return true;
            if (cur is DbException { IsTransient: true })
                return true;
        }
        return false;
    }

    private static string OneLine(string? text)
        => (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

    public static string Summarize(Exception ex)
    {
        var msg = OneLine(ex.Message);
        return string.IsNullOrEmpty(msg) ? ex.GetType().Name : $"{ex.GetType().Name}: {msg}";
    }
}
