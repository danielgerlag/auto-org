using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoOrg.Tests;

/// <summary>A loopback HTTP server that records the first request and answers every request with a fixed error.</summary>
internal sealed class RequestCaptureServer : IDisposable
{
    private readonly HttpListener _listener = new();

    public RequestCaptureServer(int status, string body, IReadOnlyDictionary<string, string>? headers = null)
    {
        Url = $"http://127.0.0.1:{FreePort()}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }
                Request.TrySetResult(new CapturedRequest(ctx.Request.Url?.PathAndQuery ?? "", new NameValueCollection(ctx.Request.Headers)));
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                foreach (var (name, value) in headers ?? new Dictionary<string, string>())
                    ctx.Response.Headers[name] = value;
                var bytes = Encoding.UTF8.GetBytes(body);
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });
    }

    public string Url { get; }

    public TaskCompletionSource<CapturedRequest> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}

internal sealed record CapturedRequest(string PathAndQuery, NameValueCollection Headers);
