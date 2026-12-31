using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AutoOrg.Cli;

/// <summary>
/// The temporary folder one deploy runs Terraform in. The plan saved there holds the keys of this run and the whole earlier
/// state in plain text, so only this user can read the folder, and the next deploy deletes what a killed one left.
/// </summary>
internal sealed partial class GcpDeployFolder : IDisposable
{
    public const string PlanFile = "aorg.tfplan";
    private const string LockFile = ".aorg-lock";
    private const string TerraformFile = ".aorg-terraform";
    private const string Starting = "starting";
    /// <summary>Terraform writes it when it can't save the state. Nothing else then says what it created.</summary>
    private const string UnsavedState = "errored.tfstate";
    /// <summary>How long a folder is left alone when nothing says whether it is in use.</summary>
    private static readonly TimeSpan Unknown = TimeSpan.FromDays(1);

    private readonly FileStream _lock;
    private readonly TextWriter _stderr;

    public string Path { get; }

    private GcpDeployFolder(string path, FileStream @lock, TextWriter stderr) => (Path, _lock, _stderr) = (path, @lock, stderr);

    [GeneratedRegex(@"^aorg-gcp-[0-9a-f]{32}\z")]
    private static partial Regex Name();

    public static GcpDeployFolder Create(TextWriter stderr)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"aorg-gcp-{Guid.NewGuid():N}");
        // Windows keeps each user's temporary folder private already.
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new GcpDeployFolder(path, Lock(path, FileMode.CreateNew), stderr);
    }

    /// <summary>The operating system releases it when the process ends, however it ends.</summary>
    private static FileStream Lock(string path, FileMode mode) => new(System.IO.Path.Combine(path, LockFile), mode, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Terraform can outlive a killed aorg, so the folder also says which process uses it.</summary>
    public static Process StartTerraform(string path, Func<Process> start)
    {
        var record = System.IO.Path.Combine(path, TerraformFile);
        File.WriteAllText(record, Starting);
        var process = start();
        try { File.WriteAllText(record, string.Create(CultureInfo.InvariantCulture, $"{process.Id} {process.StartTime.ToUniversalTime().Ticks}")); }
        catch (InvalidOperationException) { File.Delete(record); } // it has ended already
        catch (Exception ex) when (ex is IOException or Win32Exception) { } // then the folder counts as possibly in use
        return process;
    }

    /// <summary>Deletes what killed deploys left.</summary>
    public static void RemoveAbandoned(TextWriter stderr)
    {
        foreach (var path in Directory.EnumerateDirectories(System.IO.Path.GetTempPath(), "aorg-gcp-*").Where(p => Name().IsMatch(System.IO.Path.GetFileName(p))).ToList())
        {
            try
            {
                if (new DirectoryInfo(path).LinkTarget is null && IsAbandoned(path)) Remove(path, stderr);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // in use, or another user's
        }
    }

    private static bool IsAbandoned(string path)
    {
        var old = DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path) > Unknown;
        // Versions before the lock left folders too, and those can't tell whether they are in use.
        if (!File.Exists(System.IO.Path.Combine(path, LockFile))) return old;
        using var unused = Lock(path, FileMode.Open);
        var record = System.IO.Path.Combine(path, TerraformFile);
        if (!File.Exists(record)) return true;
        if (File.ReadAllText(record).Split(' ') is not [var id, var start]
            || !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
            || !long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var startedAt)) return old;
        // Another start time means the number went to another program since, but also that the clock was set. A day settles it.
        return StartOf(processId) is not { } ticks || (Math.Abs(ticks - startedAt) > TimeSpan.FromSeconds(10).Ticks && old);
    }

    /// <summary>
    /// Null when no process has this number. Not compared by name: a version manager's script becomes Terraform under the same
    /// number.
    /// </summary>
    private static long? StartOf(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
        catch (Win32Exception) { return 0; } // it exists, but isn't ours to look at
    }

    private static void Remove(string path, TextWriter stderr)
    {
        var plan = System.IO.Path.Combine(path, PlanFile);
        try
        {
            File.Delete(plan);
            if (File.Exists(System.IO.Path.Combine(path, UnsavedState)))
                stderr.WriteLine($"warning: Terraform could not save its state, which is now only in {System.IO.Path.Combine(path, UnsavedState)}. It can hold keys. Recover it with `terraform state push`, then delete the folder.");
            else Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(plan)) stderr.WriteLine($"warning: Could not delete {plan}, which can hold keys: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _lock.Dispose();
        Remove(Path, _stderr);
    }
}
