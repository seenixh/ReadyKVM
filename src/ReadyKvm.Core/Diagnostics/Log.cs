using System.Collections.Concurrent;
using System.Text;

namespace ReadyKvm.Core.Diagnostics;

/// <summary>
/// Thread-safe file logger writing to %LOCALAPPDATA%\Ready KVM\logs\readykvm.log. Lines are written by a background
/// thread, so logging never blocks the caller (important inside the input hooks, which Windows removes if
/// they respond slowly). Personal details are masked before a line is written (<see cref="LogPrivacy"/>).
/// </summary>
public static class Log
{
    /// <summary>A log this big becomes the previous log (replacing the one before it), also while the app runs.</summary>
    internal const long MaxBytes = 2_000_000;

    /// <summary>The first line of every log since personal details are masked: one without it was written before that.</summary>
    internal const string Header = "# Ready KVM log. Personal details are masked: names, addresses and IDs are replaced by marks such as <user> and <pc-2>.";

    private const string ForLogKey = "ReadyKvm.ForLog";

    private static readonly BlockingCollection<string> Pending = new(new ConcurrentQueue<string>(), boundedCapacity: 10_000);
    private static readonly ConcurrentDictionary<string, Repeated> Repeats = new();
    private static string? _path;
    private static Thread? _writer;
    private static volatile bool _writing;

    public static string? FilePath => _path;

    /// <summary>Also receives every line, masked (e.g. to show it in a terminal). Must not throw.</summary>
    public static Action<string>? Echo { get; set; }

    public static void Initialize(string directory, string fileName = "readykvm.log")
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, fileName);
        PutUnmaskedAside(_path);
        Rotate(_path);
        _writer ??= new Thread(WriteLoop) { IsBackground = true, Name = "Ready KVM log writer" };
        if (!_writer.IsAlive)
        {
            _writer.Start();
        }
    }

    /// <summary>Where a log goes when it's full: "readykvm.log" becomes "readykvm.previous.log".</summary>
    public static string PreviousPath(string path) =>
        Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path) + ".previous.log");

    public static void Info(string message) => Write("INFO ", message);

    public static void Warn(string message) => Write("WARN ", message);

    /// <summary>Logs a problem, with everything known about it: what it was, what caused it, and where in the code.</summary>
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {Describe(ex)}");

    /// <summary>
    /// Logs something that can happen over and over, such as a PC that keeps being refused: at once the first time, then at
    /// most once per <paramref name="every"/>, with how often it happened in between.
    /// </summary>
    public static void WarnRepeating(string key, string message, TimeSpan every) => WriteRepeating("WARN ", key, message, every);

    /// <inheritdoc cref="WarnRepeating"/>
    public static void InfoRepeating(string key, string message, TimeSpan every) => WriteRepeating("INFO ", key, message, every);

    /// <summary>It's over: when it happens again, it's logged at once.</summary>
    public static void ForgetRepeating(string key) => Repeats.TryRemove(key, out _);

    /// <summary>Waits (briefly) until queued lines are on disk. Call before the process exits.</summary>
    public static void Flush(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while ((Pending.Count > 0 || _writing) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// Marks an error whose message names one of the user's files: the user sees that message, the log
    /// <paramref name="forLog"/>.
    /// </summary>
    internal static T NamesFile<T>(T error, string forLog)
        where T : Exception
    {
        error.Data[ForLogKey] = forLog;
        return error;
    }

    /// <summary>An error's message, for the log.</summary>
    internal static string Reason(Exception error) => error.Data[ForLogKey] as string ?? error.Message.Trim();

    /// <summary>An error's type and message, those of the errors behind it, and where they happened.</summary>
    internal static string Describe(Exception ex)
    {
        var text = new StringBuilder();
        var depth = 0;
        for (Exception? e = ex; e is not null && depth < 5; e = e.InnerException, depth++)
        {
            text.Append(depth == 0 ? string.Empty : "\n    caused by ").Append(e.GetType().Name).Append(": ").Append(Reason(e));
            if (e.HResult != 0)
            {
                text.Append($" (0x{e.HResult:X8})");
            }

            foreach (var line in (e.StackTrace ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(25))
            {
                text.Append("\n      ").Append(line.Trim());
            }
        }

        return text.ToString();
    }

    private static void WriteRepeating(string level, string key, string message, TimeSpan every)
    {
        var now = Environment.TickCount64;
        var entry = Repeats.GetOrAdd(key, _ => new Repeated());
        int before;
        lock (entry)
        {
            if (entry.Message == message && now - entry.Ticks < every.TotalMilliseconds)
            {
                entry.Count++;
                return;
            }

            before = entry.Message == message ? entry.Count : 0;
            entry.Message = message;
            entry.Ticks = now;
            entry.Count = 0;
        }

        if (Repeats.Count > 500)
        {
            Repeats.Clear(); // (a log line too many is better than growing forever)
        }

        Write(level, before == 0 ? message : $"{message} ({before} more time{(before == 1 ? string.Empty : "s")} since it was last logged)");
    }

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        System.Diagnostics.Debug.WriteLine(line);
        if (_path is not null)
        {
            Pending.TryAdd(line); // masked by the writer: the caller may be in a hurry
        }
        else
        {
            Echo?.Invoke(LogPrivacy.Scrub(line));
        }
    }

    private static void WriteLoop()
    {
        var batch = new StringBuilder();
        foreach (var first in Pending.GetConsumingEnumerable())
        {
            _writing = true;
            batch.Clear();
            Add(first);
            while (batch.Length < 64_000 && Pending.TryTake(out var more))
            {
                Add(more);
            }

            try
            {
                var path = _path!;
                if (!File.Exists(path))
                {
                    batch.Insert(0, Header + Environment.NewLine);
                }

                File.AppendAllText(path, batch.ToString());
                Rotate(path);
            }
            catch
            {
                // Never let logging take the app down.
            }

            _writing = false;
        }

        void Add(string line)
        {
            line = LogPrivacy.Scrub(line);
            batch.AppendLine(line);
            try
            {
                Echo?.Invoke(line);
            }
            catch
            {
                // A terminal that's gone.
            }
        }
    }

    internal static bool IsMasked(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadLine() == Header;
    }

    /// <summary>
    /// A log from before the masking is added to the previous log, which <see cref="LogReport.MaskOldLogs"/> masks once the
    /// names to look for are known.
    /// </summary>
    private static void PutUnmaskedAside(string path)
    {
        try
        {
            if (!File.Exists(path) || IsMasked(path))
            {
                return;
            }

            var previous = PreviousPath(path);
            if (!File.Exists(previous))
            {
                File.Move(path, previous);
                return;
            }

            using (var from = File.OpenRead(path))
            using (var to = new FileStream(previous, FileMode.Append, FileAccess.Write))
            {
                from.CopyTo(to);
            }

            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It stays as it is; a report is masked as a whole anyway.
        }
    }

    private static void Rotate(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxBytes)
            {
                File.Move(path, PreviousPath(path), overwrite: true);
            }
        }
        catch
        {
            // Rotation is best effort.
        }
    }

    private sealed class Repeated
    {
        public string? Message { get; set; }

        public long Ticks { get; set; }

        public int Count { get; set; }
    }
}
