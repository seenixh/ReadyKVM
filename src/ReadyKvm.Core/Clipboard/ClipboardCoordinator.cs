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
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The program it was copied in asks that it isn't passed on (password managers do that).</summary>
    public bool IsPrivate { get; init; }

    public bool HasFiles => Files is { Count: > 0 };

    public bool IsEmpty => Text is null && Rtf is null && Html is null && Png is null && !HasFiles;

    /// <summary>The picture if it really is one: some programs put an empty or broken one on the clipboard.</summary>
    public static byte[]? ValidPng(byte[]? png) => png is not null && png.AsSpan().StartsWith(PngSignature) ? png : null;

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

/// <summary>Reads and writes the OS clipboard.</summary>
public interface IClipboardPlatform
{
    event Action? Changed;

    /// <summary>False when this PC's clipboard only takes text: files copied elsewhere aren't downloaded then.</summary>
    bool CanHoldFiles => true;

    /// <summary>What's on the clipboard; null if there's nothing to share, or it's what <see cref="WriteAsync"/> put there.</summary>
    Task<ClipboardContent?> ReadAsync();

    Task WriteAsync(ClipboardContent content);
}

/// <summary>Copied files on their way to this PC's clipboard.</summary>
/// <param name="SourceName">The PC they come from.</param>
/// <param name="What">What was copied, such as "photo.jpg" or "3 items".</param>
/// <param name="Progress">From 0 to 1.</param>
/// <param name="Done">It's over: they're on the clipboard, or it failed or was canceled.</param>
public sealed record ClipboardTransfer(string SourceName, string What, long TotalBytes, double Progress, bool Done);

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

    /// <summary>
    /// How long the clipboard has to be left alone before a copy is read (so the program copying can finish writing
    /// it, and several copies in a row become one), and the longest that can take.
    /// </summary>
    private const int SettleMs = 60, MaxSettleMs = 500;

    /// <summary>
    /// How long older received content is still recognised. When several copies arrive in a row, reading the clipboard
    /// can come up with one before the last; sending it back would undo the newest copy on the other PCs.
    /// </summary>
    private const long RecentMs = 3_000;

    private const long NoticeEveryMs = 20_000;

    private readonly IClipboardPlatform _platform;
    private readonly Action<IMessage> _broadcast;
    private readonly Func<int> _connected;
    private readonly FileTransferService _files;
    private readonly SettingsStore _settings;
    private readonly Func<bool> _isCursorHere;
    private readonly string _stagingRoot;
    private readonly Action<string, string>? _notify;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly List<(string Fingerprint, long Ticks)> _recent = new();
    private string? _lastFingerprint;
    private PendingFiles? _pending;
    private long _content; // counts what's been copied or received, so only the newest is written
    private long _changedTicks;
    private bool _handling, _changedAgain;
    private long _lastNoticeTicks = -NoticeEveryMs;

    public ClipboardCoordinator(
        IClipboardPlatform platform,
        PeerManager peers,
        FileTransferService files,
        SettingsStore settings,
        Func<bool> isCursorHere,
        string stagingRoot,
        Action<string, string>? notify = null)
        : this(platform, peers.Broadcast, () => peers.Peers.Count(p => p.IsConnected), files, settings, isCursorHere, stagingRoot, notify)
    {
    }

    internal ClipboardCoordinator(
        IClipboardPlatform platform,
        Action<IMessage> broadcast,
        Func<int> connected,
        FileTransferService files,
        SettingsStore settings,
        Func<bool> isCursorHere,
        string stagingRoot,
        Action<string, string>? notify = null)
    {
        _platform = platform;
        _broadcast = broadcast;
        _connected = connected;
        _files = files;
        _settings = settings;
        _isCursorHere = isCursorHere;
        _stagingRoot = stagingRoot;
        _notify = notify;
    }

    /// <summary>Copied files are being fetched (or that just ended). Raised often, from any thread.</summary>
    public event Action<ClipboardTransfer>? TransferChanged;

    public void Start() => _platform.Changed += OnPlatformChanged;

    public void HandleMessage(Peer from, IMessage message) => HandleMessage(from.Id, from.Name, message);

    internal void HandleMessage(Guid from, string fromName, IMessage message)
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
                    s.ShareClipboardImages ? ClipboardContent.ValidPng(data.Png) : null,
                    null);
                if (content.IsEmpty)
                {
                    return;
                }

                long number;
                lock (_gate)
                {
                    RememberLocked(content.Fingerprint());
                    ReplacePendingLocked(null);
                    number = ++_content;
                }

                _ = WriteAsync(content, number, $"clipboard from {fromName}");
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
                    Log.Info($"Files copied on {fromName} can't go on this PC's clipboard, which only takes text. Drag them here instead.");
                    lock (_gate)
                    {
                        ReplacePendingLocked(null);
                    }

                    return;
                }

                if (offer.Files.TotalBytes > (long)s.MaxClipboardFilesMb * 1024 * 1024)
                {
                    lock (_gate)
                    {
                        ReplacePendingLocked(null);
                    }

                    Log.Info($"Skipping copied files from {fromName}: {offer.Files.TotalBytes / 1048576} MB is over the clipboard limit");
                    Notify("Copied files are too big",
                        $"The files copied on {fromName} are {Size(offer.Files.TotalBytes)}, over this PC's limit of {s.MaxClipboardFilesMb:N0} MB for copied files. Drag them here instead, or raise the limit under Clipboard & files.");
                    return;
                }

                lock (_gate)
                {
                    ReplacePendingLocked(new PendingFiles(offer.OfferId, from, fromName, offer.Files));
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

    /// <summary>Stops fetching copied files.</summary>
    public void CancelTransfer()
    {
        lock (_gate)
        {
            ReplacePendingLocked(null);
        }
    }

    /// <summary>
    /// The clipboard changed. Programs often change it several times in a row: it's read once, when it has settled,
    /// and never twice at the same time, so copies are always sent in the order they were made.
    /// </summary>
    private void OnPlatformChanged()
    {
        lock (_gate)
        {
            _changedTicks = Environment.TickCount64;
            _changedAgain = true;
            if (_handling)
            {
                return;
            }

            _handling = true;
        }

        _ = Task.Run(HandleChangesAsync);
    }

    private async Task HandleChangesAsync()
    {
        while (true)
        {
            var started = Environment.TickCount64;
            while (true)
            {
                var now = Environment.TickCount64;
                var due = Math.Min(Volatile.Read(ref _changedTicks) + SettleMs, started + MaxSettleMs);
                if (now >= due)
                {
                    break;
                }

                await Task.Delay((int)(due - now)).ConfigureAwait(false);
            }

            lock (_gate)
            {
                _changedAgain = false;
            }

            try
            {
                await HandleLocalChangeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Sharing the clipboard failed", ex);
            }

            lock (_gate)
            {
                if (!_changedAgain)
                {
                    _handling = false;
                    return;
                }
            }
        }
    }

    private async Task HandleLocalChangeAsync()
    {
        var s = _settings.Current;
        if (!s.ShareClipboard)
        {
            return;
        }

        long before;
        lock (_gate)
        {
            before = _content;
        }

        ClipboardContent? content;
        try
        {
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
            // This is what we just received from another PC, or something newer arrived while it was being read
            if (IsReceivedLocked(fingerprint) || before != _content)
            {
                return;
            }

            _lastFingerprint = fingerprint;
            _recent.Clear();
            _content++;
            ReplacePendingLocked(null);
        }

        if (content.IsPrivate && s.KeepPrivateCopies)
        {
            Log.Info("A copy marked as private (as password managers do) stays on this PC");
            return;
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
            if (manifest.Skipped.Count > 0)
            {
                Notify("Some files weren't copied", FileTransferService.DescribeSkipped(manifest.Skipped, manifest.Entries.Count > 0));
            }

            if (manifest.Entries.Count == 0)
            {
                return;
            }

            if (manifest.Entries.Count > MaxOfferedEntries || manifest.TotalBytes > (long)s.MaxClipboardFilesMb * 1024 * 1024)
            {
                Log.Info($"Copied files not shared: {manifest.Summary} is over the clipboard limit");
                if (_connected() > 0)
                {
                    Notify("Too big to paste on your other PCs",
                        manifest.Entries.Count > MaxOfferedEntries
                            ? $"You copied {manifest.FileCount:N0} files; up to {MaxOfferedEntries:N0} can be pasted on another PC. Drag them there instead."
                            : $"You copied {Size(manifest.TotalBytes)}, over the limit of {s.MaxClipboardFilesMb:N0} MB for copied files. Drag them there instead, or raise the limit under Clipboard & files.");
                }

                return;
            }

            _broadcast(new ClipboardFilesMessage(offerId, timestamp, manifest));
            Log.Info($"Copied files offered to other PCs: {manifest.Summary}");
            return;
        }

        var picture = ClipboardContent.ValidPng(content.Png);
        var text = s.ShareClipboardText && content.Text is { Length: <= MaxTextChars } ? content.Text : null;
        var rtf = s.ShareClipboardText && content.Rtf is { Length: <= MaxTextChars } ? content.Rtf : null;
        var html = s.ShareClipboardText && content.Html is { Length: <= MaxTextChars } ? content.Html : null;
        var png = s.ShareClipboardImages && picture is { Length: <= MaxImageBytes } ? picture : null;
        if (text is null && rtf is null && html is null && png is null)
        {
            var tooBig = (s.ShareClipboardText && content.Text is { Length: > MaxTextChars })
                || (s.ShareClipboardImages && picture is { Length: > MaxImageBytes });
            if (tooBig && _connected() > 0)
            {
                var isPicture = picture is { Length: > MaxImageBytes };
                Log.Info($"A copied {(isPicture ? "picture" : "text")} is too big to share");
                Notify("Too big to paste on your other PCs", isPicture
                    ? $"The picture you copied is {Size(picture!.Length)}; up to {MaxImageBytes / 1048576} MB can be shared. Save it as a file and drag it there instead."
                    : "The text you copied is too long to share. Save it as a file and drag it there instead.");
            }

            return;
        }

        _broadcast(new ClipboardDataMessage(timestamp, text, rtf, html, png));
        var connected = _connected();
        var what = text is not null ? "text" : png is not null ? "an image" : "rich text";
        Log.Info(connected == 0
            ? $"Copied {what}, but no other PC is connected to share it with"
            : $"Copied {what} shared with {connected} other PC{(connected == 1 ? string.Empty : "s")}");
    }

    private async Task FetchPendingAsync()
    {
        PendingFiles pending;
        long number;
        lock (_gate)
        {
            if (_pending is null || _pending.Fetching)
            {
                return;
            }

            pending = _pending;
            pending.Fetching = true;
            number = _content;
        }

        var directory = Path.Combine(_stagingRoot, "clipboard", pending.OfferId.ToString("N"));
        var ct = pending.Cancel.Token;
        ClipboardTransfer Transfer(double progress, bool done) =>
            new(pending.SourceName, pending.Files.Describe(), pending.Files.TotalBytes, progress, done);
        var complete = false;
        try
        {
            TransferChanged?.Invoke(Transfer(0, false));
            var progress = new ActionProgress(p => TransferChanged?.Invoke(Transfer(p, false)));
            var result = await _files.DownloadAsync(
                pending.Source, pending.OfferId, pending.Files.TotalBytes, directory, progress, ct).ConfigureAwait(false);
            var content = new ClipboardContent(null, null, null, null, result.TopLevelPaths);
            lock (_gate)
            {
                if (!ReferenceEquals(_pending, pending))
                {
                    return; // something newer was copied meanwhile
                }

                _pending = null;
                RememberLocked(content.Fingerprint());
            }

            complete = true;
            await WriteAsync(content, number, $"copied files ({pending.Files.Summary}) from {pending.SourceName}").ConfigureAwait(false);
            if (result.Skipped.Count > 0)
            {
                Notify("Some files weren't copied", FileTransferService.DescribeSkipped(result.Skipped, result.TopLevelPaths.Count > 0));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log.Info("Fetching copied files was canceled");
        }
        catch (Exception ex)
        {
            Log.Warn($"Fetching copied files failed: {Log.Reason(ex)}");
            Notify("Copied files didn't arrive", $"{pending.Files.Describe()} from {pending.SourceName} couldn't be copied: {ex.Message}");
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending))
                {
                    _pending = null;
                }
            }
        }
        finally
        {
            TransferChanged?.Invoke(Transfer(complete ? 1 : 0, true));
            if (!complete)
            {
                FileTransferService.TryDeleteDirectory(directory);
            }
        }
    }

    /// <summary>
    /// Writes received content, one after the other. When more arrives (or something is copied here) before it's this
    /// one's turn, it's left out: only the newest belongs on the clipboard.
    /// </summary>
    private async Task WriteAsync(ClipboardContent content, long number, string description)
    {
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (number != _content)
                {
                    return;
                }
            }

            await _platform.WriteAsync(content).ConfigureAwait(false);
            Log.Info($"Clipboard updated with {description}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the clipboard: {ex.Message}");
        }
        finally
        {
            _writing.Release();
        }
    }

    private void RememberLocked(string fingerprint)
    {
        var now = Environment.TickCount64;
        _recent.RemoveAll(r => now - r.Ticks > RecentMs);
        if (_lastFingerprint is not null)
        {
            _recent.Add((_lastFingerprint, now));
        }

        _lastFingerprint = fingerprint;
    }

    private bool IsReceivedLocked(string fingerprint)
    {
        var now = Environment.TickCount64;
        return fingerprint == _lastFingerprint || _recent.Any(r => r.Fingerprint == fingerprint && now - r.Ticks <= RecentMs);
    }

    /// <summary>Something newer was copied: files still on their way for an older copy aren't needed any more.</summary>
    private void ReplacePendingLocked(PendingFiles? next)
    {
        var old = _pending;
        _pending = next;
        if (old is { Fetching: true })
        {
            // (Not from inside the lock: canceling runs the transfer's clean-up)
            ThreadPool.QueueUserWorkItem(_ => old.Cancel.Cancel());
        }
    }

    private void Notify(string title, string message)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (now - _lastNoticeTicks < NoticeEveryMs)
            {
                return;
            }

            _lastNoticeTicks = now;
        }

        _notify?.Invoke(title, message);
    }

    /// <summary>"840 KB", "12 MB" or "1.4 GB".</summary>
    internal static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{Math.Max(1, (bytes + 1023) / 1024)} KB",
    };

    private sealed class ActionProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class PendingFiles(Guid offerId, Guid source, string sourceName, FileManifest files)
    {
        public Guid OfferId { get; } = offerId;

        public Guid Source { get; } = source;

        public string SourceName { get; } = sourceName;

        public FileManifest Files { get; } = files;

        public CancellationTokenSource Cancel { get; } = new();

        public bool Fetching { get; set; }
    }
}
