using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GameIndex.Core;

/// <summary>
/// Startup timeline for ONE launch (one session id).
///  * Every time is "milliseconds since the process was created" on a monotonic clock: the process age is read once (GetProcessTimes), afterwards only Stopwatch is used.
///  * Marks may come from any thread; '+' is the time since the previous mark of the whole timeline, "(x ms)" is the duration of a measured block.
///  * The log block of this session is REPLACED on every flush (never appended again), so one launch is always exactly one block. The last 5 launches are kept.
///  * Writing happens on a pool thread and is coalesced; nothing here touches the disk on the UI thread.
/// </summary>
public static class StartupTrace
{
    private sealed record Entry(double Ms, int Thread, string Name);
    private sealed record Asm(double Ms, string Name, string Path);

    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = new();
    private static readonly List<Asm> Assemblies = new();
    private static readonly long T0 = Stopwatch.GetTimestamp();
    private static readonly double OffsetMs = ProcessAgeMs();
    private static readonly string Session = Guid.NewGuid().ToString("N")[..8];
    private static readonly DateTime StartedLocal = DateTime.Now;
    private static string? _file;
    private static string _diagnosis = "";
    private static int _flushQueued;

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private static double ProcessAgeMs()
    {
        try { if (GetProcessTimes(GetCurrentProcess(), out var created, out _, out _, out _)) return Math.Max(0, (DateTime.UtcNow - DateTime.FromFileTimeUtc(created)).TotalMilliseconds); }
        catch { }
        return 0;
    }

    private static double Now() => OffsetMs + (Stopwatch.GetTimestamp() - T0) * 1000.0 / Stopwatch.Frequency;

    public static void Begin(string logsDir) { _file = Path.Combine(logsDir, "startup.log"); }

    /// <summary>Milliseconds since the process was created.</summary>
    public static double SinceProcessStartMs() => Now();

    public static void Mark(string name)
    {
        var e = new Entry(Now(), Environment.CurrentManagedThreadId, name);
        lock (Gate) Entries.Add(e);
    }

    /// <summary>Times a block; the mark is placed at the END of the block and states its duration.</summary>
    public static T Measure<T>(string name, Func<T> work)
    {
        var start = Stopwatch.GetTimestamp();
        try { return work(); }
        finally { Mark($"{name} ({(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F0} ms)"); }
    }

    public static void Measure(string name, Action work) => Measure<object?>(name, () => { work(); return null; });

    public static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        try
        {
            var a = args.LoadedAssembly;
            var item = new Asm(Now(), a.GetName().Name ?? "?", a.IsDynamic ? "" : a.Location);
            lock (Gate) Assemblies.Add(item);
        }
        catch { }
    }

    // ---------- diagnosis: what was loaded, how big, signed or not, downloaded from the internet or not ----------
    /// <summary>True when the file carries a Mark-of-the-Web (Zone.Identifier stream = it came from the internet; Windows/Defender treat it with more suspicion).</summary>
    public static bool HasMarkOfTheWeb(string path)
    {
        try
        {
            var h = CreateFileW(path + ":Zone.Identifier", 0x80000000u, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            CloseHandle(h);
            return true;
        }
        catch { return false; }
    }

    /// <summary>True when the PE file has an Authenticode signature block (presence only). ReadyToRun compilation removes the signature of the original file.</summary>
    public static bool HasAuthenticodeSignature(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            var head = new byte[1024];
            if (fs.Read(head, 0, head.Length) < 0x100 || head[0] != 'M' || head[1] != 'Z') return false;
            var pe = BitConverter.ToInt32(head, 0x3C);
            if (pe < 0 || pe + 24 + 112 + 40 > head.Length) return false;
            var optional = pe + 24;
            var magic = BitConverter.ToUInt16(head, optional);
            var dirs = optional + (magic == 0x20B ? 112 : 96);
            return BitConverter.ToUInt32(head, dirs + 4 * 8 + 4) != 0;                       // IMAGE_DIRECTORY_ENTRY_SECURITY size
        }
        catch { return false; }
    }

    /// <summary>
    /// Run once, a few seconds after the window is up, on a background thread. Lists the files of the app folder that were actually loaded and what is special about them
    /// (size, unsigned, from the internet). Returns the names of unsigned files so the next launch can open them early, in parallel.
    /// </summary>
    public static IReadOnlyList<string> Diagnose(string baseDir)
    {
        var unsignedNames = new List<string>();
        try
        {
            var sb = new StringBuilder();
            var files = new List<(string Name, string Path, long Size)>();
            using (var p = Process.GetCurrentProcess())
                foreach (ProcessModule m in p.Modules)
                {
                    try
                    {
                        var path = m.FileName ?? "";
                        if (path.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)) files.Add((Path.GetFileName(path), path, new FileInfo(path).Length));
                    }
                    catch { }
                }
            foreach (var a in Assemblies.ToArray())
                if (!string.IsNullOrEmpty(a.Path) && a.Path.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase) && files.All(f => !f.Path.Equals(a.Path, StringComparison.OrdinalIgnoreCase)))
                    try { files.Add((Path.GetFileName(a.Path), a.Path, new FileInfo(a.Path).Length)); } catch { }
            var unsigned = files.Where(f => !HasAuthenticodeSignature(f.Path)).OrderByDescending(f => f.Size).ToList();
            var web = files.Count(f => HasMarkOfTheWeb(f.Path));
            sb.AppendLine($"files of the app folder loaded in this launch: {files.Count} ({files.Sum(f => f.Size) / 1048576.0:F1} MB)");
            sb.AppendLine($"  without Authenticode signature: {unsigned.Count} ({unsigned.Sum(f => f.Size) / 1048576.0:F1} MB)   with Mark-of-the-Web: {web} of {files.Count}");
            foreach (var u in unsigned.Take(25)) sb.AppendLine($"    unsigned  {u.Size / 1048576.0,7:F2} MB  {u.Name}");
            unsignedNames.AddRange(unsigned.Select(u => u.Name));
            lock (Gate) _diagnosis = sb.ToString();
        }
        catch (Exception ex) { lock (Gate) _diagnosis = "diagnosis failed: " + ex.Message; }
        Flush();
        return unsignedNames;
    }

    // ---------- writing ----------
    public static void Flush()
    {
        if (_file is null) return;
        if (Interlocked.Exchange(ref _flushQueued, 1) == 1) return;                         // a write is already queued and will contain everything recorded until it runs
        ThreadPool.UnsafeQueueUserWorkItem(_ => { Interlocked.Exchange(ref _flushQueued, 0); Write(); }, null);
    }

    /// <summary>Synchronous variant (tests, orderly shutdown).</summary>
    public static void FlushNow() => Write();

    private static void Write()
    {
        var file = _file;                                   // local copy: Begin() may run on another thread
        if (file is null) return;
        try
        {
            List<Entry> entries; List<Asm> asms; string diagnosis;
            lock (Gate) { entries = [.. Entries]; asms = [.. Assemblies]; diagnosis = _diagnosis; }
            var sb = new StringBuilder();
            sb.AppendLine($"=== session {Session} | {StartedLocal:yyyy-MM-dd HH:mm:ss} | pid {Environment.ProcessId} | {RuntimeInformation.FrameworkDescription} ===");
            sb.AppendLine("ms since the process was created (monotonic) | + since the previous mark | thread | event. A \"(x ms)\" is the duration of that block.");
            double prev = 0;
            foreach (var e in entries.OrderBy(x => x.Ms)) { sb.AppendLine($"{e.Ms,8:F0}  +{e.Ms - prev,6:F0}  [t{e.Thread,3}]  {e.Name}"); prev = e.Ms; }
            if (asms.Count > 0)
            {
                sb.AppendLine($"assemblies loaded: {asms.Count} - the 10 longest waits before a load (usually the disk or an antivirus scan of a file seen for the first time):");
                var ordered = asms.OrderBy(a => a.Ms).ToList();
                var gaps = ordered.Select((a, i) => (Gap: a.Ms - (i == 0 ? 0 : ordered[i - 1].Ms), a)).OrderByDescending(x => x.Gap).Take(10);
                foreach (var g in gaps) sb.AppendLine($"  {g.a.Ms,8:F0} ms  +{g.Gap,6:F0}  {g.a.Name}");
            }
            if (diagnosis.Length > 0) sb.Append(diagnosis);

            var all = File.Exists(file) ? File.ReadAllText(file) : "";
            var blocks = new List<string>();
            foreach (var part in all.Split("=== session ", StringSplitOptions.RemoveEmptyEntries))
                if (!part.StartsWith(Session)) blocks.Add("=== session " + part.TrimEnd() + Environment.NewLine);
            if (blocks.Count > 4) blocks = blocks.Skip(blocks.Count - 4).ToList();
            blocks.Add(sb.ToString());
            File.WriteAllText(file, string.Concat(blocks));
        }
        catch { /* diagnostics must never affect the app */ }
    }
}
