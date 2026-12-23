using Microsoft.Win32.SafeHandles;
using ReadyKvm.Core.Diagnostics;
using Tmds.DBus.Protocol;

namespace ReadyKvm.Linux;

/// <summary>
/// Hears from the system (systemd-logind) when this PC goes to sleep and when it wakes, and asks it to wait a moment, so
/// the other PCs can be told first. Without logind, sleep is noticed afterwards instead.
/// </summary>
internal sealed class LogindEvents : IDisposable
{
    private const string Bus = "org.freedesktop.login1", BusPath = "/org/freedesktop/login1", Manager = "org.freedesktop.login1.Manager";

    private readonly Action _sleeping;
    private readonly Action _awake;
    private DBusConnection? _connection;
    private IDisposable? _watcher;
    private SafeFileHandle? _delay;
    private volatile bool _disposed;

    private LogindEvents(Action sleeping, Action awake)
    {
        _sleeping = sleeping;
        _awake = awake;
    }

    /// <summary>Starts listening. Never throws: without it, everything else still works.</summary>
    public static async Task<LogindEvents?> StartAsync(Action sleeping, Action awake)
    {
        var events = new LogindEvents(sleeping, awake);
        try
        {
            await events.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            return events;
        }
        catch (Exception ex)
        {
            Log.Info($"The system won't say when this PC sleeps ({ex.GetType().Name}: {ex.Message}); it's noticed afterwards instead");
            events.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _watcher?.Dispose();
        Interlocked.Exchange(ref _delay, null)?.Dispose();
        _connection?.Dispose();
    }

    private async Task ConnectAsync()
    {
        var connection = _connection = new DBusConnection(DBusAddress.System ?? "unix:path=/run/dbus/system_bus_socket");
        await connection.ConnectAsync().ConfigureAwait(false);

        // Signals come from the service's own name on the bus, not the one it's known by.
        var owner = await connection.CallMethodAsync(OwnerCall(connection), (m, _) => m.GetBodyReader().ReadString(), null).ConfigureAwait(false);
        _watcher = await connection.WatchSignalAsync(
            owner,
            BusPath,
            Manager,
            "PrepareForSleep",
            (m, _) => m.GetBodyReader().ReadBool(),
            (Notification<bool> n) =>
            {
                if (n.HasValue && !_disposed)
                {
                    OnPrepareForSleep(n.Value);
                }
            },
            ObserverFlags.None,
            emitOnCapturedContext: false).ConfigureAwait(false);
        await TakeDelayAsync().ConfigureAwait(false);
    }

    private void OnPrepareForSleep(bool goingToSleep)
    {
        try
        {
            if (goingToSleep)
            {
                _sleeping();
                Thread.Sleep(200); // for the message to get out
                Interlocked.Exchange(ref _delay, null)?.Dispose(); // now it may sleep
            }
            else
            {
                _awake();
                _ = RetakeDelayAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Handling sleep or waking up failed", ex);
        }
    }

    private async Task RetakeDelayAsync()
    {
        try
        {
            await TakeDelayAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Info($"The system won't wait for Ready KVM the next time it sleeps: {ex.Message}");
        }
    }

    /// <summary>While this is held, going to sleep waits a moment for Ready KVM (a few seconds at most).</summary>
    private async Task TakeDelayAsync()
    {
        var handle = await _connection!.CallMethodAsync(InhibitCall(_connection), (m, _) => m.GetBodyReader().ReadHandle<SafeFileHandle>(), null).ConfigureAwait(false);
        Interlocked.Exchange(ref _delay, handle)?.Dispose();
        if (_disposed)
        {
            Interlocked.Exchange(ref _delay, null)?.Dispose();
        }
    }

    private static MessageBuffer OwnerCall(DBusConnection connection)
    {
        var writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s");
            writer.WriteString(Bus);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static MessageBuffer InhibitCall(DBusConnection connection)
    {
        var writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Bus, BusPath, Manager, "Inhibit", "ssss");
            writer.WriteString("sleep");
            writer.WriteString("Ready KVM");
            writer.WriteString("Tells your other PCs that this one goes to sleep");
            writer.WriteString("delay");
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }
}
