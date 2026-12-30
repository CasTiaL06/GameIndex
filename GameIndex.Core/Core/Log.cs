using System.Collections.Concurrent;

namespace GameIndex.Core;

/// <summary>
/// Tiny file logger (Logs/gameindex-yyyyMMdd.log). Never logs secrets; callers must not pass API keys.
/// Calling it costs a queue insert: the lines are written by ONE background thread, a few at a time. (It used to open, write and close the file
/// on the calling thread for every single line - on the UI thread that is a disk access, and a virus scan of the log file, per message.)
/// </summary>
public static class Log
{
    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly SemaphoreSlim Signal = new(0);
    private static readonly object WriterGate = new();
    private static string? _dir;
    private static Thread? _writer;

    public static void Init(string logsDir)
    {
        _dir = logsDir;
        try
        {
            Directory.CreateDirectory(logsDir);
            foreach (var f in new DirectoryInfo(logsDir).GetFiles("gameindex-*.log").OrderByDescending(f => f.Name).Skip(10))
                f.Delete();
        }
        catch { }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex is null ? msg : $"{msg}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string msg)
    {
        if (_dir is null) return;
        Queue.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [{level}] {msg}{Environment.NewLine}");
        EnsureWriter();
        Signal.Release();
    }

    private static void EnsureWriter()
    {
        if (_writer is not null) return;
        lock (WriterGate)
        {
            if (_writer is not null) return;
            _writer = new Thread(() =>
            {
                while (true)
                {
                    Signal.Wait();
                    Thread.Sleep(200);                              // a burst of messages becomes one write
                    Drain();
                }
            }) { IsBackground = true, Name = "GameIndex log", Priority = ThreadPriority.BelowNormal };
            _writer.Start();
        }
    }

    private static void Drain()
    {
        lock (WriterGate)                                           // Flush() waits for a write that is already in progress, so nothing it was asked to write can still be in flight
        {
            var dir = _dir;
            if (dir is null || Queue.IsEmpty) return;
            var text = new System.Text.StringBuilder();
            while (Queue.TryDequeue(out var line)) text.Append(line);
            try { File.AppendAllText(Path.Combine(dir, $"gameindex-{DateTime.Now:yyyyMMdd}.log"), text.ToString()); }
            catch { }
        }
    }

    /// <summary>Writes everything that is still queued (called when the application exits).</summary>
    public static void Flush() => Drain();
}
