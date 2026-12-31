using System.Reflection;
using System.Security.Cryptography;

namespace AutoOrg.Verify.Induction;

internal static class BundledZ3
{
    private const UnixFileMode ReadExecute = UnixFileMode.UserRead | UnixFileMode.UserExecute;

    internal static Stream? Open() =>
        Assembly.GetEntryAssembly()?.GetManifestResourceStream("AutoOrg.Bundled.Z3");

    internal static string CacheRoot()
    {
        var cache = Environment.GetEnvironmentVariable("AORG_SOLVER_CACHE");
        if (!string.IsNullOrWhiteSpace(cache))
        {
            if (!Path.IsPathFullyQualified(cache))
                throw new IOException("AORG_SOLVER_CACHE must be an absolute, private directory.");
            return cache;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Join(home, "Library", "Caches")
            : Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { } xdg && Path.IsPathFullyQualified(xdg)
                ? xdg : Path.Join(home, ".cache");
        if (!Path.IsPathFullyQualified(root))
            throw new IOException("No user cache directory available. Set AORG_SOLVER_CACHE.");
        return Path.Combine(root, "AutoOrg", "solvers");
    }

    // The resource contains the final, possibly signed bytes. Changes to either
    // the solver or its signature get their own directory, even during upgrades.
    internal static SmtSolverInfo Extract(Stream resource, string root)
    {
        var digest = SHA256.HashData(resource);
        var hash = Convert.ToHexStringLower(digest);
        var dir = Path.Combine(root, hash);
        var path = Path.Combine(dir, OperatingSystem.IsWindows() ? "z3.exe" : "z3");
        var info = new SmtSolverInfo("z3", path, $"bundled Z3 4.15.4 ({hash[..12]})");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(dir);
        else
            Directory.CreateDirectory(dir, ReadExecute | UnixFileMode.UserWrite);

        if (new DirectoryInfo(dir).LinkTarget != null ||
            (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(dir) &
                (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0))
            throw new IOException($"Unsafe solver cache directory: {dir}");

        bool Valid(string file)
        {
            if (!File.Exists(file) || new FileInfo(file).LinkTarget != null) return false;
            if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(file) != ReadExecute) return false;
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return SHA256.HashData(stream).AsSpan().SequenceEqual(digest);
        }

        if (Valid(path)) return info;
        var temp = Path.Combine(dir, Path.GetRandomFileName());
        try
        {
            resource.Position = 0;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                resource.CopyTo(output);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, ReadExecute);
            if (!Valid(temp)) throw new IOException("Bundled Z3 checksum mismatch.");
            try { File.Move(temp, path, overwrite: true); }
            catch (IOException) when (Valid(path)) { } // Concurrent first launch on Windows.
            return info;
        }
        finally { File.Delete(temp); }
    }
}
