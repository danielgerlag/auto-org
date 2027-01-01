using System.Runtime.CompilerServices;
using AutoOrg.Runtime;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using Orleans.Storage;

namespace AutoOrg.Runtime.Orleans;

internal static class OrleansFailures
{
    /// <summary>A silo stopped, started or was too busy, or another activation wrote the grain's state first.</summary>
    private static bool IsTemporary(Exception error)
        => error is OrleansMessageRejectionException or GatewayTooBusyException or ConnectionFailedException or InconsistentStateException;

#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Recognize() => DeliveryFailures.RecognizeTemporary(IsTemporary);
}
