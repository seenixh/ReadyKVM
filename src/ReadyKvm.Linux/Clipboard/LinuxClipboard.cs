using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Linux.Clipboard;

/// <summary>
/// Shares the clipboard. On Wayland desktops that let background apps use the clipboard (KDE Plasma, SteamOS,
/// Sway, Hyprland...), Ready KVM uses it directly and hears about each copy right away. Elsewhere it uses the
/// usual command-line tools, checking the clipboard once a second and right away when the pointer leaves this
/// PC: xclip or xsel (X11, and GNOME on Wayland through Xwayland), wl-clipboard (other Wayland desktops), or KDE's
/// clipboard service (text only). Text, images and copied files (as a list of file links) are supported.
/// </summary>
internal sealed partial class LinuxClipboard : IClipboardPlatform, IDisposable
{
    private const string UriList = "text/uri-list";
    private const string GnomeCopiedFiles = "x-special/gnome-copied-files";
    private const string Png = "image/png";

    /// <summary>How password managers mark a copy that shouldn't be passed on: this format, holding "secret".</summary>
    private const string PasswordHint = "x-kde-passwordManagerHint";

    /// <summary>The names text is offered under, the usual one first (the last three for apps running through Xwayland).</summary>
    private static readonly string[] TextTypes = ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING", "STRING", "TEXT"];

    /// <summary>The most text KDE's clipboard service can take: it goes in one command-line argument.</summary>
    private const int MaxKlipperBytes = 120_000;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly bool IsKde = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty).Contains("KDE", StringComparison.OrdinalIgnoreCase);

    private readonly IBackend? _backend;
    private Timer? _timer;
    private string? _lastSeen;
    private string? _lastProblem;
    private int _polling;
    private int _again;

    public LinuxClipboard()
    {
        _backend = ChooseBackend();
    }

    public event Action? Changed;

    /// <summary>Which tool is used, or null if none is installed.</summary>
    public string? BackendName => _backend?.Name;

    /// <summary>False with KDE's clipboard service or xsel, which only take text.</summary>
    public bool CanHoldFiles => _backend?.CanWriteFiles ?? false;

    public void Start()
    {
        if (_backend is null)
        {
            Log.Warn("Clipboard sharing is off on this PC: install xclip (X11, GNOME) or wl-clipboard (other Wayland desktops)");
            return;
        }

        Log.Info($"Clipboard: using {_backend.Name}");
        if (_backend is WaylandBackend wayland)
        {
            wayland.Changed += () => Changed?.Invoke();
        }

        // With the Wayland clipboard this only checks that the connection to the desktop still works.
        _timer = new Timer(_ => _ = PollAsync(urgent: false), null, PollInterval, PollInterval);
    }

    /// <summary>Checks for a new copy now (the pointer is leaving this PC, so it may be pasted elsewhere next).</summary>
    public void CheckNow()
    {
        if (_backend is not null)
        {
            _ = PollAsync(urgent: true);
        }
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

        // KDE's clipboard service reports copied files as their file:// links.
        if (_backend.ReportsFilesAsText && FilesFromLinks(text, p => File.Exists(p) || Directory.Exists(p)) is { } copied)
        {
            return new ClipboardContent(null, null, null, null, copied);
        }

        byte[]? png = null;
        if (string.IsNullOrEmpty(text) && types.Contains(Png))
        {
            png = await _backend.ReadAsync(Png).ConfigureAwait(false);
        }

        var isPrivate = types.Contains(PasswordHint)
            && await _backend.ReadAsync(PasswordHint).ConfigureAwait(false) is { } hint
            && Encoding.UTF8.GetString(hint).Trim('\0', ' ', '\n') == "secret";
        return new ClipboardContent(string.IsNullOrEmpty(text) ? null : text, null, null, png is { Length: > 0 } ? png : null, null)
        {
            IsPrivate = isPrivate,
        };
    }

    public async Task WriteAsync(ClipboardContent content)
    {
        var formats = Formats(content, IsKde);
        if (_backend is null || formats.Count == 0)
        {
            return;
        }

        if (_backend is WaylandBackend wayland)
        {
            // It's offered in every format at once. The desktop then reports the copy like any other, and Ready KVM
            // recognises it as what it just received.
            wayland.Write(formats);
            return;
        }

        // The tools take one format: the one the desktop's apps paste.
        await _backend.WriteAsync(formats[0].Type, formats[0].Data).ConfigureAwait(false);

        // What we just wrote is not a change to send to other PCs.
        _lastSeen = await SnapshotAsync().ConfigureAwait(false);
    }

    /// <summary>What the clipboard holds right now, or why it can't be read (for "readykvm status").</summary>
    public async Task<string> DescribeAsync()
    {
        if (_backend is null)
        {
            return "off (install xclip or wl-clipboard)";
        }

        ClipboardContent? content;
        try
        {
            content = await ReadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"{_backend.Name}, but it can't be read: {ex.Message}";
        }

        var holds = content switch
        {
            { HasFiles: true } => $"{content.Files!.Count} copied file(s)",
            { Text: { } text } => $"{text.Length} characters of text",
            { Png: not null } => "an image",
            _ => null,
        };
        return holds is not null
            ? $"{_backend.Name} (holds {holds})"
            : _backend.LastProblem is { } problem
                ? $"{_backend.Name}, but it can't be read: {problem}"
                : $"{_backend.Name} (empty)";
    }

    public void Dispose()
    {
        _timer?.Dispose();
        (_backend as IDisposable)?.Dispose();
    }

    /// <summary>
    /// What to put on the clipboard, in each format it's offered in, the one this desktop's apps paste first.
    /// Copied files are offered as a file list in both file managers' formats, and as text (their paths).
    /// </summary>
    internal static IReadOnlyList<(string Type, byte[] Data)> Formats(ClipboardContent content, bool kde)
    {
        static IEnumerable<(string, byte[])> AsText(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return TextTypes.Select(type => (type, bytes));
        }

        if (content.HasFiles)
        {
            var (type, list) = FileList(content.Files!, kde);
            var (otherType, otherList) = FileList(content.Files!, !kde);
            return [(type, Encoding.UTF8.GetBytes(list)), (otherType, Encoding.UTF8.GetBytes(otherList)), .. AsText(string.Join("\n", content.Files!))];
        }

        if (content.Text is not null)
        {
            return [.. AsText(content.Text)];
        }

        return content.Png is not null ? [(Png, content.Png)] : [];
    }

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

    /// <summary>
    /// The files in clipboard text made only of file:// links, separated by spaces or line breaks, as KDE's
    /// clipboard service reports copied files ("file:///home/deck/a%20b.png file:///home/deck/c.txt"; older
    /// versions don't encode the spaces). Null unless every link is a file or folder that exists here, so
    /// ordinary text is never taken for files.
    /// </summary>
    internal static IReadOnlyList<string>? FilesFromLinks(string? text, Func<string, bool> exists)
    {
        const string Scheme = "file://";
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !trimmed.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var files = new List<string>();
        foreach (var link in LinkSeparator().Split(trimmed))
        {
            if (ParseUriList(Encoding.UTF8.GetBytes(link)) is not [var decoded])
            {
                return null;
            }

            // The link as written, in case it wasn't encoded and the name has a "%" in it.
            var asWritten = link[link.IndexOf('/', Scheme.Length)..];
            var path = exists(decoded) ? decoded : exists(asWritten) ? asWritten : null;
            if (path is null)
            {
                return null;
            }

            files.Add(path);
        }

        return files;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+(?=file://)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LinkSeparator();

    /// <summary>
    /// Reads the text gdbus prints for a method that returns one string: <c>('text',)</c>, or <c>("it's",)</c> when
    /// the text has a single quote, with backslash escapes, and a line break at the end. Null if it isn't that.
    /// </summary>
    internal static string? ParseGdbusString(string? output)
    {
        var value = output?.TrimEnd();
        if (value is null || value.Length < 5 || !value.StartsWith('(') || !value.EndsWith(",)", StringComparison.Ordinal))
        {
            return null;
        }

        var quote = value[1];
        var end = value.Length - 2;
        if (quote is not ('\'' or '"') || value[end - 1] != quote)
        {
            return null;
        }

        var result = new StringBuilder(end);
        for (var i = 2; i < end - 1; i++)
        {
            var c = value[i];
            if (c != '\\' || i + 1 >= end - 1)
            {
                result.Append(c);
                continue;
            }

            c = value[++i];
            switch (c)
            {
                case 'a': result.Append('\a'); break;
                case 'b': result.Append('\b'); break;
                case 'f': result.Append('\f'); break;
                case 'n': result.Append('\n'); break;
                case 'r': result.Append('\r'); break;
                case 't': result.Append('\t'); break;
                case 'v': result.Append('\v'); break;
                case 'u' or 'U':
                {
                    var digits = c == 'u' ? 4 : 8;
                    if (i + digits < end - 1 && int.TryParse(value.AsSpan(i + 1, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
                        && code is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF))
                    {
                        result.Append(char.ConvertFromUtf32(code));
                        i += digits;
                    }
                    else
                    {
                        result.Append(c);
                    }

                    break;
                }

                default:
                    result.Append(c); // \\ \' \"
                    break;
            }
        }

        return result.ToString();
    }

    /// <summary>Text as a GVariant string literal, so gdbus passes it on exactly (quotes, backslashes and all).</summary>
    internal static string ToGVariantString(string text)
    {
        var result = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '\\': result.Append(@"\\"); break;
                case '"': result.Append("\\\""); break;
                case '\n': result.Append(@"\n"); break;
                case '\r': result.Append(@"\r"); break;
                case '\t': result.Append(@"\t"); break;
                case '\0': break; // can't be in a D-Bus string
                case < ' ' or '\x7f': result.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"); break;
                default: result.Append(c); break;
            }
        }

        return result.Append('"').ToString();
    }

    private async Task PollAsync(bool urgent)
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0)
        {
            if (urgent)
            {
                Volatile.Write(ref _again, 1); // the check under way may have started before the copy
            }

            return;
        }

        try
        {
            do
            {
                Volatile.Write(ref _again, 0);
                await CheckAsync().ConfigureAwait(false);
            }
            while (Volatile.Read(ref _again) != 0);
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private async Task CheckAsync()
    {
        if (_backend is WaylandBackend wayland)
        {
            wayland.Reconnect();
            ReportProblem(wayland.LastProblem);
            return;
        }

        try
        {
            var snapshot = await SnapshotAsync().ConfigureAwait(false);
            ReportProblem(_backend?.LastProblem);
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
            ReportProblem(ex.Message);
        }
    }

    /// <summary>Logs when reading the clipboard starts failing, and when it works again (not every second).</summary>
    private void ReportProblem(string? problem)
    {
        if (problem == _lastProblem)
        {
            return;
        }

        if (problem is not null)
        {
            Log.Warn($"Clipboard: {_backend?.Name} can't read the clipboard: {problem}");
        }
        else if (_lastProblem is not null)
        {
            Log.Info($"Clipboard: {_backend?.Name} reads the clipboard again");
        }

        _lastProblem = problem;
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
        var kde = IsKde || Environment.GetEnvironmentVariable("KDE_FULL_SESSION") == "true";

        IBackend? Xclip() => x11 && Tools.Find("xclip") is { } path ? new XclipBackend(path) : null;
        IBackend? Xsel() => x11 && Tools.Find("xsel") is { } path ? new XselBackend(path) : null;
        IBackend? WlClipboard() => wayland && Tools.Find("wl-paste") is { } paste && Tools.Find("wl-copy") is { } copy ? new WlClipboardBackend(paste, copy) : null;
        IBackend? Klipper() => kde && Tools.Find("gdbus") is { } path ? new KlipperBackend(path) : null;

        // The desktop's own Wayland clipboard, where it lets background apps use it (not GNOME).
        if (WaylandBackend.TryCreate() is { } direct)
        {
            return direct;
        }

        return (wayland, gnome, kde) switch
        {
            // KDE on Wayland only shares the clipboard with X apps (xclip, xsel) while one has focus; its own
            // clipboard service always can.
            (true, false, true) => WlClipboard() ?? Klipper() ?? Xclip() ?? Xsel(),
            (true, false, false) => WlClipboard() ?? Xclip() ?? Xsel(),

            // X11, and GNOME on Wayland: GNOME doesn't let background apps use the Wayland clipboard, but shares
            // it with X apps.
            _ => Xclip() ?? Xsel() ?? WlClipboard() ?? Klipper(),
        };
    }

    private interface IBackend
    {
        string Name { get; }

        /// <summary>Why the last read failed, or null when it worked.</summary>
        string? LastProblem { get; }

        /// <summary>Can put copied files on the clipboard (for pasting in the file manager).</summary>
        bool CanWriteFiles { get; }

        /// <summary>Reports copied files as text made of file:// links, rather than as a list of files.</summary>
        bool ReportsFilesAsText { get; }

        Task<IReadOnlySet<string>> ListTypesAsync();

        Task<string?> ReadTextAsync();

        Task<byte[]?> ReadAsync(string type);

        Task WriteAsync(string type, byte[] data);
    }

    private abstract class ToolBackend(string tool) : IBackend
    {
        public abstract string Name { get; }

        public string? LastProblem { get; private set; }

        public virtual bool CanWriteFiles => true;

        public virtual bool ReportsFilesAsText => false;

        public abstract Task<IReadOnlySet<string>> ListTypesAsync();

        public abstract Task<string?> ReadTextAsync();

        public abstract Task<byte[]?> ReadAsync(string type);

        public abstract Task WriteAsync(string type, byte[] data);

        protected string Tool => tool;

        /// <summary>Runs the tool to read something. A failure is remembered unless <paramref name="normal"/> says it means "nothing there".</summary>
        protected async Task<byte[]?> Read(string[] args, Func<ToolResult, bool>? normal = null)
        {
            var result = await Tools.RunAsync(tool, args).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                LastProblem = null;
                return result.Output;
            }

            LastProblem = normal?.Invoke(result) == true ? null : $"{Path.GetFileName(tool)} {result.Problem}";
            return null;
        }
    }

    private sealed class XclipBackend(string tool) : ToolBackend(tool)
    {
        public override string Name => "xclip";

        public override async Task<IReadOnlySet<string>> ListTypesAsync() =>
            Lines(await Read(["-selection", "clipboard", "-o", "-t", "TARGETS"], NothingCopied).ConfigureAwait(false));

        public override async Task<string?> ReadTextAsync() =>
            Text(await Read(["-selection", "clipboard", "-o", "-t", "UTF8_STRING"], NothingCopied).ConfigureAwait(false));

        public override Task<byte[]?> ReadAsync(string type) => Read(["-selection", "clipboard", "-o", "-t", type], NothingCopied);

        public override Task WriteAsync(string type, byte[] data) =>
            Tools.RunAsync(Tool, ["-selection", "clipboard", "-i", "-t", type.Split(';')[0] == "text/plain" ? "UTF8_STRING" : type], data, captureOutput: false);

        // "Error: target ... not available": nothing (or no text) is copied.
        private static bool NothingCopied(ToolResult result) => result.Error?.Contains("not available", StringComparison.OrdinalIgnoreCase) == true;
    }

    private sealed class XselBackend(string tool) : ToolBackend(tool)
    {
        public override string Name => "xsel";

        public override bool CanWriteFiles => false;

        // xsel only handles text.
        public override Task<IReadOnlySet<string>> ListTypesAsync() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public override async Task<string?> ReadTextAsync() => Text(await Read(["--clipboard", "--output"]).ConfigureAwait(false));

        public override Task<byte[]?> ReadAsync(string type) => Task.FromResult<byte[]?>(null);

        public override Task WriteAsync(string type, byte[] data) =>
            type.StartsWith("text/plain", StringComparison.Ordinal)
                ? Tools.RunAsync(Tool, ["--clipboard", "--input"], data, captureOutput: false)
                : Task.CompletedTask;
    }

    private sealed class WlClipboardBackend(string paste, string copy) : ToolBackend(paste)
    {
        public override string Name => "wl-clipboard";

        public override async Task<IReadOnlySet<string>> ListTypesAsync() =>
            Lines(await Read(["--list-types"], NothingCopied).ConfigureAwait(false));

        public override async Task<string?> ReadTextAsync() =>
            Text(await Read(["--no-newline", "--type", "text/plain"], NothingCopied).ConfigureAwait(false));

        public override Task<byte[]?> ReadAsync(string type) => Read(["--no-newline", "--type", type], NothingCopied);

        public override Task WriteAsync(string type, byte[] data) =>
            Tools.RunAsync(copy, ["--type", type], data, captureOutput: false);

        // "Nothing is copied" / "No suitable type of content copied".
        private static bool NothingCopied(ToolResult result) =>
            result.Error is { } error && (error.Contains("Nothing is copied", StringComparison.OrdinalIgnoreCase) || error.Contains("No suitable type", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class KlipperBackend(string gdbus) : ToolBackend(gdbus)
    {
        public override string Name => "KDE clipboard (text, and files copied here)";

        // It takes text only, but reports files copied here as their file:// links.
        public override bool CanWriteFiles => false;

        public override bool ReportsFilesAsText => true;

        public override Task<IReadOnlySet<string>> ListTypesAsync() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public override async Task<string?> ReadTextAsync() =>
            ParseGdbusString(Text(await Read(Call("getClipboardContents")).ConfigureAwait(false)));

        public override Task<byte[]?> ReadAsync(string type) => Task.FromResult<byte[]?>(null);

        public override async Task WriteAsync(string type, byte[] data)
        {
            if (!type.StartsWith("text/plain", StringComparison.Ordinal))
            {
                return;
            }

            var literal = ToGVariantString(Encoding.UTF8.GetString(data));
            if (Encoding.UTF8.GetByteCount(literal) > MaxKlipperBytes)
            {
                throw new InvalidOperationException(
                    $"the text is too long for KDE's clipboard service ({data.Length / 1024} KB). Install wl-clipboard to share long texts.");
            }

            var result = await Tools.RunAsync(Tool, [.. Call("setClipboardContents"), literal]).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"gdbus {result.Problem}");
            }
        }

        private static string[] Call(string method) =>
            ["call", "--session", "--dest", "org.kde.klipper", "--object-path", "/klipper", "--method", "org.kde.klipper.klipper." + method];
    }

    /// <summary>The desktop's own clipboard, over Wayland (see <see cref="DataControlClient"/>).</summary>
    private sealed class WaylandBackend : IBackend, IDisposable
    {
        private const int MaxReadBytes = 64 * 1024 * 1024;
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);

        private readonly object _gate = new();
        private DataControlClient? _client;
        private DateTime _lastAttempt;

        private WaylandBackend(DataControlClient client)
        {
            Attach(client);
        }

        /// <summary>Something was copied (here, or put on the clipboard by Ready KVM).</summary>
        public event Action? Changed;

        public string Name => "Wayland clipboard";

        public string? LastProblem { get; private set; }

        public bool CanWriteFiles => true;

        public bool ReportsFilesAsText => false;

        /// <summary>Connects to the desktop's clipboard, or returns null if it isn't a Wayland desktop that allows it.</summary>
        public static WaylandBackend? TryCreate()
        {
            if (FindSocket() is not { } path)
            {
                return null;
            }

            try
            {
                var client = DataControlClient.Connect(path, ConnectTimeout);
                Log.Info($"Clipboard: connected to the desktop's clipboard ({client.Protocol})");
                return new WaylandBackend(client);
            }
            catch (Exception ex)
            {
                Log.Info($"Clipboard: can't use the desktop's Wayland clipboard directly: {ex.Message}");
                return null;
            }
        }

        /// <summary>Where the desktop's Wayland socket is, or null if there isn't one.</summary>
        internal static string? FindSocket()
        {
            var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            if (string.IsNullOrEmpty(display))
            {
                // A background service may have started before the desktop shared its settings: try the usual
                // name, unless this is an X11 desktop.
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                {
                    return null;
                }

                display = "wayland-0";
            }

            if (!display.StartsWith('/'))
            {
                var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                display = Path.Combine(string.IsNullOrEmpty(runtimeDir) ? $"/run/user/{Native.Libc.getuid()}" : runtimeDir, display);
            }

            return File.Exists(display) ? display : null;
        }

        /// <summary>Connects again if the connection to the desktop ended (tried every 10 seconds at most).</summary>
        public void Reconnect() => Client();

        public Task<IReadOnlySet<string>> ListTypesAsync() =>
            Task.FromResult<IReadOnlySet<string>>(Client()?.SelectionTypes().ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>());

        public async Task<string?> ReadTextAsync()
        {
            var types = Client()?.SelectionTypes() ?? [];
            foreach (var wanted in TextTypes)
            {
                if (types.FirstOrDefault(t => t.Equals(wanted, StringComparison.OrdinalIgnoreCase)) is { } type)
                {
                    return await ReadAsync(type).ConfigureAwait(false) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;
                }
            }

            return null;
        }

        public async Task<byte[]?> ReadAsync(string type)
        {
            if (Client() is not { } client)
            {
                return null;
            }

            try
            {
                var data = await client.ReceiveAsync(type, MaxReadBytes, ReadTimeout).ConfigureAwait(false);
                LastProblem = null;
                return data;
            }
            catch (Exception ex)
            {
                LastProblem = ex.Message;
                return null;
            }
        }

        public Task WriteAsync(string type, byte[] data)
        {
            Write([(type, data)]);
            return Task.CompletedTask;
        }

        public void Write(IReadOnlyList<(string Type, byte[] Data)> formats) =>
            (Client() ?? throw new IOException(LastProblem ?? "not connected to the desktop's clipboard")).SetSelection(formats);

        public void Dispose()
        {
            lock (_gate)
            {
                _client?.Dispose();
                _client = null;
            }
        }

        private DataControlClient? Client()
        {
            lock (_gate)
            {
                if (_client is { IsAlive: true })
                {
                    return _client;
                }

                if (_client is not null)
                {
                    LastProblem = _client.Problem;
                    _client.SelectionChanged -= OnChanged;
                    _client.Dispose();
                    _client = null;
                    Log.Warn($"Clipboard: lost the connection to the desktop's clipboard: {LastProblem}");
                }

                if (DateTime.UtcNow - _lastAttempt < RetryInterval)
                {
                    return null;
                }

                _lastAttempt = DateTime.UtcNow;
                try
                {
                    Attach(DataControlClient.Connect(FindSocket() ?? throw new IOException("the desktop's Wayland socket is gone"), ConnectTimeout));
                    LastProblem = null;
                    Log.Info("Clipboard: connected to the desktop's clipboard again");
                    return _client;
                }
                catch (Exception ex)
                {
                    LastProblem = $"can't connect to the desktop's clipboard: {ex.Message}";
                    return null;
                }
            }
        }

        private void Attach(DataControlClient client)
        {
            _client = client;
            _lastAttempt = DateTime.UtcNow;
            client.SelectionChanged += OnChanged;
        }

        private void OnChanged() => Changed?.Invoke();
    }

    private static IReadOnlySet<string> Lines(byte[]? output) =>
        output is null
            ? new HashSet<string>()
            : Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    private static string? Text(byte[]? output) => output is null ? null : Encoding.UTF8.GetString(output);
}
