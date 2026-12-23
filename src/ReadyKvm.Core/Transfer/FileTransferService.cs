using System.Collections.Concurrent;
using System.Threading.Channels;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Transfer;

/// <summary>Result of a completed download: the top-level files/folders now on disk.</summary>
/// <param name="Skipped">Files the other PC couldn't read, which were left out.</param>
public sealed record DownloadResult(string Directory, IReadOnlyList<string> TopLevelPaths, IReadOnlyList<string> Skipped);

/// <summary>
/// Pull-based file transfer between connected PCs. A PC registers an "offer" (files it is willing to send,
/// e.g. files copied to the clipboard or dragged across a screen edge); another PC requests it by id.
/// Only explicitly offered files can be requested.
/// </summary>
public sealed class FileTransferService
{
    private const int ChunkSize = 64 * 1024;
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromHours(2);

    private readonly Func<Guid, IMessage, CancellationToken, ValueTask<bool>> _sendBulk;
    private readonly Func<Guid, IMessage, bool> _send;
    private readonly ConcurrentDictionary<Guid, Offer> _offers = new();
    private readonly ConcurrentDictionary<Guid, Download> _downloads = new();
    private readonly ConcurrentDictionary<Guid, (Guid To, CancellationTokenSource Cancel)> _uploads = new();

    public FileTransferService(PeerManager peers)
        : this(peers.Send, peers.SendBulkAsync)
    {
    }

    internal FileTransferService(Func<Guid, IMessage, bool> send, Func<Guid, IMessage, CancellationToken, ValueTask<bool>> sendBulk)
    {
        _send = send;
        _sendBulk = sendBulk;
    }

    /// <summary>Files are being copied to or from another PC right now.</summary>
    public bool IsBusy => !_downloads.IsEmpty || !_uploads.IsEmpty;

    /// <summary>
    /// Makes files available for download and returns their manifest. What can't be read (a folder that's off limits, for
    /// example) is left out and listed in <see cref="FileManifest.Skipped"/>; everything else is still offered.
    /// </summary>
    public FileManifest RegisterOffer(Guid offerId, IReadOnlyList<string> paths)
    {
        PruneOffers();
        var files = new List<(FileEntry Entry, string? FullPath)>();
        var skipped = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    files.Add((new FileEntry(info.Name, info.Length, false), info.FullName));
                }
                else if (Directory.Exists(path))
                {
                    var folder = new DirectoryInfo(path);
                    AddDirectory(files, skipped, folder, folder.Name);
                }
                else
                {
                    skipped.Add(Path.GetFileName(path.TrimEnd('/', '\\')));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(Path.GetFileName(path.TrimEnd('/', '\\')));
                Log.Warn($"Something that was copied can't be read: {ex.GetType().Name}");
            }
        }

        if (skipped.Count > 0)
        {
            Log.Warn($"{skipped.Count} of the files or folders to copy couldn't be read and are left out");
        }

        var manifest = new FileManifest(files.Select(f => f.Entry).ToList()) { Skipped = skipped };
        _offers[offerId] = new Offer(files, DateTime.UtcNow);
        return manifest;
    }

    /// <summary>What to tell the user about files that were left out.</summary>
    /// <param name="othersCopied">Whether there was anything else to copy.</param>
    public static string DescribeSkipped(IReadOnlyList<string> skipped, bool othersCopied)
    {
        var names = string.Join(", ", skipped.Take(3));
        var more = skipped.Count > 3 ? $" and {skipped.Count - 3} more" : string.Empty;
        return (skipped.Count == 1, othersCopied) switch
        {
            (true, true) => $"{names} couldn't be read, so it was left out. The rest was copied.",
            (true, false) => $"{names} couldn't be read, so nothing was copied.",
            (false, true) => $"{skipped.Count} files or folders couldn't be read, so they were left out: {names}{more}. The rest was copied.",
            (false, false) => $"{skipped.Count} files or folders couldn't be read, so nothing was copied: {names}{more}.",
        };
    }

    /// <summary>Removes the folder of a copy that didn't work out. Best effort.</summary>
    internal static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned up when Ready KVM starts, a day later.
        }
    }

    /// <summary>Downloads an offer from another PC into <paramref name="destination"/>.</summary>
    public async Task<DownloadResult> DownloadAsync(
        Guid sourcePeer, Guid offerId, long expectedBytes, string destination, IProgress<double>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destination);
        var transferId = Guid.NewGuid();
        var download = new Download(sourcePeer, Path.GetFullPath(destination), expectedBytes, progress);
        _downloads[transferId] = download;
        using var registration = ct.Register(() =>
        {
            _send(sourcePeer, new FileCancelMessage(transferId));
            download.Fail(new OperationCanceledException(ct));
        });

        try
        {
            if (!_send(sourcePeer, new FileRequestMessage(transferId, offerId, TakesPartial: true)))
            {
                throw new IOException("The other PC is not connected.");
            }

            await download.Completion.Task.ConfigureAwait(false);
            return new DownloadResult(
                download.Root,
                download.TopLevel.Select(n => Path.Combine(download.Root, n)).ToList(),
                download.Skipped);
        }
        catch
        {
            // It failed here (a full disk, for example): the other PC needn't send the rest.
            _send(sourcePeer, new FileCancelMessage(transferId));
            throw;
        }
        finally
        {
            _downloads.TryRemove(transferId, out _);
            await download.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Handles transfer messages from a connected PC.</summary>
    public void HandleMessage(Guid from, IMessage message)
    {
        switch (message)
        {
            case FileRequestMessage request:
                _ = Task.Run(() => ServeAsync(from, request));
                break;
            case FileCancelMessage cancel:
                // (Only the PC the files are going to can cancel sending them)
                if (_uploads.TryGetValue(cancel.TransferId, out var upload) && upload.To == from)
                {
                    try
                    {
                        upload.Cancel.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // It just finished.
                    }
                }

                break;
            case FileHeaderMessage header when Owned(from, header.TransferId, out var download):
                download.Add(header);
                break;
            case FileChunkMessage chunk when Owned(from, chunk.TransferId, out var download):
                download.Add(chunk);
                break;
            case FileDoneMessage done when Owned(from, done.TransferId, out var download):
                download.Add(done);
                break;
            case FileErrorMessage error when Owned(from, error.TransferId, out var download):
                download.Fail(Log.NamesFile(new IOException(error.Error), "the other PC couldn't send them"));
                break;
        }
    }

    /// <summary>Fails downloads coming from a PC that disconnected, and stops sending files to it.</summary>
    public void OnPeerDisconnected(Guid peerId)
    {
        foreach (var download in _downloads.Values.Where(d => d.Source == peerId))
        {
            download.Fail(new IOException("The other PC disconnected."));
        }

        foreach (var upload in _uploads.Values.Where(u => u.To == peerId))
        {
            try
            {
                upload.Cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It just finished.
            }
        }
    }

    /// <summary>Validates a relative path from another PC and resolves it inside <paramref name="root"/>.</summary>
    public static string ResolveSafePath(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > 1024)
        {
            throw new InvalidDataException("Invalid file name.");
        }

        var parts = relativePath.Split('/', '\\');
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(invalid) >= 0 || part.EndsWith(' ') || part.EndsWith('.'))
            {
                throw Log.NamesFile(new InvalidDataException($"Unsafe file name \"{relativePath}\"."), "a file has an unsafe name");
            }
        }

        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw Log.NamesFile(new InvalidDataException($"Unsafe file name \"{relativePath}\"."), "a file has an unsafe name");
        }

        return full;
    }

    private bool Owned(Guid from, Guid transferId, out Download download)
    {
        if (_downloads.TryGetValue(transferId, out download!) && download.Source == from)
        {
            return true;
        }

        download = null!;
        return false;
    }

    private async Task ServeAsync(Guid to, FileRequestMessage request)
    {
        if (!_offers.TryGetValue(request.OfferId, out var offer))
        {
            _send(to, new FileErrorMessage(request.TransferId, "Those files are no longer available."));
            return;
        }

        using var cts = new CancellationTokenSource();
        _uploads[request.TransferId] = (to, cts);
        var skipped = new List<string>();
        try
        {
            var buffer = new byte[ChunkSize];
            for (var i = 0; i < offer.Files.Count; i++)
            {
                var (entry, fullPath) = offer.Files[i];
                if (entry.IsDirectory || fullPath is null)
                {
                    if (!await _sendBulk(to, new FileHeaderMessage(request.TransferId, i, entry.RelativePath, 0, true), cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                // The file may have changed since it was copied (a log that is still being written, for example).
                // Send a snapshot of exactly the size it has now, and announce that size.
                FileStream stream;
                try
                {
                    stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ChunkSize, useAsync: true);
                }
                catch (Exception ex) when (request.TakesPartial && offer.Files.Count > 1 && (ex is IOException or UnauthorizedAccessException))
                {
                    // One file that's in use or off limits (or gone by now) doesn't stop the others.
                    skipped.Add(entry.RelativePath);
                    Log.Warn($"A file to send can't be opened ({ex.GetType().Name}); it's left out");
                    continue;
                }

                await using (stream)
                {
                    var remaining = stream.Length;
                    var header = new FileHeaderMessage(request.TransferId, i, entry.RelativePath, remaining, false, ModifiedTicks(fullPath));
                    if (!await _sendBulk(to, header, cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    while (remaining > 0)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cts.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            throw Log.NamesFile(new IOException($"{entry.RelativePath} got shorter while it was being sent."), "a file got shorter while it was being sent");
                        }

                        remaining -= read;
                        if (!await _sendBulk(to, new FileChunkMessage(request.TransferId, i, buffer[..read]), cts.Token).ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                }
            }

            await _sendBulk(to, new FileDoneMessage(request.TransferId, skipped), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("Sending files failed", ex);
            _send(to, new FileErrorMessage(request.TransferId, $"Could not read the files: {ex.Message}"));
        }
        finally
        {
            _uploads.TryRemove(request.TransferId, out _);
        }
    }

    private static long ModifiedTicks(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Adds a folder with everything in it. A folder or file that can't be read is left out (and listed in
    /// <paramref name="skipped"/>) without giving up on the rest.
    /// </summary>
    private static void AddDirectory(List<(FileEntry, string?)> files, List<string> skipped, DirectoryInfo dir, string relative)
    {
        var before = files.Count;
        List<FileSystemInfo> contents = new();
        try
        {
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                contents.Add(item);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add(relative);
            if (contents.Count == 0)
            {
                return;
            }
        }

        foreach (var file in contents.OfType<FileInfo>())
        {
            try
            {
                if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
                {
                    continue;
                }

                files.Add((new FileEntry($"{relative}/{file.Name}", file.Length, false), file.FullName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{relative}/{file.Name}");
            }
        }

        foreach (var sub in contents.OfType<DirectoryInfo>())
        {
            if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            AddDirectory(files, skipped, sub, $"{relative}/{sub.Name}");
        }

        if (files.Count == before)
        {
            files.Add((new FileEntry(relative, 0, true), null));
        }
    }

    private void PruneOffers()
    {
        foreach (var (id, offer) in _offers)
        {
            if (DateTime.UtcNow - offer.Created > OfferLifetime)
            {
                _offers.TryRemove(id, out _);
            }
        }
    }

    private sealed record Offer(List<(FileEntry Entry, string? FullPath)> Files, DateTime Created);

    /// <summary>
    /// Files being received. The network thread only queues what arrives; a task of its own writes it to disk, so a slow
    /// disk (or a virus scanner looking at each file) doesn't hold up the mouse and keyboard on the same connection.
    /// </summary>
    private sealed class Download
    {
        /// <summary>How much may wait to be written (in chunks of 64 KB: 64 MB). Beyond that, the sender has to wait.</summary>
        private const int MaxQueued = 1024;

        private readonly IProgress<double>? _progress;
        private readonly HashSet<string> _topLevel = new(StringComparer.OrdinalIgnoreCase);
        private readonly long _totalHint;
        private readonly Channel<IMessage> _queue = Channel.CreateBounded<IMessage>(new BoundedChannelOptions(MaxQueued) { SingleReader = true });
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _writer;
        private FileStream? _current;
        private string? _currentPath;
        private int _currentIndex = -1;
        private long _currentModified;
        private long _expected;
        private long _received;
        private double _reported = -1;

        public Download(Guid source, string root, long totalBytes, IProgress<double>? progress)
        {
            Source = source;
            Root = root;
            _totalHint = totalBytes;
            _progress = progress;
            _writer = Task.Run(WriteAsync);
        }

        public Guid Source { get; }

        public string Root { get; }

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerable<string> TopLevel => _topLevel;

        public IReadOnlyList<string> Skipped { get; private set; } = Array.Empty<string>();

        /// <summary>Queues what arrived. Called by the network thread, which waits only if the disk is far behind.</summary>
        public void Add(IMessage message)
        {
            if (_queue.Writer.TryWrite(message) || Completion.Task.IsCompleted)
            {
                return;
            }

            try
            {
                _queue.Writer.WriteAsync(message, _stop.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
            {
                // It failed or was canceled meanwhile.
            }
        }

        public void Fail(Exception ex)
        {
            Completion.TrySetException(ex);
            _stop.Cancel();
        }

        /// <summary>Stops writing and waits until the file being written is closed.</summary>
        public async Task StopAsync()
        {
            _queue.Writer.TryComplete();
            _stop.Cancel();
            await _writer.ConfigureAwait(false);
        }

        private async Task WriteAsync()
        {
            try
            {
                await foreach (var message in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                {
                    switch (message)
                    {
                        case FileHeaderMessage header:
                            BeginEntry(header);
                            break;
                        case FileChunkMessage chunk:
                            Write(chunk);
                            break;
                        case FileDoneMessage done:
                            FinishCurrent();
                            Skipped = done.Skipped ?? Array.Empty<string>();
                            _progress?.Report(1.0);
                            Completion.TrySetResult();
                            return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Canceled, or the other PC disconnected.
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
            finally
            {
                CloseCurrent();
            }
        }

        private void BeginEntry(FileHeaderMessage header)
        {
            FinishCurrent();
            var path = ResolveSafePath(Root, header.RelativePath);
            _topLevel.Add(header.RelativePath.Split('/', '\\')[0]);
            if (header.IsDirectory)
            {
                Directory.CreateDirectory(path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _current = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
            _currentPath = path;
            _currentIndex = header.Index;
            _currentModified = header.ModifiedUtcTicks;
            _expected = header.Size;
        }

        private void Write(FileChunkMessage chunk)
        {
            if (_current is null || chunk.Index != _currentIndex)
            {
                return;
            }

            _current.Write(chunk.Data);
            _received += chunk.Data.Length;
            if (_current.Length > _expected)
            {
                throw new InvalidDataException("Received more data than announced.");
            }

            // (In steps the eye can follow, not for each of thousands of chunks)
            var progress = _totalHint > 0 ? Math.Min(1.0, _received / (double)_totalHint) : 0;
            if (progress - _reported >= 0.005)
            {
                _reported = progress;
                _progress?.Report(progress);
            }
        }

        /// <summary>Closes the file being written after checking that all of it arrived, and gives it its own date.</summary>
        private void FinishCurrent()
        {
            if (_current is not { } file)
            {
                return;
            }

            var length = file.Length;
            var path = _currentPath!;
            CloseCurrent();
            if (length != _expected)
            {
                throw Log.NamesFile(new IOException($"{Path.GetFileName(path)} arrived incomplete."), "a file arrived incomplete");
            }

            if (_currentModified is > 0 and <= 3155378975999999999)
            {
                try
                {
                    File.SetLastWriteTimeUtc(path, new DateTime(_currentModified, DateTimeKind.Utc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // The file is here; its date is only a detail.
                }
            }
        }

        private void CloseCurrent()
        {
            var file = _current;
            _current = null;
            file?.Dispose();
        }
    }
}
