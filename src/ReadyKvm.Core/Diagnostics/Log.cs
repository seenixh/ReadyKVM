using System.Collections.Concurrent;
using System.Text;

namespace ReadyKvm.Core.Diagnostics;

/// <summary>
/// Thread-safe file logger writing to %LOCALAPPDATA%\Ready KVM\logs\readykvm.log. Lines are written by a background
/// thread, so logging never blocks the caller (important inside the input hooks, which Windows removes if
/// they respond slowly).
/// </summary>
public static class Log
{
    private static readonly BlockingCollection<string> Pending = new(new ConcurrentQueue<string>(), boundedCapacity: 10_000);
    private static string? _path;
    private static Thread? _writer;
    private static volatile bool _writing;

    public static string? FilePath => _path;

    /// <summary>Also receives every line (e.g. to show it in a terminal). Must be fast and must not throw.</summary>
    public static Action<string>? Echo { get; set; }

    public static void Initialize(string directory, string fileName = "readykvm.log")
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, fileName);
        try
        {
            var info = new FileInfo(_path);
            if (info.Exists && info.Length > 5_000_000)
            {
                File.Move(_path, Path.Combine(directory, Path.GetFileNameWithoutExtension(fileName) + ".previous.log"), overwrite: true);
            }
        }
        catch
        {
            // Rotation is best effort.
        }

        _writer ??= new Thread(WriteLoop) { IsBackground = true, Name = "Ready KVM log writer" };
        if (!_writer.IsAlive)
        {
            _writer.Start();
        }
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Warn(string message) => Write("WARN ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    /// <summary>Waits (briefly) until queued lines are on disk. Call before the process exits.</summary>
    public static void Flush(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while ((Pending.Count > 0 || _writing) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        System.Diagnostics.Debug.WriteLine(line);
        Echo?.Invoke(line);
        if (_path is not null)
        {
            Pending.TryAdd(line);
        }
    }

    private static void WriteLoop()
    {
        var batch = new StringBuilder();
        foreach (var first in Pending.GetConsumingEnumerable())
        {
            _writing = true;
            batch.Clear().AppendLine(first);
            while (batch.Length < 64_000 && Pending.TryTake(out var more))
            {
                batch.AppendLine(more);
            }

            try
            {
                File.AppendAllText(_path!, batch.ToString());
            }
            catch
            {
                // Never let logging take the app down.
            }

            _writing = false;
        }
    }
}
