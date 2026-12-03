using System.Security.Cryptography;
using System.Text;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Transfer;

namespace ReadyKvm.Core.Clipboard;

/// <summary>A snapshot of clipboard contents in the formats Ready KVM shares.</summary>
public sealed record ClipboardContent(string? Text, string? Rtf, string? Html, byte[]? Png, IReadOnlyList<string>? Files)
{
    public bool HasFiles => Files is { Count: > 0 };

    public bool IsEmpty => Text is null && Rtf is null && Html is null && Png is null && !HasFiles;

    /// <summary>Hash used to recognise content this PC just received, so it is not sent straight back.</summary>
    public string Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string tag, string? value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(tag));
            if (value is not null)
            {
                hash.AppendData(Encoding.UTF8.GetBytes(value));
            }
        }

        Add("t", Text);
        Add("f", Files is null ? null : string.Join("\n", Files));
        if (Png is not null)
        {
            hash.AppendData(Png);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

/// <summary>Reads and writes the OS clipboard (implemented by the UI layer, which owns the STA thread).</summary>
public interface IClipboardPlatform
{
    event Action? Changed;

    /// <summary>False when this PC's clipboard only takes text: files copied elsewhere aren't downloaded then.</summary>
    bool CanHoldFiles => true;

    Task<ClipboardContent?> ReadAsync();

    Task WriteAsync(ClipboardContent content);
}

/// <summary>
/// Keeps clipboards in sync. Text, rich text and images are pushed to every connected PC as soon as they are
/// copied. Copied files are announced, and each PC downloads them only when the pointer arrives on it, so
/// files are never copied to PCs where they will not be pasted.
/// </summary>
public sealed class ClipboardCoordinator
{
    private const int MaxTextChars = 8 * 1024 * 1024;
    private const int MaxImageBytes = 24 * 1024 * 1024;
    private const int MaxOfferedEntries = 50_000;

    private readonly IClipboardPlatform _platform;
    private readonly PeerManager _peers;
    private readonly FileTransferService _files;
    private readonly SettingsStore _settings;
    private readonly Func<bool> _isCursorHere;
    private readonly string _stagingRoot;
    private readonly object _gate = new();
    private string? _lastFingerprint;
    private PendingFiles? _pending;

    public ClipboardCoordinator(
        IClipboardPlatform platform,
        PeerManager peers,
        FileTransferService files,
        SettingsStore settings,
        Func<bool> isCursorHere,
        string stagingRoot)
    {
        _platform = platform;
        _peers = peers;
        _files = files;
        _settings = settings;
        _isCursorHere = isCursorHere;
        _stagingRoot = stagingRoot;
    }

    public void Start() => _platform.Changed += () => _ = HandleLocalChangeAsync();

    public void HandleMessage(Peer from, IMessage message)
    {
        var s = _settings.Current;
        if (!s.ShareClipboard)
        {
            return;
        }

        switch (message)
        {
            case ClipboardDataMessage data:
            {
                var content = new ClipboardContent(
                    s.ShareClipboardText ? data.Text : null,
                    s.ShareClipboardText ? data.Rtf : null,
                    s.ShareClipboardText ? data.Html : null,
                    s.ShareClipboardImages ? data.Png : null,
                    null);
                if (content.IsEmpty)
                {
                    return;
                }

                lock (_gate)
                {
                    _lastFingerprint = content.Fingerprint();
                    _pending = null;
                }

                _ = WriteAsync(content, $"clipboard from {from.Name}");
                break;
            }

            case ClipboardFilesMessage offer:
            {
                if (!s.ShareClipboardFiles || offer.Files.Entries.Count == 0)
                {
                    return;
                }

                if (!_platform.CanHoldFiles)
                {
                    Log.Info($"Files copied on {from.Name} can't go on this PC's clipboard, which only takes text. Drag them here instead.");
                    lock (_gate)
                    {
                        _pending = null;
                    }

                    return;
                }

                if (offer.Files.TotalBytes > (long)s.MaxClipboardFilesMb * 1024 * 1024)
                {
                    Log.Info($"Skipping copied files from {from.Name}: {offer.Files.TotalBytes / 1048576} MB is over the clipboard limit");
                    return;
                }

                lock (_gate)
                {
                    _pending = new PendingFiles(offer.OfferId, from.Id, offer.Files);
                }

                if (_isCursorHere())
                {
                    _ = FetchPendingAsync();
                }

                break;
            }
        }
    }

    /// <summary>The pointer arrived on this PC: fetch copied files from another PC, if any.</summary>
    public void OnCursorArrived() => _ = FetchPendingAsync();

    private async Task HandleLocalChangeAsync()
    {
        var s = _settings.Current;
        if (!s.ShareClipboard)
        {
            return;
        }

        ClipboardContent? content;
        try
        {
            await Task.Delay(60).ConfigureAwait(false); // let the source app finish writing all formats
            content = await _platform.ReadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the clipboard: {ex.Message}");
            return;
        }

        if (content is null || content.IsEmpty)
        {
            return;
        }

        var fingerprint = content.Fingerprint();
        lock (_gate)
        {
            if (fingerprint == _lastFingerprint)
            {
                return; // this is what we just received from another PC
            }

            _lastFingerprint = fingerprint;
            _pending = null;
        }

        var timestamp = DateTime.UtcNow.Ticks;
        if (content.HasFiles)
        {
            if (!s.ShareClipboardFiles)
            {
                return;
            }

            var offerId = Guid.NewGuid();
            var manifest = _files.RegisterOffer(offerId, content.Files!);
            if (manifest.Entries.Count == 0)
            {
                return;
            }

            if (manifest.Entries.Count > MaxOfferedEntries || manifest.TotalBytes > (long)s.MaxClipboardFilesMb * 1024 * 1024)
            {
                Log.Info($"Copied files not shared: {manifest.Describe()} is over the clipboard size limit");
                return;
            }

            _peers.Broadcast(new ClipboardFilesMessage(offerId, timestamp, manifest));
            Log.Info($"Copied files offered to other PCs: {manifest.Describe()}");
            return;
        }

        var text = s.ShareClipboardText && content.Text is { Length: <= MaxTextChars } ? content.Text : null;
        var rtf = s.ShareClipboardText && content.Rtf is { Length: <= MaxTextChars } ? content.Rtf : null;
        var html = s.ShareClipboardText && content.Html is { Length: <= MaxTextChars } ? content.Html : null;
        var png = s.ShareClipboardImages && content.Png is { Length: <= MaxImageBytes } ? content.Png : null;
        if (text is null && rtf is null && html is null && png is null)
        {
            return;
        }

        _peers.Broadcast(new ClipboardDataMessage(timestamp, text, rtf, html, png));
        var connected = _peers.Peers.Count(p => p.IsConnected);
        var what = text is not null ? "text" : png is not null ? "an image" : "rich text";
        Log.Info(connected == 0
            ? $"Copied {what}, but no other PC is connected to share it with"
            : $"Copied {what} shared with {connected} other PC{(connected == 1 ? string.Empty : "s")}");
    }

    private async Task FetchPendingAsync()
    {
        PendingFiles pending;
        lock (_gate)
        {
            if (_pending is null || _pending.Fetching)
            {
                return;
            }

            pending = _pending;
            pending.Fetching = true;
        }

        try
        {
            var directory = Path.Combine(_stagingRoot, "clipboard", pending.OfferId.ToString("N"));
            var result = await _files.DownloadAsync(
                pending.Source, pending.OfferId, pending.Files.TotalBytes, directory, null, CancellationToken.None).ConfigureAwait(false);
            var content = new ClipboardContent(null, null, null, null, result.TopLevelPaths);
            lock (_gate)
            {
                if (!ReferenceEquals(_pending, pending))
                {
                    return; // something newer was copied meanwhile
                }

                _pending = null;
                _lastFingerprint = content.Fingerprint();
            }

            await WriteAsync(content, $"copied files ({pending.Files.Describe()})").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Fetching copied files failed: {ex.Message}");
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending))
                {
                    _pending = null;
                }
            }
        }
    }

    private async Task WriteAsync(ClipboardContent content, string description)
    {
        try
        {
            await _platform.WriteAsync(content).ConfigureAwait(false);
            Log.Info($"Clipboard updated with {description}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the clipboard: {ex.Message}");
        }
    }

    private sealed class PendingFiles(Guid offerId, Guid source, FileManifest files)
    {
        public Guid OfferId { get; } = offerId;

        public Guid Source { get; } = source;

        public FileManifest Files { get; } = files;

        public bool Fetching { get; set; }
    }
}
