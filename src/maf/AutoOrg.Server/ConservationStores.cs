using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

/// <summary>A deployment with conservation claims can't reach the store it was admitted with. Answered with a retryable 503.</summary>
internal sealed class ConservationUnavailable(
    string message = "The conservation actor store no longer matches this deployment.", Exception? inner = null)
    : Exception(message, inner);

/// <summary>Names the actor store behind a binding, so that a deployment with conservation claims never runs on another one.</summary>
internal static class ConservationStores
{
    private static string DirectoryStoreId(string directory, bool initialize)
    {
        var marker = Path.Combine(directory, ".autoorg-conservation-id");
        if (initialize && !File.Exists(marker))
        {
            Directory.CreateDirectory(directory);
            var temporary = $"{marker}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
                try { File.Move(temporary, marker); }
                catch (IOException) when (File.Exists(marker)) { /* Another deployment published the ID first. */ }
            }
            finally { File.Delete(temporary); }
        }
        if (!File.Exists(marker) || !Guid.TryParseExact(AtomicFileIO.ReadAllText(marker), "N", out var id))
            throw new ConservationUnavailable();
        return id.ToString("N");
    }

    public static string ActorDirectory(ActorStoreBindingEntry? binding, string? baseDirectory)
        => Path.GetFullPath(string.IsNullOrWhiteSpace(binding?.Path) ? "data/actors" : binding.Path,
            baseDirectory ?? Directory.GetCurrentDirectory());

    internal static string ConservationStoreId(ActorStoreBindingEntry? binding, string? bindingsToml, string? baseDirectory,
        bool initialize = false, RuntimeProviders? plugins = null)
    {
        var backend = binding?.Backend.ToLowerInvariant() ?? "in_memory";
        var storage = StorageSelection.ForActors(binding, plugins);
        if (storage.Features().DistributedTurns)
        {
            var identity = storage!.ActorStoreId(binding!.Options);
            if (string.IsNullOrWhiteSpace(identity))
                throw new InvalidOperationException($"Storage '{backend}' returned an empty actor store identity.");
            return identity;
        }

        // Every single-writer backend caches state. Even a bindings-only remount can race a final turn.
        if (backend == "in_memory") return ActorStateCodec.Digest(backend, bindingsToml ?? "");
        if (backend == "json_dir")
        {
            var directory = ActorDirectory(binding, baseDirectory);
            return ActorStateCodec.Digest(backend, directory, DirectoryStoreId(directory, initialize), bindingsToml ?? "");
        }
        var settings = binding?.Options?.OrderBy(p => p.Key, StringComparer.Ordinal)
            .SelectMany(p => new[] { p.Key, p.Value }) ?? [];
        return ActorStateCodec.Digest([backend, binding?.Path ?? "", bindingsToml ?? "", .. settings]);
    }
}
