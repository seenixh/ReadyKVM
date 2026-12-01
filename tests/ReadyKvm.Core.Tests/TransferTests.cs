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
