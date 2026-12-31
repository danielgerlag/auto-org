global using static AutoOrg.Tests.TestPorts;

using System.Net;
using System.Net.Sockets;

namespace AutoOrg.Tests;

internal static class TestPorts
{
    // Below the ephemeral range of every system, so an outgoing connection or a listener on port 0 can't take the port before
    // the test binds it. Counting up keeps tests that run in parallel apart. It stops short of the ports that tests hard-code.
    private const int First = 20_000, Count = 10_000;
    private static int _last = Random.Shared.Next(Count);

    public static int GetFreePort()
    {
        for (var attempt = 0; attempt < Count; attempt++)
        {
            var port = First + (int)((uint)Interlocked.Increment(ref _last) % Count);
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, port);
                probe.Start();
                return port;
            }
            catch (SocketException) { }
        }
        throw new InvalidOperationException($"No free port from {First} to {First + Count - 1}.");
    }
}
