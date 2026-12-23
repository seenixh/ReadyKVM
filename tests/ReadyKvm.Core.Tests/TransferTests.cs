using System.Security.Cryptography;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Transfer;

namespace ReadyKvm.Core.Tests;

public sealed class TransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));

    public TransferTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort.
        }
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("C:/Windows/evil.txt")]
    [InlineData("a/b:stream")]
    [InlineData("")]
    public void Unsafe_paths_are_rejected(string path)
    {
        Assert.Throws<InvalidDataException>(() => FileTransferService.ResolveSafePath(_root, path));
    }

    [Fact]
    public void Safe_paths_resolve_inside_root()
    {
        var full = FileTransferService.ResolveSafePath(_root, "Photos/2024/a.jpg");
        Assert.StartsWith(_root, full);
        Assert.EndsWith(Path.Combine("Photos", "2024", "a.jpg"), full);
    }

    [Fact]
    public async Task Folder_and_file_transfer_end_to_end()
    {
        // Source content: a folder with a nested file and an empty folder, plus a loose file.
        var source = Path.Combine(_root, "source");
        var folder = Path.Combine(source, "Project");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        Directory.CreateDirectory(Path.Combine(folder, "empty"));
        var big = RandomNumberGenerator.GetBytes(300_000); // several chunks
        await File.WriteAllBytesAsync(Path.Combine(folder, "nested", "data.bin"), big);
        var single = Path.Combine(source, "readme.txt");
        await File.WriteAllTextAsync(single, "hello from the other PC");

        var (sender, receiver, senderId) = CreatePair();
        var offerId = Guid.NewGuid();
        var manifest = sender.RegisterOffer(offerId, [folder, single]);
        Assert.Equal(["Project", "readme.txt"], manifest.TopLevelNames);

        var progress = new List<double>();
        var destination = Path.Combine(_root, "received");
        var result = await receiver.DownloadAsync(
            senderId, offerId, manifest.TotalBytes, destination, new SyncProgress(progress.Add), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(destination, "Project", "nested", "data.bin")));
        Assert.Equal("hello from the other PC", await File.ReadAllTextAsync(Path.Combine(destination, "readme.txt")));
        Assert.True(Directory.Exists(Path.Combine(destination, "Project", "empty")));
        Assert.Equal(2, result.TopLevelPaths.Count);
        Assert.Equal(1.0, progress[^1]);
    }

    [Fact]
    public async Task File_that_grew_after_copying_is_sent_as_it_is_now()
    {
        // Regression: copying a log file that was still being written failed with
        // "Received more data than announced".
        var log = Path.Combine(_root, "readykvm.log");
        await File.WriteAllTextAsync(log, "line 1\n");
        var (sender, receiver, senderId) = CreatePair();
        var offerId = Guid.NewGuid();
        var manifest = sender.RegisterOffer(offerId, [log]);

        await File.AppendAllTextAsync(log, "line 2 written after the copy\n");

        var destination = Path.Combine(_root, "received");
        await receiver.DownloadAsync(senderId, offerId, manifest.TotalBytes, destination, null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(await File.ReadAllTextAsync(log), await File.ReadAllTextAsync(Path.Combine(destination, "readykvm.log")));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_does_not_stop_the_rest()
    {
        // Regression: everything after the first folder that couldn't be read was silently left out.
        var folder = Path.Combine(_root, "Project");
        foreach (var name in new[] { "a", "locked", "z" })
        {
            Directory.CreateDirectory(Path.Combine(folder, name));
            await File.WriteAllTextAsync(Path.Combine(folder, name, "file.txt"), name);
        }

        var (sender, receiver, senderId) = CreatePair();
        var offerId = Guid.NewGuid();
        FileManifest manifest;
        using (Deny(Path.Combine(folder, "locked")))
        {
            manifest = sender.RegisterOffer(offerId, [folder]);
        }

        Assert.Equal(["Project/a/file.txt", "Project/z/file.txt"], manifest.Entries.Select(e => e.RelativePath).Order());
        Assert.Equal(["Project/locked"], manifest.Skipped);
        Assert.Equal("Project/locked couldn't be read, so it was left out. The rest was copied.", FileTransferService.DescribeSkipped(manifest.Skipped, othersCopied: true));
        Assert.Equal("Project/locked couldn't be read, so nothing was copied.", FileTransferService.DescribeSkipped(manifest.Skipped, othersCopied: false));
        Assert.Equal("4 files or folders couldn't be read, so nothing was copied: a, b, c and 1 more.", FileTransferService.DescribeSkipped(["a", "b", "c", "d"], othersCopied: false));

        var destination = Path.Combine(_root, "received");
        await receiver.DownloadAsync(senderId, offerId, manifest.TotalBytes, destination, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("z", await File.ReadAllTextAsync(Path.Combine(destination, "Project", "z", "file.txt")));
    }

    [Fact]
    public async Task A_file_in_use_is_left_out_and_reported_and_the_others_arrive()
    {
        var folder = Path.Combine(_root, "Project");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.txt", "busy.txt", "z.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(folder, name), name);
        }

        var (sender, receiver, senderId) = CreatePair();
        var offerId = Guid.NewGuid();
        var manifest = sender.RegisterOffer(offerId, [folder]);
        using var busy = new FileStream(Path.Combine(folder, "busy.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var destination = Path.Combine(_root, "received");
        var result = await receiver.DownloadAsync(senderId, offerId, manifest.TotalBytes, destination, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["Project/busy.txt"], result.Skipped);
        Assert.Equal(["a.txt", "z.txt"], Directory.GetFiles(Path.Combine(destination, "Project")).Select(f => Path.GetFileName(f)!).Order());
    }

    [Fact]
    public async Task Received_files_keep_their_dates()
    {
        var file = Path.Combine(_root, "photo.jpg");
        await File.WriteAllTextAsync(file, "picture");
        var taken = new DateTime(2019, 7, 4, 12, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, taken);

        var (sender, receiver, senderId) = CreatePair();
        var offerId = Guid.NewGuid();
        var manifest = sender.RegisterOffer(offerId, [file]);
        var destination = Path.Combine(_root, "received");
        await receiver.DownloadAsync(senderId, offerId, manifest.TotalBytes, destination, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(taken, File.GetLastWriteTimeUtc(Path.Combine(destination, "photo.jpg")));
    }

    [Fact]
    public async Task Canceling_a_download_closes_its_file_at_once()
    {
        var file = Path.Combine(_root, "big.bin");
        await File.WriteAllBytesAsync(file, new byte[40_000_000]);
        var (sender, receiver, senderId) = CreatePair();
        var offerId = Guid.NewGuid();
        var manifest = sender.RegisterOffer(offerId, [file]);
        var destination = Path.Combine(_root, "received");
        using var cancel = new CancellationTokenSource();
        var download = receiver.DownloadAsync(
            senderId, offerId, manifest.TotalBytes, destination, new SyncProgress(_ => cancel.Cancel()), cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(receiver.IsBusy);
        Directory.Delete(destination, recursive: true); // nothing holds on to it
    }

    [Fact]
    public async Task Only_the_receiving_PC_can_cancel_sending()
    {
        var file = Path.Combine(_root, "file.bin");
        await File.WriteAllBytesAsync(file, new byte[3_000_000]);
        var receiver = Guid.NewGuid();
        var transfer = Guid.NewGuid();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<IMessage>();
        FileTransferService sender = null!;
        sender = new FileTransferService((_, m) => true, async (_, m, ct) =>
        {
            sent.Enqueue(m);
            sender.HandleMessage(Guid.NewGuid(), new FileCancelMessage(transfer)); // someone else's
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return true;
        });
        var offer = Guid.NewGuid();
        sender.RegisterOffer(offer, [file]);
        sender.HandleMessage(receiver, new FileRequestMessage(transfer, offer));
        for (var i = 0; i < 500 && !sent.OfType<FileDoneMessage>().Any(); i++)
        {
            await Task.Delay(10);
        }

        Assert.Single(sent.OfType<FileDoneMessage>());
    }

    [Fact]
    public void File_messages_still_work_with_older_versions()
    {
        // 0.9.0 and older: no date in a header, no list of skipped files, no "takes partial" in a request.
        var id = Guid.NewGuid();
        var header = new PacketWriter().U8((byte)MessageType.FileHeader).Guid(id).I32(1).String("a.txt").I64(5).Bool(false).ToArray();
        Assert.Equal(new FileHeaderMessage(id, 1, "a.txt", 5, false), MessageCodec.Decode(header));
        Assert.Equal(header, MessageCodec.Encode(new FileHeaderMessage(id, 1, "a.txt", 5, false, 1234))[..^8]);

        var request = new PacketWriter().U8((byte)MessageType.FileRequest).Guid(id).Guid(id).ToArray();
        Assert.False(Assert.IsType<FileRequestMessage>(MessageCodec.Decode(request)).TakesPartial);

        var done = new PacketWriter().U8((byte)MessageType.FileDone).Guid(id).ToArray();
        Assert.Null(Assert.IsType<FileDoneMessage>(MessageCodec.Decode(done)).Skipped);
        Assert.Equal(done, MessageCodec.Encode(new FileDoneMessage(id, []))); // nothing skipped: exactly as before
    }

    /// <summary>Takes away this user's right to list a folder until disposed.</summary>
    private static IDisposable Deny(string folder)
    {
        var info = new DirectoryInfo(folder);
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        return new Undo(() =>
        {
            var now = info.GetAccessControl();
            now.RemoveAccessRule(rule);
            info.SetAccessControl(now);
        });
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [Fact]
    public async Task Unknown_offer_fails_cleanly()
    {
        var (_, receiver, senderId) = CreatePair();
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            receiver.DownloadAsync(senderId, Guid.NewGuid(), 0, Path.Combine(_root, "x"), null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("no longer available", ex.Message);
    }

    /// <summary>Two transfer services wired together in memory, passing messages through the real codec.</summary>
    private static (FileTransferService Sender, FileTransferService Receiver, Guid SenderId) CreatePair()
    {
        var senderId = Guid.NewGuid();
        var receiverId = Guid.NewGuid();
        FileTransferService sender = null!, receiver = null!;

        bool ToReceiver(IMessage m)
        {
            receiver.HandleMessage(senderId, MessageCodec.Decode(MessageCodec.Encode(m)));
            return true;
        }

        bool ToSender(IMessage m)
        {
            sender.HandleMessage(receiverId, MessageCodec.Decode(MessageCodec.Encode(m)));
            return true;
        }

        sender = new FileTransferService((_, m) => ToReceiver(m), (_, m, _) => ValueTask.FromResult(ToReceiver(m)));
        receiver = new FileTransferService((_, m) => ToSender(m), (_, m, _) => ValueTask.FromResult(ToSender(m)));
        return (sender, receiver, senderId);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (this)
            {
                report(value);
            }
        }
    }
}
