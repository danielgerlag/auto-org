using System.Runtime.CompilerServices;
using AutoOrg.Runtime;
using Azure;

namespace AutoOrg.Persistence.AzureStorage;

internal static class AzureStorageFailures
{
    private static bool IsTemporary(Exception error) => error is RequestFailedException { Status: 408 or 429 or >= 500 };

    // A host can construct the stores without calling Register, so this can't be left to it.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Recognize() => DeliveryFailures.RecognizeTemporary(IsTemporary);
}
