using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>
/// Makes sure that the user's own host is at the other end of a connection before the token goes over it. After a host stops,
/// its port can belong to a program of somebody else, and its process number to anything.
/// </summary>
internal static class HostIdentity
{
    internal const string ProofHeader = "X-Aorg-Proof";
    private const string Path = "/desktop/identity";
    private const int MaxAnswer = 8 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>Only whoever knows the token can answer. The port is part of it, so nobody can pass on what the real host says at another one.</summary>
    internal static string Proof(string token, int port, string challenge)
        => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes($"aorg host\n{port}\n{challenge}")));

    public static void Map(WebApplication app, DesktopProfile profile) => app.MapGet(Path, (string? challenge, HttpContext ctx) =>
    {
        if (challenge is not { Length: 64 } || !challenge.All(char.IsAsciiHexDigitLower)) return Results.BadRequest();
        ctx.Response.Headers[ProofHeader] = Proof(profile.AgentToken, profile.Port, challenge);
        return Results.NoContent();
    });

    /// <summary>For <see cref="SocketsHttpHandler.ConnectCallback"/>: a connection that has proved whose it is, for the token in the request it is made for.</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var token = context.InitialRequestMessage.Headers.Authorization?.Parameter ?? throw new IOException("There is no token to check the aorg host with.");
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Patience);
            await socket.ConnectAsync(IPAddress.Parse(host), port, limit.Token).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var challenge = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {Path}?challenge={challenge} HTTP/1.1\r\nHost: {host}:{port}\r\n\r\n"), limit.Token).ConfigureAwait(false);
            // The answer has no body, so it ends with its headers, and nothing may follow it.
            var (answer, length) = (new byte[MaxAnswer], 0);
            while (!answer.AsSpan(0, length).EndsWith("\r\n\r\n"u8))
            {
                var read = length == MaxAnswer ? 0 : await stream.ReadAsync(answer.AsMemory(length), limit.Token).ConfigureAwait(false);
                if (read == 0) throw NotOurs(port);
                length += read;
            }
            var lines = Encoding.ASCII.GetString(answer, 0, length).Split("\r\n");
            var proof = lines.FirstOrDefault(l => l.StartsWith(ProofHeader + ":", StringComparison.OrdinalIgnoreCase))?[(ProofHeader.Length + 1)..].Trim() ?? "";
            if (!lines[0].StartsWith("HTTP/1.1 204", StringComparison.Ordinal) || !ServerSecurityPolicy.FixedTimeEquals(proof, Proof(token, port, challenge))) throw NotOurs(port);
            return stream;
        }
        catch (Exception ex)
        {
            socket.Dispose();
            throw ex is OperationCanceledException && !ct.IsCancellationRequested ? NotOurs(port) : ex;
        }
    }

    private static IOException NotOurs(int port) => new($"What answers at port {port} isn't this user's aorg host.");
}
