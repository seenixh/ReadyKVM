using System.Diagnostics;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Engine;
using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Linux;

/// <summary>
/// The engine's desktop services on Linux. The service has no window: messages go to the log (and the terminal)
/// and, when available and turned on, a desktop notification. Files dragged here from another PC are saved to the received-files
/// folder when the button is let go (the engine does that when no local drag starts).
/// </summary>
internal sealed class ConsoleBridge(Func<bool> notificationsOn) : IUiBridge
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
        Log.Info($"Notification: {title}"); // (the message may name files)
        if (_notifySend is null || !notificationsOn())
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

/// <summary>What a tool returned: exit code, output, and the first line it wrote to its error output.</summary>
internal readonly record struct ToolResult(int ExitCode, byte[]? Output, string? Error)
{
    public void Deconstruct(out int exitCode, out byte[]? output)
    {
        exitCode = ExitCode;
        output = Output;
    }

    /// <summary>Why it failed, for messages: "exited with code 1: Error: ..." or "didn't answer in time".</summary>
    public string Problem => ExitCode == -1 && Output is null
        ? Error ?? "didn't answer in time"
        : $"exited with code {ExitCode}{(string.IsNullOrEmpty(Error) ? string.Empty : ": " + Error)}";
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

    /// <summary>
    /// Runs a tool and returns its exit code, output (null on timeout) and the first line of its error output.
    /// With <paramref name="captureOutput"/> off, neither output is captured.
    /// </summary>
    public static async Task<ToolResult> RunAsync(string tool, IEnumerable<string> args, byte[]? input = null, TimeSpan? timeout = null, bool captureOutput = true)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = input is not null,
            // A tool that keeps running in the background (xclip, wl-copy) must not hold our pipes open.
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} didn't start");
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(3));
        try
        {
            var errors = captureOutput ? process.StandardError.ReadToEndAsync(cts.Token) : Task.FromResult(string.Empty);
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
            var error = (await errors.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return new ToolResult(process.ExitCode, output, error);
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

            return new ToolResult(-1, null, "didn't answer in time");
        }
    }

    public static (int ExitCode, string Output) Run(string tool, params string[] args)
    {
        var (code, output) = RunAsync(tool, args).GetAwaiter().GetResult();
        return (code, output is null ? string.Empty : System.Text.Encoding.UTF8.GetString(output).Trim());
    }
}
