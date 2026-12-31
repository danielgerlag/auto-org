using System.Reflection;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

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

    // Trust the OS profile and temporary directory boundaries, but never
    // traverse a redirected or shared writable component beneath them.
    private static void EnsurePrivatePath(DirectoryInfo directory)
    {
        var parent = directory.Parent ?? throw new IOException("Use a private solver cache directory.");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (parent.Parent != null &&
            !parent.FullName.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), comparison) &&
            !parent.FullName.Equals(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), comparison) &&
            !parent.FullName.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), comparison))
            EnsurePrivatePath(parent);

        if (directory.LinkTarget != null)
            throw new IOException($"Redirected solver cache path: {directory}");
        if (OperatingSystem.IsWindows())
        {
            directory.Create();
            CheckWindowsAccess(directory.GetAccessControl(), directory.FullName);
        }
        else
        {
            Directory.CreateDirectory(directory.FullName, ReadExecute | UnixFileMode.UserWrite);
            var mode = File.GetUnixFileMode(directory.FullName);
            if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException($"Shared writable solver cache path: {directory}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckWindowsAccess(FileSystemSecurity acl, string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool Trusted(SecurityIdentifier sid) => identity.User?.Equals(sid) == true ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

        const FileSystemRights modify = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner))
            throw new IOException($"Unexpected owner for solver cache path: {path}");
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & modify) != 0 &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 && !Trusted((SecurityIdentifier)rule.IdentityReference))
                throw new IOException($"Shared writable solver cache path: {path}");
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
        EnsurePrivatePath(new DirectoryInfo(dir));

        bool Valid(string file)
        {
            if (!File.Exists(file) || new FileInfo(file).LinkTarget != null) return false;
            if (OperatingSystem.IsWindows()) CheckWindowsAccess(new FileInfo(file).GetAccessControl(), file);
            else if (File.GetUnixFileMode(file) != ReadExecute) return false;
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
