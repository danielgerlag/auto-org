using AutoOrg.Runtime;
using Microsoft.Extensions.Logging;

namespace AutoOrg.Server;

internal static class FileStoreStartup
{
    public static async Task CheckAsync(IFileStore store, ILogger logger, CancellationToken ct, string? orgId = null)
    {
        if (store is not IFileStoreStartupCheck check) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await check.CheckAvailabilityAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (FileStoreException ex) when (ex.Kind == FileStoreErrorKind.Unavailable)
        {
            logger.LogWarning("File store {Backend} is unavailable{Scope}: {Error}", store.BackendDescription,
                orgId is null ? "" : $" for org '{orgId}'", ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("File store {Backend} startup check timed out{Scope}", store.BackendDescription,
                orgId is null ? "" : $" for org '{orgId}'");
        }
    }
}
