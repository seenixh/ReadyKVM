using System.Collections.Concurrent;
using System.Diagnostics;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Transfer;

namespace ReadyKvm.Core.Tests;

public sealed class ClipboardTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeClipboard _clipboard = new();
    private readonly ConcurrentQueue<IMessage> _sent = new();
    private readonly ConcurrentQueue<string> _notices = new();
    private readonly Guid _other = Guid.NewGuid();
    private readonly SettingsStore _settings;
    private readonly ClipboardCoordinator _coordinator;

    public ClipboardTests()
    {
        _settings = new SettingsStore(_root);
        _settings.Load();
        var files = new FileTransferService((_, _) => true, (_, _, _) => ValueTask.FromResult(true));
        _coordinator = new ClipboardCoordinator(
            _clipboard, _sent.Enqueue, () => 1, files, _settings, () => false, _root, (title, _) => _notices.Enqueue(title));
        _coordinator.Start();
    }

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

    [Fact]
    public async Task Copies_made_right_after_each_other_are_shared_as_the_last_one()
    {
        // A pause between two copies is a reason to share the first of them. If the test machine makes one, it's not a burst.
        for (var burst = 1; ; burst++)
        {
            Assert.True(burst < 50, "this machine is too busy to test a burst");
            var newest = $"copy 10 of burst {burst}"; // (what was just shared isn't shared again, so each has its own)
            var longest = 0L;
            var last = Stopwatch.StartNew();
            for (var i = 1; i <= 10; i++)
            {
                _clipboard.Copy(new ClipboardContent($"copy {i} of burst {burst}", null, null, null, null));
                longest = Math.Max(longest, last.ElapsedMilliseconds);
                last.Restart();
                await Task.Delay(15);
            }

            await WaitUntil(() => _sent.OfType<ClipboardDataMessage>().Any(m => m.Text == newest));
            await Task.Delay(250);
            if (longest < 40)
            {
                Assert.Equal([newest], _sent.OfType<ClipboardDataMessage>().Select(m => m.Text));
                return;
            }

            _sent.Clear();
        }
    }

    [Fact]
    public async Task A_burst_that_never_pauses_is_still_shared()
    {
        var until = Environment.TickCount64 + 1500;
        for (var i = 0; Environment.TickCount64 < until; i++)
        {
            _clipboard.Copy(new ClipboardContent($"copy {i}", null, null, null, null));
            await Task.Delay(15);
        }

        Assert.NotEmpty(_sent);
    }

    /// <summary>
    /// Regression (Dec 15): during bursts, a copy that had arrived a moment before was read back after the next one had
    /// arrived, and sent to the other PC, where it replaced the newer one.
    /// </summary>
    [Fact]
    public async Task What_arrives_from_another_PC_is_never_sent_back()
    {
        for (var i = 1; i <= 12; i++)
        {
            _coordinator.HandleMessage(_other, "DESK", new ClipboardDataMessage(i, $"from DESK {i}", null, null, null));
            await Task.Delay(i % 3 == 0 ? 90 : 16);
        }

        await WaitUntil(() => _clipboard.Current?.Text == "from DESK 12");
        await Task.Delay(300);
        Assert.Empty(_sent);
        Assert.Equal("from DESK 12", _clipboard.Current?.Text);
    }

    [Fact]
    public async Task A_stale_read_of_something_received_earlier_is_recognised()
    {
        _coordinator.HandleMessage(_other, "DESK", new ClipboardDataMessage(1, "first", null, null, null));
        _coordinator.HandleMessage(_other, "DESK", new ClipboardDataMessage(2, "second", null, null, null));
        await WaitUntil(() => _clipboard.Current?.Text == "second");
        _clipboard.Copy(new ClipboardContent("first", null, null, null, null));
        await Task.Delay(300);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task Only_the_newest_of_several_waiting_copies_is_written()
    {
        _clipboard.WriteDelay = 80;
        for (var i = 1; i <= 8; i++)
        {
            _coordinator.HandleMessage(_other, "DESK", new ClipboardDataMessage(i, $"text {i}", null, null, null));
        }

        await WaitUntil(() => _clipboard.Current?.Text == "text 8");
        Assert.InRange(_clipboard.Writes, 1, 2);
    }

    [Fact]
    public async Task Something_copied_here_after_receiving_is_shared()
    {
        _coordinator.HandleMessage(_other, "DESK", new ClipboardDataMessage(1, "theirs", null, null, null));
        await WaitUntil(() => _clipboard.Current?.Text == "theirs");
        _clipboard.Copy(new ClipboardContent("mine", null, null, null, null));
        await WaitUntil(() => !_sent.IsEmpty);
        Assert.Equal("mine", Assert.IsType<ClipboardDataMessage>(_sent.Single()).Text);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
    public async Task Empty_and_broken_pictures_are_ignored_both_ways(byte[] picture)
    {
        _coordinator.HandleMessage(_other, "DESK", new ClipboardDataMessage(1, null, null, null, picture));
        _clipboard.Copy(new ClipboardContent(null, null, null, picture, null));
        await Task.Delay(300);
        Assert.Equal(0, _clipboard.Writes);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task A_real_picture_is_shared()
    {
        _clipboard.Copy(new ClipboardContent(null, null, null, Png, null));
        await WaitUntil(() => !_sent.IsEmpty);
        Assert.Equal(Png, Assert.IsType<ClipboardDataMessage>(_sent.Single()).Png);
    }

    [Fact]
    public async Task A_password_managers_copy_stays_here_unless_the_setting_is_off()
    {
        _clipboard.Copy(new ClipboardContent("hunter2", null, null, null, null) { IsPrivate = true });
        await Task.Delay(300);
        Assert.Empty(_sent);

        _settings.Update(s => s.KeepPrivateCopies = false);
        _clipboard.Copy(new ClipboardContent("hunter3", null, null, null, null) { IsPrivate = true });
        await WaitUntil(() => !_sent.IsEmpty);
        Assert.Equal("hunter3", Assert.IsType<ClipboardDataMessage>(_sent.Single()).Text);
    }

    [Fact]
    public async Task Files_over_the_limit_are_said_to_be_too_big()
    {
        _settings.Update(s => s.MaxClipboardFilesMb = 1);
        var big = Path.Combine(_root, "big.bin");
        await File.WriteAllBytesAsync(big, new byte[2_000_000]);
        _clipboard.Copy(new ClipboardContent(null, null, null, null, [big]));
        await WaitUntil(() => !_notices.IsEmpty);
        Assert.Contains("Too big", _notices.Single());
        Assert.Empty(_sent);

        // And when they were copied on another PC whose limit is higher
        var offer = new FileManifest([new FileEntry("big.bin", 5_000_000, false)]);
        _coordinator.HandleMessage(_other, "DESK", new ClipboardFilesMessage(Guid.NewGuid(), 1, offer));
        Assert.Single(_notices); // (one notice at a time: not for each copy)
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "Timed out");
            await Task.Delay(10);
        }
    }

    /// <summary>Reports every change, like Windows and Wayland do, including those Ready KVM makes itself.</summary>
    private sealed class FakeClipboard : IClipboardPlatform
    {
        private readonly object _gate = new();

        public event Action? Changed;

        public ClipboardContent? Current { get; private set; }

        public int Writes { get; private set; }

        public int WriteDelay { get; set; }

        public void Copy(ClipboardContent content)
        {
            lock (_gate)
            {
                Current = content;
            }

            Changed?.Invoke();
        }

        public Task<ClipboardContent?> ReadAsync()
        {
            lock (_gate)
            {
                return Task.FromResult(Current);
            }
        }

        public async Task WriteAsync(ClipboardContent content)
        {
            await Task.Delay(WriteDelay);
            Writes++;
            Copy(content);
        }
    }
}
