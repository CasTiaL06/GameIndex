using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using GameIndex.Core;
using GameIndex.Core.Database;

namespace GameIndex.Services;

/// <summary>
/// Runs the moment GameIndex.dll is loaded - before Main, before WinUI starts.
///
/// Measured on a real machine: the first launch after a fresh download costs ~17 s before OnLaunched and ~8 s more for the first SQLite use, the second launch ~0.1 s. The work is
/// identical, so the time goes into the first access of files Windows has not seen yet (antivirus scan, disk). Those waits are sequential because each DLL is opened by the loader only
/// when the code first needs it. This class opens the files that are known to be needed (our own and third-party ones, i.e. the ones that are not Microsoft-signed) on several threads
/// at the same time, so the waits overlap instead of adding up, and it loads the SQLite provider + native library while WinUI is still starting.
/// It only READS files of the app folder; it changes nothing and bypasses no security feature.
/// </summary>
internal static class Prewarm
{
    private static readonly string[] Seed =
    [
        "GameIndex.Core.dll", "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.core.dll", "SQLitePCLRaw.batteries_v2.dll", "SQLitePCLRaw.provider.e_sqlite3.dll",
        "SQLitePCLRaw.lib.e_sqlite3.dll", "e_sqlite3.dll", "CommunityToolkit.Mvvm.dll", "System.Drawing.Common.dll"
    ];

    [ModuleInitializer]
    internal static void Start()
    {
        try
        {
            StartupTrace.Mark("managed code started (module initializer of GameIndex.dll)");
            AppDomain.CurrentDomain.AssemblyLoad += StartupTrace.OnAssemblyLoad;
            new Thread(Run) { IsBackground = true, Name = "GameIndex prewarm" }.Start();
        }
        catch { /* an optimization must never stop the app from starting */ }
    }

    /// <summary>Where the previous launch recorded which loaded files were unsigned (portable folder first, then the fallback location).</summary>
    internal static string[] ListFiles(string baseDir) =>
    [
        Path.Combine(GameIndex.Core.AppPaths.ResolveRoot(baseDir), "Data", "Cache", "prewarm.txt"),
        Path.Combine(baseDir, "Cache", "prewarm.txt"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameIndex", "Cache", "prewarm.txt")
    ];

    private static void Run()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var names = new List<string>(Seed);
            foreach (var list in ListFiles(dir))
                if (File.Exists(list)) { names.AddRange(File.ReadAllLines(list)); break; }
            var queue = new ConcurrentQueue<string>();
            foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var f = Path.Combine(dir, n);
                if (File.Exists(f)) queue.Enqueue(f);
                else { f = Path.Combine(dir, "runtimes", "win-x64", "native", n); if (File.Exists(f)) queue.Enqueue(f); }
            }
            var total = queue.Count;
            var workers = new Thread[Math.Clamp(Environment.ProcessorCount / 2, 2, 6)];
            for (var i = 0; i < workers.Length; i++)
            {
                workers[i] = new Thread(() => { while (queue.TryDequeue(out var f)) Touch(f); }) { IsBackground = true, Name = "GameIndex prewarm io" };
                workers[i].Start();
            }
            Database_WarmUp();
            foreach (var w in workers) w.Join();
            StartupTrace.Mark($"prewarm finished: {total} files read in parallel");
        }
        catch { }
    }

    private static void Database_WarmUp()
    {
        try { StartupTrace.Measure("prewarm: SQLite provider + native library loaded", Db.WarmUp); }
        catch { }
    }

    /// <summary>Opens the file and reads it (up to 24 MB) so it is scanned and cached before the loader needs it.</summary>
    private static void Touch(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            var buffer = new byte[1 << 16];
            long remaining = 24L << 20;
            int n;
            while (remaining > 0 && (n = fs.Read(buffer, 0, buffer.Length)) > 0) remaining -= n;
        }
        catch { }
    }
}
