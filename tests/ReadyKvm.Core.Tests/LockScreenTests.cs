using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using ReadyKvm.Windows.LockScreen;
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
    public async Task Input_reaches_the_helper_once_connected()
    {
        var (recorder, client, stop) = StartPair(verifyClient: true);
        try
        {
            // The first frame finds no connection yet: it's left to SendInput while one is made in the background.
            Assert.False(client.TrySend(LockScreenProtocol.MoveTo(1, 1)));
            await WaitUntil(() => client.IsConnected);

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
    public async Task Helper_ignores_programs_that_are_not_ready_kvm()
    {
        var (recorder, client, stop) = StartPair(verifyClient: false);
        try
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.False(client.TrySend(LockScreenProtocol.MoveTo(1, 1))); // turned away, so input goes the ordinary way
                await Task.Delay(100);
            }

            Assert.False(client.IsConnected);
            Assert.Empty(recorder.Events);
        }
        finally
        {
            stop();
        }
    }

    [Fact]
    public async Task Without_the_helper_input_is_never_held_up()
    {
        // No service installed: every frame goes straight back to SendInput, even while looking for the helper.
        using var client = new LockScreenInputClient(UniquePipe(), _ => true);
        var took = SlowMachine.QuickestOf(3, () =>
        {
            for (var i = 0; i < 200; i++)
            {
                Assert.False(client.TrySend(LockScreenProtocol.MoveTo(i, i)));
            }
        });
        Assert.True(took < 100, $"took {took} ms");
        await Task.Delay(700); // a background attempt or two
        Assert.False(client.TrySend(LockScreenProtocol.MoveTo(1, 1)));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task A_helper_that_stops_reading_is_given_up_on()
    {
        // Regression: a stuck helper held up every key and mouse move for as long as it was stuck.
        var pipe = UniquePipe();
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new LockScreenInputClient(pipe, _ => true);
        Assert.False(client.TrySend(LockScreenProtocol.MoveTo(1, 1)));
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        server.WriteByte(LockScreenProtocol.Accepted);
        await WaitUntil(() => client.IsConnected);

        var clock = Stopwatch.StartNew();
        var accepted = 0;
        while (client.TrySend(LockScreenProtocol.MoveTo(2, 2)))
        {
            Assert.True(++accepted < 100_000);
        }

        // It held up input for as long as the helper was stuck, so without end here. (The rest is for a slow test machine.)
        Assert.InRange(clock.ElapsedMilliseconds, LockScreenInputClient.WriteTimeoutMs - 200, LockScreenInputClient.WriteTimeoutMs + 10_000);
        var took = SlowMachine.QuickestOf(3, () => Assert.False(client.TrySend(LockScreenProtocol.MoveTo(3, 3)))); // the ordinary way now, at once
        Assert.True(took < 100, $"took {took} ms");
    }

    [Fact]
    public async Task Input_is_never_sent_to_a_pipe_not_owned_by_system()
    {
        // A pipe owned by this user stands in for another program posing as the helper. The owner is set
        // explicitly so the test means the same thing when it runs elevated (Administrators would own it then).
        var pipe = UniquePipe();
        var recorder = new Recorder();
        using var cts = new CancellationTokenSource();
        var me = WindowsIdentity.GetCurrent().User!;
        var server = new LockScreenPipeServer(pipe, () => UserOwnedPipe(me), _ => true, recorder);
        var serverTask = Task.Run(() => server.Run(cts.Token));

        using var client = new LockScreenInputClient(pipe); // real check: owner must be SYSTEM or Administrators
        Assert.False(client.TrySend(LockScreenProtocol.Key(0x31, 0x02, false, false)));
        await Task.Delay(500);
        Assert.False(client.TrySend(LockScreenProtocol.Key(0x31, 0x02, false, false)));
        Assert.False(client.IsConnected);
        Assert.Empty(recorder.Events);

        cts.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Programs_that_connect_and_leave_at_once_dont_stop_the_helper()
    {
        var pipe = UniquePipe();
        using var cts = new CancellationTokenSource();
        var server = new LockScreenPipeServer(pipe, () => null, _ => false, new Recorder());
        var serverTask = Task.Run(() => server.Run(cts.Token));

        // Some of these leave between the helper making its pipe and waiting on it.
        var time = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (time.ElapsedMilliseconds < 1000)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
                    client.Connect(20);
                }
                catch (Exception ex) when (ex is TimeoutException or IOException)
                {
                    // Another one was first.
                }
            }
        })));

        Assert.False(serverTask.IsCompleted, serverTask.Exception?.InnerException?.Message);
        cts.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Pipe_name_cannot_be_shared_with_another_program()
    {
        var pipe = UniquePipe();
        using var cts = new CancellationTokenSource();
        var first = new LockScreenPipeServer(pipe, () => null, _ => true, new Recorder());
        var firstTask = Task.Run(() => first.Run(cts.Token));
        await Task.Delay(200);

        var second = new LockScreenPipeServer(pipe, () => null, _ => true, new Recorder());
        Assert.ThrowsAny<Exception>(() => second.Run(cts.Token));

        cts.Cancel();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Pipes_created_by_the_service_are_trusted()
    {
        // SYSTEM-created objects default to being owned by Administrators, so both must be accepted.
        Assert.True(LockScreenInputClient.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        Assert.True(LockScreenInputClient.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
    }

    [Fact]
    public void Pipes_a_user_program_could_create_are_not_trusted()
    {
        Assert.False(LockScreenInputClient.IsTrustedOwner(WindowsIdentity.GetCurrent().User!));
        Assert.False(LockScreenInputClient.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)));
        Assert.False(LockScreenInputClient.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null)));
        Assert.False(LockScreenInputClient.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null)));
    }

    [Fact]
    public void Windows_reports_this_session_as_unlocked()
    {
        // Validates the native structure layout used to read the lock state.
        Assert.False(SessionInfo.IsLocked(SessionInfo.CurrentSessionId));
        Assert.True(SessionInfo.IsSignedIn(SessionInfo.CurrentSessionId));
        Assert.Equal(WindowsIdentity.GetCurrent().User, SessionInfo.UserSid(SessionInfo.CurrentSessionId));
    }

    private static string UniquePipe() => "ReadyKVM-Test-" + Guid.NewGuid().ToString("N");

    private static PipeSecurity UserOwnedPipe(SecurityIdentifier user)
    {
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private static (Recorder Recorder, LockScreenInputClient Client, Action Stop) StartPair(bool verifyClient)
    {
        var pipe = UniquePipe();
        var recorder = new Recorder();
        var cts = new CancellationTokenSource();
        var server = new LockScreenPipeServer(pipe, () => null, _ => verifyClient, recorder);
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
