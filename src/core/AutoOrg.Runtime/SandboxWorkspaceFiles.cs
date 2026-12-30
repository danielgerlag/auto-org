using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>Host-side workspace directory operations: browsing, previews, seeding and forced deletion.</summary>
internal static class SandboxWorkspaceFiles
{
    public static void DeleteDirectoryForce(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        Directory.Delete(path, recursive: true);
    }

    public static string RelativePosixPath(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    public static IReadOnlyList<SandboxFileEntry> List(
        string workspaceDir, string relativePath, string virtualWorkdir, HashSet<string> readOnlyPaths)
    {
        var target = SandboxConventions.ResolveJailedPath(workspaceDir, relativePath, virtualWorkdir);
        if (!Directory.Exists(target))
            throw new SandboxException(SandboxErrorCode.NotFound, $"Directory '{relativePath}' not found.");

        var rootFull = Path.GetFullPath(workspaceDir);
        var entries = new List<SandboxFileEntry>();
        foreach (var fsPath in Directory.EnumerateFileSystemEntries(target).OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = RelativePosixPath(rootFull, fsPath);
            if (rel.StartsWith(".aorg-meta", StringComparison.Ordinal)) continue;
            if (Directory.Exists(fsPath))
            {
                entries.Add(new SandboxFileEntry(rel, true, 0, new DirectoryInfo(fsPath).LastWriteTimeUtc, readOnlyPaths.Contains(rel)));
            }
            else
            {
                var file = new FileInfo(fsPath);
                entries.Add(new SandboxFileEntry(rel, false, file.Length, file.LastWriteTimeUtc,
                    file.IsReadOnly || readOnlyPaths.Contains(rel)));
            }
        }
        return entries;
    }

    public static async Task<(byte[] Bytes, string FileName)?> ReadPreviewAsync(
        string workspaceDir, string relativePath, long maxBytes, CancellationToken ct)
    {
        var target = SandboxConventions.ResolveJailedPath(workspaceDir, relativePath);
        if (!File.Exists(target)) return null;
        var info = new FileInfo(target);
        if (info.Length > maxBytes)
            throw new SandboxException(SandboxErrorCode.ProviderError, $"File '{relativePath}' exceeds preview limit of {maxBytes} bytes.");
        return (await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false), info.Name);
    }

    /// <summary>
    /// Copies seed files under <paramref name="rootDir"/>, calling <paramref name="onCopied"/> with each written file.
    /// A seed whose source does not exist is an error.
    /// </summary>
    public static async Task CopySeedFilesAsync(
        SandboxProviderContext ctx,
        IEnumerable<SandboxSeedFileEntry> seeds,
        string virtualWorkdir,
        string rootDir,
        Action<string, SandboxSeedFileEntry> onCopied,
        CancellationToken ct)
    {
        var rootFull = Path.GetFullPath(rootDir);

        // An acquire that failed after seeding leaves read-only seeds behind, and the retry has to replace them.
        static void PrepareTarget(string outFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
            if (File.Exists(outFile)) new FileInfo(outFile).IsReadOnly = false;
        }

        foreach (var seed in seeds)
        {
            var dest = SandboxConventions.ResolveJailedPath(rootFull, seed.DestinationPath, virtualWorkdir);
            string PlaceFile(string fileName)
            {
                var outFile = Directory.Exists(dest) ? Path.Combine(dest, fileName) : dest;
                PrepareTarget(outFile);
                return outFile;
            }

            if (!string.IsNullOrWhiteSpace(seed.SourcePath))
            {
                var source = SandboxConventions.ResolvePath(seed.SourcePath, ctx.BaseDirectory);
                if (Directory.Exists(source))
                {
                    Directory.CreateDirectory(dest);
                    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    {
                        var outFile = SandboxConventions.ResolveJailedPath(rootFull,
                            Path.Combine(Path.GetRelativePath(rootFull, dest), Path.GetRelativePath(source, file)), virtualWorkdir);
                        PrepareTarget(outFile);
                        File.Copy(file, outFile, overwrite: true);
                        onCopied(outFile, seed);
                    }
                }
                else if (File.Exists(source))
                {
                    var outFile = PlaceFile(Path.GetFileName(source));
                    File.Copy(source, outFile, overwrite: true);
                    onCopied(outFile, seed);
                }
                else
                {
                    throw CloudSandboxHelpers.SeedSourceNotFound(seed);
                }
            }
            else if (await CloudSandboxHelpers.LoadStoredSeedAsync(ctx, seed, ct).ConfigureAwait(false) is { } stored)
            {
                var outFile = PlaceFile(stored.FileName);
                await File.WriteAllBytesAsync(outFile, stored.Bytes, ct).ConfigureAwait(false);
                onCopied(outFile, seed);
            }
        }
    }
}
