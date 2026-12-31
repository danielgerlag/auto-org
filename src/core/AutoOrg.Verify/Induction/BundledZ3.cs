using System.Reflection;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;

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

    // Read ownership and type without following links. Linux statx has one
    // fixed ABI on x64 and arm64. Darwin arm64 uses the 64-bit stat layout.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(16)] public uint Uid;
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, out LinuxStatx status);

    [DllImport("libc", SetLastError = true)]
    private static extern int lstat(string path, out DarwinStat status);

    private static void CheckUnixAccess(string path, bool directory)
    {
        uint owner;
        ushort mode;
        if (OperatingSystem.IsMacOS())
        {
            if (lstat(path, out var status) != 0) throw new IOException($"Cannot inspect {path}");
            (owner, mode) = (status.Uid, status.Mode);
        }
        else
        {
            const int AtFdcwd = -100, AtSymlinkNofollow = 0x100;
            const uint required = 0x1 | 0x2 | 0x8; // STATX_TYPE, STATX_MODE, STATX_UID
            if (statx(AtFdcwd, path, AtSymlinkNofollow, required, out var status) != 0 ||
                (status.Mask & required) != required) throw new IOException($"Cannot inspect {path}");
            (owner, mode) = (status.Uid, status.Mode);
        }

        const int typeMask = 0xf000, regular = 0x8000, folder = 0x4000;
        if ((mode & typeMask) != (directory ? folder : regular) || (owner != 0 && owner != geteuid()))
            throw new IOException($"Untrusted solver cache entry: {path}");
        var permissions = (UnixFileMode)mode;
        // A root-owned sticky system temp directory prevents other users from
        // replacing the current user's children. TMPDIR alone implies no trust.
        if (directory && owner == 0 && (path is "/tmp" or "/private/tmp" or "/var/tmp" or "/private/var/tmp") &&
            permissions.HasFlag(UnixFileMode.StickyBit)) return;
        if ((permissions & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new IOException($"Shared writable solver cache path: {path}");
    }

    private static void EnsurePrivatePath(DirectoryInfo directory)
    {
        var parent = directory.Parent ?? throw new IOException("Use a private solver cache directory.");
        // Stop at the OS user profile on Windows, where the parent is shared.
        if (parent.Parent != null && !(OperatingSystem.IsWindows() && parent.FullName.Equals(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)))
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
            CheckUnixAccess(directory.FullName, directory: true);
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
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & modify) == 0 ||
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;

            var trustee = (SecurityIdentifier)rule.IdentityReference;
            // OWNER RIGHTS (S-1-3-4) refers to the object's owner, already checked
            // above. Python's private temporary directories use this inheritable ACE.
            if (!Trusted(trustee) && !trustee.IsWellKnown(WellKnownSidType.WinCreatorOwnerRightsSid))
                throw new IOException($"Shared writable solver cache path: {path} ({trustee})");
        }
    }

    // The resource contains the final, possibly signed bytes. Changes to either
    // the solver or its signature get their own directory, even during upgrades.
    internal static SmtSolverInfo Extract(Stream resource, string root)
    {
        var digest = SHA256.HashData(resource);
        var hash = Convert.ToHexStringLower(digest);
        root = Path.GetFullPath(root);
        // macOS exposes these two system directories through root-level symlinks.
        if (OperatingSystem.IsMacOS() && (root.StartsWith("/var/", StringComparison.Ordinal) ||
            root.StartsWith("/tmp/", StringComparison.Ordinal))) root = "/private" + root;
        var dir = Path.Combine(root, hash);
        var path = Path.Combine(dir, OperatingSystem.IsWindows() ? "z3.exe" : "z3");
        var info = new SmtSolverInfo("z3", path, $"bundled Z3 4.15.4 ({hash[..12]})");
        EnsurePrivatePath(new DirectoryInfo(dir));

        bool Valid(string file)
        {
            if (!File.Exists(file) || new FileInfo(file).LinkTarget != null) return false;
            if (OperatingSystem.IsWindows()) CheckWindowsAccess(new FileInfo(file).GetAccessControl(), file);
            else
            {
                CheckUnixAccess(file, directory: false);
                if (File.GetUnixFileMode(file) != ReadExecute) return false;
            }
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
