using System.Diagnostics;

namespace GameIndex.Core;

/// <summary>
/// Startup timeline. Every mark is "milliseconds since the process started", so the real first-launch cost (runtime start, XAML load, our own work) is visible.
/// Written to Logs\startup.log (last 5 launches kept) so measurements from a real machine can be compared before and after a change.
/// </summary>
public static class StartupTrace
{
    private static readonly List<(string Name, double Ms)> Marks = new();
    private static readonly object Gate = new();
    private static string? _file;

    public static void Begin(string logsDir) { _file = Path.Combine(logsDir, "startup.log"); }

    public static double SinceProcessStartMs()
    {
        try { return (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds; }
        catch { return 0; }
    }

    public static void Mark(string name)
    {
        lock (Gate) Marks.Add((name, SinceProcessStartMs()));
    }

    /// <summary>Times a block and records both its start and its duration.</summary>
    public static T Measure<T>(string name, Func<T> work)
    {
        var sw = Stopwatch.StartNew();
        try { return work(); }
        finally { Mark($"{name} ({sw.ElapsedMilliseconds} ms)"); }
    }

    public static void Measure(string name, Action work) => Measure<object?>(name, () => { work(); return null; });

    public static void Flush()
    {
        try
        {
            if (_file is null) return;
            List<(string Name, double Ms)> copy; lock (Gate) copy = [.. Marks];
            var lines = new List<string> { $"--- launch {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---" };
            double prev = 0;
            foreach (var (n, ms) in copy) { lines.Add($"{ms,8:F0} ms  (+{ms - prev,6:F0})  {n}"); prev = ms; }
            var old = File.Exists(_file) ? File.ReadAllLines(_file).ToList() : new List<string>();
            // keep only the last 5 launches
            var starts = old.Select((l, i) => (l, i)).Where(x => x.l.StartsWith("--- launch")).Select(x => x.i).ToList();
            if (starts.Count >= 5) old = old.Skip(starts[^4]).ToList();
            old.AddRange(lines);
            File.WriteAllLines(_file, old);
        }
        catch { /* diagnostics must never affect the app */ }
    }
}
