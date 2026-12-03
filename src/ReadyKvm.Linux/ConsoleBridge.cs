using System.Diagnostics;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Engine;
using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Linux;

/// <summary>
/// The engine's desktop services on Linux. There's no window: messages go to the log (and the terminal) and,
/// when available, a desktop notification. Files dragged here from another PC are saved to the received-files
/// folder when the button is let go (the engine does that when no local drag starts).
/// </summary>
internal sealed class ConsoleBridge : IUiBridge
{
    private readonly string? _notifySend = Tools.Find("notify-send");

    public void ShowCursorHider(ScreenPoint at)
    {
    }

    public void HideCursorHider()
    {
    }

    public Task<IReadOnlyList<string>> CaptureDraggedFilesAsync(ScreenPoint at, TimeSpan timeout) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public void ShowIncomingDrag(IncomingDrag drag)
    {
    }

    public void Notify(string title, string message, string? openPath = null)
    {
        Log.Info($"{title}: {message}");
        if (_notifySend is null)
        {
            return;
        }

        try
        {
            var start = new ProcessStartInfo(_notifySend) { UseShellExecute = false };
            start.ArgumentList.Add("--app-name=Ready KVM");
            start.ArgumentList.Add(title);
            start.ArgumentList.Add(message);
            using var process = Process.Start(start);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not show a notification: {ex.Message}");
        }
    }
}

/// <summary>Finds and runs command-line tools.</summary>
internal static class Tools
{
    public static string? Find(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Runs a tool and returns its exit code and output (null output on timeout).</summary>
    public static async Task<(int ExitCode, byte[]? Output)> RunAsync(string tool, IEnumerable<string> args, byte[]? input = null, TimeSpan? timeout = null, bool captureOutput = true)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = input is not null,
            // A tool that keeps running in the background (xclip, wl-copy) must not hold our pipes open.
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = false,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} didn't start");
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
        try
        {
            if (input is not null)
            {
                await process.StandardInput.BaseStream.WriteAsync(input, cts.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }

            byte[]? output = null;
            if (captureOutput)
            {
                using var buffer = new MemoryStream();
                await process.StandardOutput.BaseStream.CopyToAsync(buffer, cts.Token).ConfigureAwait(false);
                output = buffer.ToArray();
            }

            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return (process.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: false);
            }
            catch
            {
                // Already gone.
            }

            return (-1, null);
        }
    }

    public static (int ExitCode, string Output) Run(string tool, params string[] args)
    {
        var (code, output) = RunAsync(tool, args).GetAwaiter().GetResult();
        return (code, output is null ? string.Empty : System.Text.Encoding.UTF8.GetString(output).Trim());
    }
}
