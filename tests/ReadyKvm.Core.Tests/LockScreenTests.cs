using System.Collections.Concurrent;
using System.Security.Principal;
using ReadyKvm.Core.LockScreen;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Tests;

public class LockScreenTests
{
    private sealed class Recorder : ILockScreenInputTarget
    {
        public ConcurrentQueue<string> Events { get; } = new();

        public void MoveTo(int x, int y) => Events.Enqueue($"move {x},{y}");

        public void Button(MouseButton button, bool down) => Events.Enqueue($"button {button} {(down ? "down" : "up")}");

        public void Wheel(int delta, bool horizontal) => Events.Enqueue($"wheel {delta} {(horizontal ? "h" : "v")}");

        public void Key(ushort vk, ushort scan, bool extended, bool up) =>
            Events.Enqueue($"key {vk:X2}/{scan:X2}{(extended ? " ext" : string.Empty)} {(up ? "up" : "down")}");
    }

    [Fact]
    public void Every_command_round_trips()
    {
        var recorder = new Recorder();
        byte[][] frames =
        [
            LockScreenProtocol.MoveTo(-1280, 2159),
            LockScreenProtocol.Button(MouseButton.X2, true),
            LockScreenProtocol.Wheel(-120, true),
            LockScreenProtocol.Key(0x0D, 0x1C, extended: true, up: true),
        ];
        Assert.All(frames, f => Assert.True(LockScreenProtocol.Apply(f, recorder)));
        Assert.Equal(["move -1280,2159", "button X2 down", "wheel -120 h", "key 0D/1C ext up"], recorder.Events);
    }

    [Fact]
    public void Malformed_frames_are_ignored()
    {
        var recorder = new Recorder();
        Assert.False(LockScreenProtocol.Apply(new byte[3], recorder));
        Assert.False(LockScreenProtocol.Apply(new byte[] { 99, 0, 0, 0, 0, 0, 0, 0, 0 }, recorder));
        Assert.False(LockScreenProtocol.Apply(LockScreenProtocol.Button((MouseButton)200, true), recorder));
        Assert.Empty(recorder.Events);
    }

    [Fact]
    public async Task Input_reaches_the_helper_while_locked()
    {
        var (recorder, client, stop) = StartPair(allowInput: () => true, verifyClient: true);
        try
        {
            client.Enabled = true;
            Assert.True(client.TrySend(LockScreenProtocol.MoveTo(10, 20)));
            Assert.True(client.TrySend(LockScreenProtocol.Key(0x41, 0x1E, false, false)));
            Assert.True(client.TrySend(LockScreenProtocol.Key(0x41, 0x1E, false, true)));
            await WaitUntil(() => recorder.Events.Count == 3);
            Assert.Equal(["move 10,20", "key 41/1E down", "key 41/1E up"], recorder.Events);
        }
        finally
        {
            stop();
        }
    }

    [Fact]
    public async Task Helper_ignores_input_when_the_pc_is_not_locked()
    {
        var (recorder, client, stop) = StartPair(allowInput: () => false, verifyClient: true);
        try
        {
            client.Enabled = true;
            Assert.True(client.TrySend(LockScreenProtocol.MoveTo(1, 1)));
            await Task.Delay(300);
            Assert.Empty(recorder.Events);
        }
        finally
        {
            stop();
        }
    }

    [Fact]
    public async Task Helper_ignores_programs_that_are_not_ready_kvm()
    {
        var (recorder, client, stop) = StartPair(allowInput: () => true, verifyClient: false);
        try
        {
            client.Enabled = true;
            client.TrySend(LockScreenProtocol.MoveTo(1, 1));
            await Task.Delay(300);
            Assert.Empty(recorder.Events);
        }
        finally
        {
            stop();
        }
    }

    [Fact]
    public void Nothing_is_sent_while_unlocked()
    {
        using var client = new LockScreenInputClient(UniquePipe(), _ => true);
        Assert.False(client.TrySend(LockScreenProtocol.MoveTo(1, 1)));
    }

    [Fact]
    public async Task Input_is_never_sent_to_a_pipe_not_owned_by_system()
    {
        // A pipe created by this (normal) user stands in for another program posing as the helper.
        var pipe = UniquePipe();
        var recorder = new Recorder();
        using var cts = new CancellationTokenSource();
        var server = new LockScreenPipeServer(pipe, () => null, _ => true, recorder, () => true);
        var serverTask = Task.Run(() => server.Run(cts.Token));

        using var client = new LockScreenInputClient(pipe); // real check: owner must be SYSTEM
        client.Enabled = true;
        Assert.False(client.TrySend(LockScreenProtocol.Key(0x31, 0x02, false, false)));
        await Task.Delay(300);
        Assert.Empty(recorder.Events);

        cts.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Pipe_name_cannot_be_shared_with_another_program()
    {
        var pipe = UniquePipe();
        using var cts = new CancellationTokenSource();
        var first = new LockScreenPipeServer(pipe, () => null, _ => true, new Recorder(), () => true);
        var firstTask = Task.Run(() => first.Run(cts.Token));
        await Task.Delay(200);

        var second = new LockScreenPipeServer(pipe, () => null, _ => true, new Recorder(), () => true);
        Assert.ThrowsAny<Exception>(() => second.Run(cts.Token));

        cts.Cancel();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Windows_reports_this_session_as_unlocked()
    {
        // Validates the native structure layout used to read the lock state.
        Assert.False(SessionInfo.IsLocked(SessionInfo.CurrentSessionId));
        Assert.Equal(WindowsIdentity.GetCurrent().User, SessionInfo.UserSid(SessionInfo.CurrentSessionId));
    }

    private static string UniquePipe() => "ReadyKVM-Test-" + Guid.NewGuid().ToString("N");

    private static (Recorder Recorder, LockScreenInputClient Client, Action Stop) StartPair(Func<bool> allowInput, bool verifyClient)
    {
        var pipe = UniquePipe();
        var recorder = new Recorder();
        var cts = new CancellationTokenSource();
        var server = new LockScreenPipeServer(pipe, () => null, _ => verifyClient, recorder, allowInput);
        var serverTask = Task.Run(() => server.Run(cts.Token));
        var client = new LockScreenInputClient(pipe, _ => true); // ownership check is covered separately
        return (recorder, client, () =>
        {
            client.Dispose();
            cts.Cancel();
            serverTask.Wait(TimeSpan.FromSeconds(5));
        });
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Condition not met in time.");
            }

            await Task.Delay(20);
        }
    }
}
