using System.Collections.Concurrent;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Transfer;

/// <summary>Result of a completed download: the top-level files/folders now on disk.</summary>
public sealed record DownloadResult(string Directory, IReadOnlyList<string> TopLevelPaths);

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
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _uploads = new();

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

    /// <summary>Makes files available for download and returns their manifest.</summary>
    public FileManifest RegisterOffer(Guid offerId, IReadOnlyList<string> paths)
    {
        PruneOffers();
        var files = new List<(FileEntry Entry, string? FullPath)>();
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
                    AddDirectory(files, new DirectoryInfo(path), new DirectoryInfo(path).Name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Skipping {path}: {ex.Message}");
            }
        }

        var manifest = new FileManifest(files.Select(f => f.Entry).ToList());
        _offers[offerId] = new Offer(files, DateTime.UtcNow);
        return manifest;
    }

    /// <summary>Downloads an offer from another PC into <paramref name="destination"/>.</summary>
    public async Task<DownloadResult> DownloadAsync(
        Guid sourcePeer, Guid offerId, long expectedBytes, string destination, IProgress<double>? progress, CancellationToken ct)
    {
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
            if (!_send(sourcePeer, new FileRequestMessage(transferId, offerId)))
            {
                throw new IOException("The other PC is not connected.");
            }

            await download.Completion.Task.ConfigureAwait(false);
            return new DownloadResult(
                download.Root,
                download.TopLevel.Select(n => Path.Combine(download.Root, n)).ToList());
        }
        finally
        {
            _downloads.TryRemove(transferId, out _);
            download.CloseCurrent();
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
                if (_uploads.TryRemove(cancel.TransferId, out var cts))
                {
                    cts.Cancel();
                }

                break;
            case FileHeaderMessage header when Owned(from, header.TransferId, out var download):
                download.BeginEntry(header);
                break;
            case FileChunkMessage chunk when Owned(from, chunk.TransferId, out var download):
                download.Write(chunk);
                break;
            case FileDoneMessage done when Owned(from, done.TransferId, out var download):
                download.Complete();
                break;
            case FileErrorMessage error when Owned(from, error.TransferId, out var download):
                download.Fail(new IOException(error.Error));
                break;
        }
    }

    /// <summary>Fails downloads coming from a PC that disconnected.</summary>
    public void OnPeerDisconnected(Guid peerId)
    {
        foreach (var download in _downloads.Values.Where(d => d.Source == peerId))
        {
            download.Fail(new IOException("The other PC disconnected."));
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
                throw new InvalidDataException($"Unsafe file name \"{relativePath}\".");
            }
        }

        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsafe file name \"{relativePath}\".");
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
        _uploads[request.TransferId] = cts;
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
                await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ChunkSize, useAsync: true);
                var remaining = stream.Length;
                if (!await _sendBulk(to, new FileHeaderMessage(request.TransferId, i, entry.RelativePath, remaining, false), cts.Token).ConfigureAwait(false))
                {
                    return;
                }

                while (remaining > 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException($"{entry.RelativePath} got shorter while it was being sent.");
                    }

                    remaining -= read;
                    if (!await _sendBulk(to, new FileChunkMessage(request.TransferId, i, buffer[..read]), cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }

            await _sendBulk(to, new FileDoneMessage(request.TransferId), cts.Token).ConfigureAwait(false);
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

    private static void AddDirectory(List<(FileEntry, string?)> files, DirectoryInfo dir, string relative)
    {
        var before = files.Count;
        foreach (var file in dir.EnumerateFiles())
        {
            if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
            {
                continue;
            }

            files.Add((new FileEntry($"{relative}/{file.Name}", file.Length, false), file.FullName));
        }

        foreach (var sub in dir.EnumerateDirectories())
        {
            if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            AddDirectory(files, sub, $"{relative}/{sub.Name}");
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

    private sealed class Download
    {
        private readonly IProgress<double>? _progress;
        private readonly HashSet<string> _topLevel = new(StringComparer.OrdinalIgnoreCase);
        private FileStream? _current;
        private int _currentIndex = -1;
        private long _expected;
        private long _received;
        private readonly long _totalHint;

        public Download(Guid source, string root, long totalBytes, IProgress<double>? progress)
        {
            Source = source;
            Root = root;
            _totalHint = totalBytes;
            _progress = progress;
        }

        public Guid Source { get; }

        public string Root { get; }

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerable<string> TopLevel => _topLevel;

        public void BeginEntry(FileHeaderMessage header)
        {
            try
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
                _currentIndex = header.Index;
                _expected = header.Size;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        public void Write(FileChunkMessage chunk)
        {
            if (_current is null || chunk.Index != _currentIndex)
            {
                return;
            }

            try
            {
                _current.Write(chunk.Data);
                _received += chunk.Data.Length;
                if (_current.Length > _expected)
                {
                    throw new InvalidDataException("Received more data than announced.");
                }

                _progress?.Report(_totalHint > 0 ? Math.Min(1.0, _received / (double)_totalHint) : 0);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        public void Complete()
        {
            try
            {
                FinishCurrent();
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }

            _progress?.Report(1.0);
            Completion.TrySetResult();
        }

        /// <summary>Closes the file being written after checking that all of it arrived.</summary>
        private void FinishCurrent()
        {
            if (_current is { } file && file.Length != _expected)
            {
                var name = file.Name;
                CloseCurrent();
                throw new IOException($"{Path.GetFileName(name)} arrived incomplete.");
            }

            CloseCurrent();
        }

        public void Fail(Exception ex)
        {
            CloseCurrent();
            Completion.TrySetException(ex);
        }

        public void CloseCurrent()
        {
            try
            {
                _current?.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _current = null;
        }
    }
}
