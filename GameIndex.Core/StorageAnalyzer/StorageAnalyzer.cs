using System.Runtime.InteropServices;

namespace GameIndex.Core.Storage;

public static class StorageAnalyzer
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool SetThreadPriority(IntPtr thread, int priority);
    private const int ThreadModeBackgroundBegin = 0x00010000, ThreadModeBackgroundEnd = 0x00020000;

    /// <summary>Actual size of all files below a directory (installed size, not download size). Skips reparse points.</summary>
    public static long GetDirectorySize(string dir, CancellationToken ct = default)
    {
        long total = 0;
        // walking tens of thousands of files must not slow the window down: low I/O + CPU priority for this thread only
        var lowered = OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
        try
        {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opts))
        {
            ct.ThrowIfCancellationRequested();
            try { total += f.Length; } catch { }
        }
        return total;
        }
        finally { if (lowered) SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd); }
    }

    /// <summary>Installed bytes grouped by drive letter (multi-drive libraries).</summary>
    public static Dictionary<string, long> ByDrive(IEnumerable<Game> games) =>
        games.Where(g => g.SizeBytes is not null && !string.IsNullOrEmpty(g.InstallDir))
             .GroupBy(g => Path.GetPathRoot(g.InstallDir!) ?? "?", StringComparer.OrdinalIgnoreCase)
             .ToDictionary(x => x.Key, x => x.Sum(g => g.SizeBytes!.Value), StringComparer.OrdinalIgnoreCase);
}
