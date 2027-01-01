using System.Runtime.CompilerServices;
using AutoOrg.Runtime;
using StackExchange.Redis;

namespace AutoOrg.Server;

/// <summary>For grain state in Redis. Its timeouts already derive from <see cref="TimeoutException"/>.</summary>
internal static class RedisFailures
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Recognize() => DeliveryFailures.RecognizeTemporary(error => error is RedisConnectionException);
}
