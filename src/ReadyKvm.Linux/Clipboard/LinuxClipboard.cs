using System.Security.Cryptography;
using System.Text;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Linux.Clipboard;

/// <summary>
/// Shares the clipboard through the usual command-line tools: xclip or xsel (X11, and GNOME on Wayland through
/// Xwayland), wl-clipboard (other Wayland desktops), or KDE's clipboard manager (text only). Text, images and
/// copied files (as a list of file links) are supported. The clipboard is checked once a second.
/// </summary>
internal sealed class LinuxClipboard : IClipboardPlatform, IDisposable
{
    private const string UriList = "text/uri-list";
    private const string GnomeCopiedFiles = "x-special/gnome-copied-files";
    private const string Png = "image/png";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly bool IsKde = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("KDE", StringComparison.OrdinalIgnoreCase);

    private readonly IBackend? _backend;
    private Timer? _timer;
    private string? _lastSeen;
    private int _polling;

    public LinuxClipboard()
    {
        _backend = ChooseBackend();
    }

    public event Action? Changed;

    /// <summary>Which tool is used, or null if none is installed.</summary>
    public string? BackendName => _backend?.Name;

    public void Start()
    {
        if (_backend is null)
        {
            Log.Warn("Clipboard sharing is off on this PC: install xclip (X11, GNOME) or wl-clipboard (other Wayland desktops)");
            return;
        }

        Log.Info($"Clipboard: using {_backend.Name}");
        _timer = new Timer(_ => _ = PollAsync(), null, PollInterval, PollInterval);
    }

    public async Task<ClipboardContent?> ReadAsync()
    {
        if (_backend is null)
        {
            return null;
        }

        var types = await _backend.ListTypesAsync().ConfigureAwait(false);
        foreach (var type in (string[])[GnomeCopiedFiles, UriList])
        {
            if (types.Contains(type) && ParseUriList(await _backend.ReadAsync(type).ConfigureAwait(false)) is { Count: > 0 } files)
            {
                return new ClipboardContent(null, null, null, null, files);
            }
        }

        var text = await _backend.ReadTextAsync().ConfigureAwait(false);
        byte[]? png = null;
        if (string.IsNullOrEmpty(text) && types.Contains(Png))
        {
            png = await _backend.ReadAsync(Png).ConfigureAwait(false);
        }

        return new ClipboardContent(string.IsNullOrEmpty(text) ? null : text, null, null, png is { Length: > 0 } ? png : null, null);
    }

    public async Task WriteAsync(ClipboardContent content)
    {
        if (_backend is null)
        {
            return;
        }

        if (content.HasFiles)
        {
            var (type, list) = FileList(content.Files!, IsKde);
            await _backend.WriteAsync(type, Encoding.UTF8.GetBytes(list)).ConfigureAwait(false);
        }
        else if (content.Text is not null)
        {
            await _backend.WriteAsync("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(content.Text)).ConfigureAwait(false);
        }
        else if (content.Png is not null)
        {
            await _backend.WriteAsync(Png, content.Png).ConfigureAwait(false);
        }

        // What we just wrote is not a change to send to other PCs.
        _lastSeen = await SnapshotAsync().ConfigureAwait(false);
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>
    /// Copied files in the format the desktop's file manager pastes: GNOME Files, Nemo, Caja and Thunar read
    /// "x-special/gnome-copied-files"; KDE's Dolphin reads a plain list of file links.
    /// </summary>
    internal static (string Type, string Data) FileList(IEnumerable<string> paths, bool kde) =>
        kde ? (UriList, ToUriList(paths)) : (GnomeCopiedFiles, "copy\n" + ToUriList(paths).Replace("\r\n", "\n").TrimEnd('\n'));

    /// <summary>Absolute paths as a text/uri-list ("file:///home/me/My%20file.txt" lines).</summary>
    internal static string ToUriList(IEnumerable<string> paths) =>
        string.Concat(paths.Select(p => "file://" + string.Join('/', p.Split('/').Select(Uri.EscapeDataString)) + "\r\n"));

    /// <summary>The local files in a text/uri-list.</summary>
    internal static IReadOnlyList<string> ParseUriList(byte[]? data)
    {
        const string Scheme = "file://";
        if (data is null)
        {
            return [];
        }

        var files = new List<string>();
        foreach (var line in Encoding.UTF8.GetString(data).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Other lines are comments (#), other kinds of links, or "copy"/"cut" from GNOME's file manager.
            if (!line.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // file:///path, or file://host/path where the host must be this computer.
            var rest = line[Scheme.Length..];
            var slash = rest.IndexOf('/');
            var host = slash < 0 ? rest : rest[..slash];
            if (slash < 0 || (host.Length > 0 && host != "localhost" && !host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            files.Add(Uri.UnescapeDataString(rest[slash..]));
        }

        return files;
    }

    private async Task PollAsync()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }

        try
        {
            var snapshot = await SnapshotAsync().ConfigureAwait(false);
            if (snapshot is null)
            {
                return;
            }

            var previous = _lastSeen;
            _lastSeen = snapshot;
            if (previous is not null && snapshot != previous)
            {
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Clipboard check failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    /// <summary>A cheap fingerprint of the clipboard: its formats plus its text.</summary>
    private async Task<string?> SnapshotAsync()
    {
        if (_backend is null)
        {
            return null;
        }

        var types = await _backend.ListTypesAsync().ConfigureAwait(false);
        var text = await _backend.ReadTextAsync().ConfigureAwait(false);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", types.Order()) + "\0" + text));
        return Convert.ToHexString(hash);
    }

    private static IBackend? ChooseBackend()
    {
        var wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        var x11 = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
        var gnome = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("GNOME", StringComparison.OrdinalIgnoreCase);
        var kde = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("KDE", StringComparison.OrdinalIgnoreCase);

        IBackend? Xclip() => x11 && Tools.Find("xclip") is { } path ? new XclipBackend(path) : null;
        IBackend? Xsel() => x11 && Tools.Find("xsel") is { } path ? new XselBackend(path) : null;
        IBackend? WlClipboard() => wayland && Tools.Find("wl-paste") is { } paste && Tools.Find("wl-copy") is { } copy ? new WlClipboardBackend(paste, copy) : null;
        IBackend? Klipper() => kde && Tools.Find("gdbus") is { } path ? new KlipperBackend(path) : null;

        // GNOME doesn't let background apps use the Wayland clipboard, but shares it with X apps.
        return wayland && !gnome
            ? WlClipboard() ?? Xclip() ?? Xsel() ?? Klipper()
            : Xclip() ?? Xsel() ?? WlClipboard() ?? Klipper();
    }

    private interface IBackend
    {
        string Name { get; }

        Task<IReadOnlySet<string>> ListTypesAsync();

        Task<string?> ReadTextAsync();

        Task<byte[]?> ReadAsync(string type);

        Task WriteAsync(string type, byte[] data);
    }

    private sealed class XclipBackend(string tool) : IBackend
    {
        public string Name => "xclip";

        public async Task<IReadOnlySet<string>> ListTypesAsync() =>
            Lines(await Read(["-selection", "clipboard", "-o", "-t", "TARGETS"]).ConfigureAwait(false));

        public async Task<string?> ReadTextAsync() =>
            Text(await Read(["-selection", "clipboard", "-o", "-t", "UTF8_STRING"]).ConfigureAwait(false));

        public Task<byte[]?> ReadAsync(string type) => Read(["-selection", "clipboard", "-o", "-t", type]);

        public Task WriteAsync(string type, byte[] data) =>
            Tools.RunAsync(tool, ["-selection", "clipboard", "-i", "-t", type.Split(';')[0] == "text/plain" ? "UTF8_STRING" : type], data, captureOutput: false);

        private async Task<byte[]?> Read(string[] args)
        {
            var (code, output) = await Tools.RunAsync(tool, args).ConfigureAwait(false);
            return code == 0 ? output : null;
        }
    }

    private sealed class XselBackend(string tool) : IBackend
    {
        public string Name => "xsel";

        // xsel only handles text.
        public Task<IReadOnlySet<string>> ListTypesAsync() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public async Task<string?> ReadTextAsync()
        {
            var (code, output) = await Tools.RunAsync(tool, ["--clipboard", "--output"]).ConfigureAwait(false);
            return code == 0 ? Text(output) : null;
        }

        public Task<byte[]?> ReadAsync(string type) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(string type, byte[] data) =>
            type.StartsWith("text/plain", StringComparison.Ordinal)
                ? Tools.RunAsync(tool, ["--clipboard", "--input"], data, captureOutput: false)
                : Task.CompletedTask;
    }

    private sealed class WlClipboardBackend(string paste, string copy) : IBackend
    {
        public string Name => "wl-clipboard";

        public async Task<IReadOnlySet<string>> ListTypesAsync()
        {
            var (code, output) = await Tools.RunAsync(paste, ["--list-types"]).ConfigureAwait(false);
            return code == 0 ? Lines(output) : new HashSet<string>();
        }

        public async Task<string?> ReadTextAsync()
        {
            var (code, output) = await Tools.RunAsync(paste, ["--no-newline", "--type", "text/plain"]).ConfigureAwait(false);
            return code == 0 ? Text(output) : null;
        }

        public async Task<byte[]?> ReadAsync(string type)
        {
            var (code, output) = await Tools.RunAsync(paste, ["--no-newline", "--type", type]).ConfigureAwait(false);
            return code == 0 ? output : null;
        }

        public Task WriteAsync(string type, byte[] data) =>
            Tools.RunAsync(copy, ["--type", type], data, captureOutput: false);
    }

    private sealed class KlipperBackend(string gdbus) : IBackend
    {
        public string Name => "KDE clipboard (text only)";

        public Task<IReadOnlySet<string>> ListTypesAsync() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public async Task<string?> ReadTextAsync()
        {
            var (code, output) = await Tools.RunAsync(gdbus, Call("getClipboardContents")).ConfigureAwait(false);
            return code == 0 ? UnquoteGVariant(Text(output)) : null;
        }

        public Task<byte[]?> ReadAsync(string type) => Task.FromResult<byte[]?>(null);

        public Task WriteAsync(string type, byte[] data) =>
            type.StartsWith("text/plain", StringComparison.Ordinal)
                ? Tools.RunAsync(gdbus, [.. Call("setClipboardContents"), Encoding.UTF8.GetString(data)], captureOutput: true)
                : Task.CompletedTask;

        private static string[] Call(string method) =>
            ["call", "--session", "--dest", "org.kde.klipper", "--object-path", "/klipper", "--method", "org.kde.klipper.klipper." + method];

        /// <summary>gdbus prints a string result as ('text',) with escapes.</summary>
        private static string? UnquoteGVariant(string? value)
        {
            if (value is null || !value.StartsWith("('", StringComparison.Ordinal) || !value.EndsWith("',)", StringComparison.Ordinal))
            {
                return value;
            }

            var inner = value[2..^3];
            var result = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    i++;
                    result.Append(inner[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => inner[i] });
                }
                else
                {
                    result.Append(inner[i]);
                }
            }

            return result.ToString();
        }
    }

    private static IReadOnlySet<string> Lines(byte[]? output) =>
        output is null
            ? new HashSet<string>()
            : Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    private static string? Text(byte[]? output) => output is null ? null : Encoding.UTF8.GetString(output);
}
