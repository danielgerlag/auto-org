using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AutoOrg.Core;

internal static class RemoteCacheFileSystem
{
    private const int LinuxOpenDirectory = 0x10000;
    private const int LinuxOpenNoFollow = 0x20000;
    private const int LinuxOpenCloseOnExec = 0x80000;
    private const int LinuxOpenNonBlocking = 0x800;
    private const int MacOpenDirectory = 0x100000;
    private const int MacOpenNoFollow = 0x100;
    private const int MacOpenCloseOnExec = 0x1000000;
    private const int MacOpenNonBlocking = 0x4;
    private const int OpenReadOnly = 0;
    private const int OpenWriteOnly = 1;
    private const int LinuxOpenCreate = 0x40;
    private const int LinuxOpenExclusive = 0x80;
    private const int MacOpenCreate = 0x200;
    private const int MacOpenExclusive = 0x800;
    private const int UnixFileMode = 0x180;
    private const uint WindowsGenericRead = 0x80000000;
    private const uint WindowsGenericWrite = 0x40000000;
    private const uint WindowsFileReadAttributes = 0x80;
    private const uint WindowsShareRead = 1;
    private const uint WindowsShareWrite = 2;
    private const uint WindowsOpenExisting = 3;
    private const uint WindowsCreateNew = 1;
    private const uint WindowsFileAttributeNormal = 0x80;
    private const uint WindowsFileFlagBackupSemantics = 0x02000000;
    private const uint WindowsFileFlagOpenReparsePoint = 0x00200000;
    private const uint WindowsFileAttributeDirectory = 0x10;
    private const uint WindowsFileAttributeReparsePoint = 0x400;

    public static string ReadAllText(string rootDirectory, string digest)
    {
        using var stream = OpenRead(rootDirectory, digest);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static async Task<string> ReadAllTextAsync(string rootDirectory, string digest, CancellationToken ct)
    {
        await using var stream = OpenRead(rootDirectory, digest);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    public static async Task WriteAllTextAsync(string rootDirectory, string digest, string content, CancellationToken ct)
    {
        var tempName = $".{digest}.{Guid.NewGuid():N}.tmp";
        var destinationName = $"{digest}.txt";
        using var directory = OpenCacheDirectory(rootDirectory, create: true);

        try
        {
            await using (var stream = OpenNewFile(directory, rootDirectory, tempName))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }

            if (OperatingSystem.IsWindows())
            {
                var tempPath = Path.Combine(rootDirectory, ".aorg", "cache", tempName);
                var destinationPath = Path.Combine(rootDirectory, ".aorg", "cache", destinationName);
                File.Move(tempPath, destinationPath, overwrite: true);
            }
            else if (RenameAt(directory.Cache, tempName, directory.Cache, destinationName) != 0)
            {
                ThrowUnixError($"Could not move remote cache file '{destinationName}'.");
            }
        }
        catch
        {
            if (OperatingSystem.IsWindows())
            {
                var tempPath = Path.Combine(rootDirectory, ".aorg", "cache", tempName);
                try { File.Delete(tempPath); } catch (FileNotFoundException) { }
            }
            else
            {
                _ = UnlinkAt(directory.Cache, tempName, 0);
            }

            throw;
        }
    }

    private static FileStream OpenRead(string rootDirectory, string digest)
    {
        ValidateDigest(digest);
        using var directory = OpenCacheDirectory(rootDirectory, create: false);
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(rootDirectory, ".aorg", "cache", $"{digest}.txt");
            var handle = CreateFileW(
                path,
                WindowsGenericRead,
                WindowsShareRead | WindowsShareWrite,
                IntPtr.Zero,
                WindowsOpenExisting,
                WindowsFileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
                ThrowWindowsError($"Could not open remote cache file '{digest}.txt'.");
            try
            {
                var attributes = GetWindowsFileAttributes(handle);
                if ((attributes & (WindowsFileAttributeDirectory | WindowsFileAttributeReparsePoint)) != 0)
                    throw new InvalidDataException("Remote cache files must not be directories or symbolic links.");
                return new FileStream(handle, FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        var fd = OpenAt(
            directory.Cache,
            $"{digest}.txt",
            OpenReadOnly | GetUnixNoFollowFlag() | GetUnixCloseOnExecFlag() | GetUnixNonBlockingFlag(),
            0);
        if (fd < 0)
            ThrowUnixCachePathError($"Could not open remote cache file '{digest}.txt'.");
        return new FileStream(new SafeFileHandle((IntPtr)fd, ownsHandle: true), FileAccess.Read);
    }

    private static FileStream OpenNewFile(CacheDirectoryLease directory, string rootDirectory, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(rootDirectory, ".aorg", "cache", name);
            var handle = CreateFileW(
                path,
                WindowsGenericWrite,
                WindowsShareRead,
                IntPtr.Zero,
                WindowsCreateNew,
                WindowsFileAttributeNormal | WindowsFileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
                ThrowWindowsError($"Could not create temporary remote cache file '{name}'.");
            return new FileStream(handle, FileAccess.Write);
        }

        var fd = OpenAt(
            directory.Cache,
            name,
            OpenWriteOnly | GetUnixCreateFlag() | GetUnixExclusiveFlag() | GetUnixNoFollowFlag() | GetUnixCloseOnExecFlag(),
            UnixFileMode);
        if (fd < 0)
            ThrowUnixCachePathError($"Could not create temporary remote cache file '{name}'.");
        return new FileStream(new SafeFileHandle((IntPtr)fd, ownsHandle: true), FileAccess.Write);
    }

    private static CacheDirectoryLease OpenCacheDirectory(string rootDirectory, bool create)
    {
        if (OperatingSystem.IsWindows())
            return OpenWindowsCacheDirectory(rootDirectory, create);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return OpenUnixCacheDirectory(rootDirectory, create);
        throw new PlatformNotSupportedException("Secure remote cache access is supported only on Windows, Linux, and macOS.");
    }

    private static CacheDirectoryLease OpenUnixCacheDirectory(string rootDirectory, bool create)
    {
        var root = Open(Path.GetFullPath(rootDirectory), OpenReadOnly | GetUnixDirectoryFlag() | GetUnixCloseOnExecFlag());
        if (root < 0)
            ThrowUnixCachePathError("Could not open project directory for remote cache access.");

        var rootHandle = new SafeFileHandle((IntPtr)root, ownsHandle: true);
        SafeFileHandle? aorgHandle = null;
        try
        {
            aorgHandle = OpenDirectoryAt(rootHandle, ".aorg", create);
            var cacheHandle = OpenDirectoryAt(aorgHandle, "cache", create);
            return new CacheDirectoryLease(rootHandle, aorgHandle, cacheHandle);
        }
        catch
        {
            aorgHandle?.Dispose();
            rootHandle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenDirectoryAt(SafeFileHandle parent, string name, bool create)
    {
        var flags = OpenReadOnly | GetUnixDirectoryFlag() | GetUnixNoFollowFlag() | GetUnixCloseOnExecFlag();
        var fd = OpenAt(parent, name, flags, 0);
        if (fd < 0 && create && Marshal.GetLastPInvokeError() == 2)
        {
            if (MkdirAt(parent, name, 0x1C0) != 0 && Marshal.GetLastPInvokeError() != 17)
                ThrowUnixCachePathError($"Could not create remote cache directory '{name}'.");
            fd = OpenAt(parent, name, flags, 0);
        }

        if (fd < 0)
            ThrowUnixCachePathError($"Remote cache directory '{name}' is missing or is a symbolic link.");
        return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    }

    private static CacheDirectoryLease OpenWindowsCacheDirectory(string rootDirectory, bool create)
    {
        var rootPath = Path.GetFullPath(rootDirectory);
        var aorgPath = Path.Combine(rootPath, ".aorg");
        var cachePath = Path.Combine(aorgPath, "cache");
        var root = OpenWindowsDirectory(rootPath, followReparse: true);
        SafeFileHandle? aorg = null;
        try
        {
            if (create)
                Directory.CreateDirectory(aorgPath);
            aorg = OpenWindowsDirectory(aorgPath, followReparse: false);

            if (create)
                Directory.CreateDirectory(cachePath);
            var cache = OpenWindowsDirectory(cachePath, followReparse: false);
            return new CacheDirectoryLease(root, aorg, cache);
        }
        catch
        {
            aorg?.Dispose();
            root.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenWindowsDirectory(string path, bool followReparse)
    {
        var handle = CreateFileW(
            path,
            WindowsFileReadAttributes,
            WindowsShareRead | WindowsShareWrite,
            IntPtr.Zero,
            WindowsOpenExisting,
            WindowsFileFlagBackupSemantics | (followReparse ? 0 : WindowsFileFlagOpenReparsePoint),
            IntPtr.Zero);
        if (handle.IsInvalid)
            ThrowWindowsError($"Could not open remote cache directory '{path}'.");
        try
        {
            var attributes = GetWindowsFileAttributes(handle);
            if ((attributes & WindowsFileAttributeDirectory) == 0
                || (attributes & WindowsFileAttributeReparsePoint) != 0)
                throw new InvalidDataException("Remote cache directories must not be symbolic links.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static uint GetWindowsFileAttributes(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
            ThrowWindowsError("Could not inspect remote cache filesystem entry.");
        return information.FileAttributes;
    }

    private static void ValidateDigest(string digest)
    {
        if (digest.Length != 64 || digest.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidDataException("Invalid SHA-256 digest in aorg.lock cache entry.");
    }

    private static int GetUnixDirectoryFlag()
        => OperatingSystem.IsMacOS() ? MacOpenDirectory : LinuxOpenDirectory;

    private static int GetUnixCreateFlag()
        => OperatingSystem.IsMacOS() ? MacOpenCreate : LinuxOpenCreate;

    private static int GetUnixExclusiveFlag()
        => OperatingSystem.IsMacOS() ? MacOpenExclusive : LinuxOpenExclusive;

    private static int GetUnixNoFollowFlag()
        => OperatingSystem.IsMacOS() ? MacOpenNoFollow : LinuxOpenNoFollow;

    private static int GetUnixNonBlockingFlag()
        => OperatingSystem.IsMacOS() ? MacOpenNonBlocking : LinuxOpenNonBlocking;

    private static int GetUnixCloseOnExecFlag()
        => OperatingSystem.IsMacOS() ? MacOpenCloseOnExec : LinuxOpenCloseOnExec;

    private static void ThrowUnixCachePathError(string message)
    {
        var error = Marshal.GetLastPInvokeError();
        if (error == 2)
            throw new FileNotFoundException(message);
        if (error == 3)
            throw new DirectoryNotFoundException(message);
        if (error is 20 or 40 or 62)
            throw new InvalidDataException(message);
        ThrowUnixError(message, error);
    }

    private static void ThrowUnixError(string message, int? error = null)
        => throw new IOException(message, new Win32Exception(error ?? Marshal.GetLastPInvokeError()));

    private static void ThrowWindowsError(string message)
    {
        var error = Marshal.GetLastPInvokeError();
        if (error == 2)
            throw new FileNotFoundException(message);
        if (error == 3)
            throw new DirectoryNotFoundException(message);
        throw new IOException(message, new Win32Exception(error));
    }

    private sealed class CacheDirectoryLease(
        SafeFileHandle root,
        SafeFileHandle aorg,
        SafeFileHandle cache) : IDisposable
    {
        public SafeFileHandle Cache { get; } = cache;

        public void Dispose()
        {
            Cache.Dispose();
            aorg.Dispose();
            root.Dispose();
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle directory, string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(SafeFileHandle directory, string path, int mode);

    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int RenameAt(SafeFileHandle oldDirectory, string oldPath, SafeFileHandle newDirectory, string newPath);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle directory, string path, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
