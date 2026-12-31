using System.Runtime.CompilerServices;
using AutoOrg.Runtime;
using Microsoft.Azure.Cosmos;

namespace AutoOrg.Persistence.Cosmos;

internal static class CosmosFailures
{
    /// <summary>410 and 449 are Cosmos's own: a partition moved, or a write met another one.</summary>
    private static bool IsTemporary(Exception error) => error is CosmosException { StatusCode: var status } && (int)status is 408 or 410 or 429 or 449 or >= 500;

    // A host can construct the stores without calling Register, so this can't be left to it.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Recognize() => DeliveryFailures.RecognizeTemporary(IsTemporary);
}
