using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace AutoOrg.Server;

public readonly record struct AdvertisedAddress(string Address, string Source);

/// <summary>
/// Picks the address this process advertises to rendezvous peers and Orleans.
/// Order: explicit <c>--pod-ip</c>, then <c>POD_IP</c>, then the ECS task metadata
/// endpoint (<c>ECS_CONTAINER_METADATA_URI_V4</c>), then the first routable IPv4.
/// </summary>
public static class AdvertisedAddressResolver
{
    public const string ConfigSource = "config";
    public const string PodIpSource = "POD_IP";
    public const string EcsSource = "ecs-metadata";
    public const string InterfaceSource = "interface";
    public const string LoopbackSource = "loopback";

    public static async Task<AdvertisedAddress> ResolveAsync(
        string? explicitAddress,
        string? podIp,
        string? ecsMetadataUri,
        Func<string, CancellationToken, Task<string?>>? readEcsMetadata = null,
        Func<IEnumerable<IPAddress>>? listAddresses = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(explicitAddress))
            return new AdvertisedAddress(explicitAddress.Trim(), ConfigSource);
        if (!string.IsNullOrWhiteSpace(podIp))
            return new AdvertisedAddress(podIp.Trim(), PodIpSource);

        if (!string.IsNullOrWhiteSpace(ecsMetadataUri))
        {
            try
            {
                var reader = readEcsMetadata ?? ReadEcsContainerIpv4Async;
                var ecsIp = await reader(ecsMetadataUri.Trim(), ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ecsIp))
                    return new AdvertisedAddress(ecsIp.Trim(), EcsSource);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[aorg-server] ECS metadata address lookup failed: {ex.Message}");
            }
        }

        var addresses = (listAddresses ?? ListRoutableIPv4)();
        var first = addresses.FirstOrDefault(a => a is not null && !IPAddress.IsLoopback(a));
        if (first is not null)
            return new AdvertisedAddress(first.ToString(), InterfaceSource);

        return new AdvertisedAddress("127.0.0.1", LoopbackSource);
    }

    public static string? TryReadEcsIpv4(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Networks", out var networks) || networks.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var network in networks.EnumerateArray())
        {
            if (!network.TryGetProperty("IPv4Addresses", out var ips) || ips.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var ip in ips.EnumerateArray())
            {
                var text = ip.GetString();
                if (!string.IsNullOrWhiteSpace(text)
                    && IPAddress.TryParse(text, out var parsed)
                    && !IPAddress.IsLoopback(parsed))
                    return parsed.ToString();
            }
        }
        return null;
    }

    public static IEnumerable<IPAddress> ListRoutableIPv4()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var addr = unicast.Address;
                if (addr.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(addr) || IsLinkLocal(addr)) continue;
                yield return addr;
            }
        }
    }

    private static async Task<string?> ReadEcsContainerIpv4Async(string metadataUri, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var resp = await http.GetAsync(metadataUri, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return TryReadEcsIpv4(json);
    }

    private static bool IsLinkLocal(IPAddress addr)
    {
        var bytes = addr.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }
}
