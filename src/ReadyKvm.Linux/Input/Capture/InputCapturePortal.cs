using Microsoft.Win32.SafeHandles;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Linux.Clipboard;
using Tmds.DBus.Protocol;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// The desktop's input capture portal (org.freedesktop.portal.InputCapture), as GNOME offers it: an app asks for
/// "pointer barriers" along screen edges, and when the pointer pushes against one, the desktop hands the mouse and
/// keyboard to the app (over an EI connection) until the app gives them back. One instance is one session.
/// </summary>
internal interface IInputCapturePortal : IDisposable
{
    /// <summary>Things that happen to the session, on the portal's own thread.</summary>
    event Action<PortalSignal>? Signal;

    /// <summary>
    /// Connects and checks the portal is there. Returns its version. Throws <see cref="PortalUnavailableException"/>
    /// when this desktop has no input capture.
    /// </summary>
    uint Connect();

    /// <summary>
    /// Opens a session for <paramref name="capabilities"/>. The desktop may ask the user first (it waits for that).
    /// Throws <see cref="PortalDeniedException"/> if the user says no.
    /// </summary>
    PortalSession CreateSession(uint capabilities, string? restoreToken, CancellationToken cancel);

    /// <summary>The connection the captured mouse and keyboard come through (the EI protocol).</summary>
    IWaylandSocket ConnectToEis();

    /// <summary>The screens, in the desktop's coordinates.</summary>
    PortalZones GetZones();

    /// <summary>Sets the barriers (which suspends the session until <see cref="Enable"/>). Returns the ids refused.</summary>
    IReadOnlyList<uint> SetPointerBarriers(IReadOnlyList<PortalBarrier> barriers, uint zoneSet);

    void Enable();

    void Disable();

    /// <summary>Gives the mouse and keyboard back, with the pointer at <paramref name="cursor"/> (desktop coordinates).</summary>
    void Release(uint activationId, (double X, double Y)? cursor);
}

/// <summary>An open session: what the desktop allowed, and a token to skip its question next time (if it gave one).</summary>
internal sealed record PortalSession(uint Capabilities, string? RestoreToken);

/// <summary>The screens (desktop coordinates) and the number that identifies this arrangement.</summary>
internal sealed record PortalZones(IReadOnlyList<ScreenRect> Zones, uint ZoneSet);

/// <summary>
/// A barrier along a screen edge, from (X1, Y1) to (X2, Y2), both ends included: x1 == x2 for an upright one,
/// y1 == y2 for a level one. A right or bottom edge is one past the last pixel (x = left + width).
/// </summary>
internal sealed record PortalBarrier(uint Id, int X1, int Y1, int X2, int Y2);

internal abstract record PortalSignal;

/// <summary>The desktop stopped capturing for now; <see cref="IInputCapturePortal.Enable"/> starts it again.</summary>
internal sealed record PortalDisabled : PortalSignal;

/// <summary>The pointer pushed against a barrier: the app has the mouse and keyboard now.</summary>
internal sealed record PortalActivated(uint ActivationId, double X, double Y, uint? BarrierId) : PortalSignal;

/// <summary>The desktop took the mouse and keyboard back.</summary>
internal sealed record PortalDeactivated(uint ActivationId) : PortalSignal;

/// <summary>The screens changed: get them again and set the barriers again.</summary>
internal sealed record PortalZonesChanged(uint ZoneSet) : PortalSignal;

/// <summary>The session (or the connection to the portal) ended.</summary>
internal sealed record PortalClosed(string Reason) : PortalSignal;

/// <summary>This desktop has no input capture portal.</summary>
internal sealed class PortalUnavailableException(string message) : Exception(message);

/// <summary>The user said no when the desktop asked.</summary>
internal sealed class PortalDeniedException(string message) : Exception(message);

/// <summary>
/// The input capture portal over D-Bus (Tmds.DBus.Protocol, which Avalonia already brings). Calls block the
/// caller's thread; signals arrive on the D-Bus library's threads.
/// </summary>
internal sealed class DBusInputCapturePortal : IInputCapturePortal
{
    private const string PortalBus = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string InputCapture = "org.freedesktop.portal.InputCapture";
    private const string RequestInterface = "org.freedesktop.portal.Request";
    private const string SessionInterface = "org.freedesktop.portal.Session";
    private const string AppId = "readykvm"; // readykvm.desktop, which install.sh puts in ~/.local/share/applications
    private const uint PersistUntilRevoked = 2;

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    private readonly List<IDisposable> _watchers = [];
    private DBusConnection? _connection;
    private string _owner = string.Empty;
    private string _sender = string.Empty;
    private string? _session;
    private uint _version;
    private int _tokens;
    private volatile bool _disposed;

    private delegate void WriteArgs(ref MessageWriter writer);

    public event Action<PortalSignal>? Signal;

    public uint Connect()
    {
        var address = DBusAddress.Session;
        if (string.IsNullOrEmpty(address))
        {
            throw new PortalUnavailableException("the desktop's session bus wasn't found (Ready KVM needs to run in your desktop session)");
        }

        _connection = new DBusConnection(address);
        Wait(_connection.ConnectAsync().AsTask());
        _sender = (_connection.UniqueName ?? throw new IOException("no name on the session bus")).TrimStart(':').Replace('.', '_');

        // Tell the portal which app this is (newer portals), so its question names Ready KVM. Older ones don't know
        // this call, and it isn't needed.
        try
        {
            Call(PortalBus, PortalPath, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", (ref MessageWriter w) =>
            {
                w.WriteString(AppId);
                WriteOptions(ref w);
            });
        }
        catch (DBusErrorReplyException)
        {
        }

        try
        {
            _version = GetProperty("version");
            var capabilities = GetProperty("SupportedCapabilities");
            if ((capabilities & PortalCapture.PointerCapability) == 0)
            {
                throw new PortalUnavailableException("the desktop's input capture doesn't offer the mouse");
            }
        }
        catch (DBusErrorReplyException ex)
        {
            Log.Info($"Input capture portal: {ex.ErrorName}: {ex.ErrorMessage}");
            throw new PortalUnavailableException(PortalCapture.NoPortalMessage);
        }

        _owner = Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s", (ref MessageWriter w) => w.WriteString(PortalBus), (m, _) => m.GetBodyReader().ReadString());
        Watch("Disabled", _ => new PortalDisabled());
        Watch("Activated", o => new PortalActivated(
            Get(o, "activation_id")?.GetUInt32() ?? 0,
            Get(o, "cursor_position")?.GetItem(0).GetDouble() ?? double.NaN,
            Get(o, "cursor_position")?.GetItem(1).GetDouble() ?? double.NaN,
            Get(o, "barrier_id")?.GetUInt32()));
        Watch("Deactivated", o => new PortalDeactivated(Get(o, "activation_id")?.GetUInt32() ?? 0));
        Watch("ZonesChanged", o => new PortalZonesChanged(Get(o, "zone_set")?.GetUInt32() ?? 0));
        _ = _connection.DisconnectedAsync().ContinueWith(
            t =>
            {
                if (!_disposed)
                {
                    Signal?.Invoke(new PortalClosed("the connection to the desktop's session bus ended"));
                }
            },
            TaskScheduler.Default);
        return _version;
    }

    public PortalSession CreateSession(uint capabilities, string? restoreToken, CancellationToken cancel)
    {
        if (_version >= 2)
        {
            try
            {
                return CreateAndStart(capabilities, restoreToken, cancel);
            }
            catch (Exception ex) when (ex is DBusErrorReplyException or IOException or InvalidOperationException or KeyNotFoundException)
            {
                // Version 2 is new; the first way still works.
                Log.Info($"Input capture portal: starting a session the newer way failed ({ex.Message}); trying the first way");
                CloseSession();
            }
        }

        var token = NewToken();
        var (code, results) = Request(
            "CreateSession",
            "sa{sv}",
            (ref MessageWriter w) =>
            {
                w.WriteString(string.Empty); // no parent window
                WriteOptions(
                    ref w,
                    ("handle_token", VariantValue.String(token)),
                    ("session_handle_token", VariantValue.String(NewToken())),
                    ("capabilities", VariantValue.UInt32(capabilities)));
            },
            token,
            Timeout.InfiniteTimeSpan, // the desktop may be asking the user
            cancel);
        Check(code);
        SetSession(PathOrString(results["session_handle"]));
        return new PortalSession(Get(results, "capabilities")?.GetUInt32() ?? capabilities, null);
    }

    public IWaylandSocket ConnectToEis()
    {
        var fd = Call(PortalBus, PortalPath, InputCapture, "ConnectToEIS", "oa{sv}", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(Session);
            WriteOptions(ref w);
        }, (m, _) =>
        {
            using var handle = m.GetBodyReader().ReadHandle<SafeFileHandle>();
            var raw = (int)handle.DangerousGetHandle();
            handle.SetHandleAsInvalid(); // the socket below owns it now
            return raw;
        });
        return UnixWaylandSocket.FromFd(fd);
    }

    public PortalZones GetZones()
    {
        var token = NewToken();
        var (code, results) = Request("GetZones", "oa{sv}", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(Session);
            WriteOptions(ref w, ("handle_token", VariantValue.String(token)));
        }, token, CallTimeout, CancellationToken.None);
        Check(code);
        var zones = new List<ScreenRect>();
        if (Get(results, "zones") is { } list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var zone = Unwrap(list.GetItem(i));
                var width = (int)zone.GetItem(0).GetUInt32();
                var height = (int)zone.GetItem(1).GetUInt32();
                var x = zone.GetItem(2).GetInt32();
                var y = zone.GetItem(3).GetInt32();
                zones.Add(new ScreenRect(x, y, x + width, y + height));
            }
        }

        return new PortalZones(zones, Get(results, "zone_set")?.GetUInt32() ?? 0);
    }

    public IReadOnlyList<uint> SetPointerBarriers(IReadOnlyList<PortalBarrier> barriers, uint zoneSet)
    {
        var token = NewToken();
        var (code, results) = Request("SetPointerBarriers", "oa{sv}aa{sv}u", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(Session);
            WriteOptions(ref w, ("handle_token", VariantValue.String(token)));
            var array = w.WriteArrayStart(DBusType.Array);
            foreach (var b in barriers)
            {
                WriteOptions(
                    ref w,
                    ("barrier_id", VariantValue.UInt32(b.Id)),
                    ("position", VariantValue.Struct(VariantValue.Int32(b.X1), VariantValue.Int32(b.Y1), VariantValue.Int32(b.X2), VariantValue.Int32(b.Y2))));
            }

            w.WriteArrayEnd(array);
            w.WriteUInt32(zoneSet);
        }, token, CallTimeout, CancellationToken.None);
        Check(code);
        if (Get(results, "failed_barriers") is not { } failed)
        {
            return [];
        }

        var ids = new List<uint>();
        for (var i = 0; i < failed.Count; i++)
        {
            ids.Add(Unwrap(failed.GetItem(i)).GetUInt32());
        }

        return ids;
    }

    public void Enable() => SessionCall("Enable");

    public void Disable() => SessionCall("Disable");

    public void Release(uint activationId, (double X, double Y)? cursor)
    {
        var options = new List<(string, VariantValue)> { ("activation_id", VariantValue.UInt32(activationId)) };
        if (cursor is { } c)
        {
            options.Add(("cursor_position", VariantValue.Struct(VariantValue.Double(c.X), VariantValue.Double(c.Y))));
        }

        Call(PortalBus, PortalPath, InputCapture, "Release", "oa{sv}", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(Session);
            WriteOptions(ref w, [.. options]);
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CloseSession();
        _disposed = true;
        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }

        _connection?.Dispose();
    }

    // ---- the version 2 way: a session first, then Start (which can be remembered) -------------------------------

    private PortalSession CreateAndStart(uint capabilities, string? restoreToken, CancellationToken cancel)
    {
        var created = Call(PortalBus, PortalPath, InputCapture, "CreateSession2", "a{sv}", (ref MessageWriter w) =>
            WriteOptions(ref w, ("session_handle_token", VariantValue.String(NewToken()))),
            (m, _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue());
        SetSession(PathOrString(Unwrap(created["session_handle"])));

        var token = NewToken();
        var options = new List<(string, VariantValue)>
        {
            ("handle_token", VariantValue.String(token)),
            ("capabilities", VariantValue.UInt32(capabilities)),
            ("persist_mode", VariantValue.UInt32(PersistUntilRevoked)),
        };
        if (!string.IsNullOrEmpty(restoreToken))
        {
            options.Add(("restore_token", VariantValue.String(restoreToken)));
        }

        var (code, results) = Request("Start", "osa{sv}", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(Session);
            w.WriteString(string.Empty);
            WriteOptions(ref w, [.. options]);
        }, token, Timeout.InfiniteTimeSpan, cancel);
        Check(code);
        return new PortalSession(Get(results, "capabilities")?.GetUInt32() ?? capabilities, Get(results, "restore_token")?.GetString());
    }

    // ---- D-Bus helpers ------------------------------------------------------------------------------------------

    private string Session => _session ?? throw new InvalidOperationException("no input capture session");

    private DBusConnection Connection => _connection ?? throw new InvalidOperationException("not connected");

    private string NewToken() => $"readykvm{Environment.ProcessId}_{Interlocked.Increment(ref _tokens)}";

    private static void Check(uint code)
    {
        switch (code)
        {
            case 0:
                return;
            case 1:
                throw new PortalDeniedException(PortalCapture.DeniedMessage);
            default:
                throw new IOException("the desktop couldn't share its mouse and keyboard");
        }
    }

    private void SetSession(string path)
    {
        _session = path;
        _watchers.Add(Wait(Connection.WatchSignalAsync(
            _owner,
            path,
            SessionInterface,
            "Closed",
            (m, _) => 0,
            (Notification<int> n) =>
            {
                if (n.HasValue && !_disposed)
                {
                    Signal?.Invoke(new PortalClosed("the desktop ended the input capture session"));
                }
            },
            ObserverFlags.None,
            emitOnCapturedContext: false).AsTask()));
    }

    private void CloseSession()
    {
        if (_session is not { } session || _connection is null)
        {
            return;
        }

        _session = null;
        try
        {
            Call(PortalBus, session, SessionInterface, "Close", null, null);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
            // It ended already.
        }
    }

    private void SessionCall(string method) =>
        Call(PortalBus, PortalPath, InputCapture, method, "oa{sv}", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(Session);
            WriteOptions(ref w);
        });

    private uint GetProperty(string name) =>
        Call(PortalBus, PortalPath, "org.freedesktop.DBus.Properties", "Get", "ss", (ref MessageWriter w) =>
        {
            w.WriteString(InputCapture);
            w.WriteString(name);
        }, (m, _) => Unwrap(m.GetBodyReader().ReadVariantValue()).GetUInt32());

    /// <summary>Watches one of the session's signals: (o session_handle, a{sv} options).</summary>
    private void Watch(string name, Func<Dictionary<string, VariantValue>, PortalSignal> make)
    {
        _watchers.Add(Wait(Connection.WatchSignalAsync(
            _owner,
            PortalPath,
            InputCapture,
            name,
            (m, _) =>
            {
                var reader = m.GetBodyReader();
                return (Session: reader.ReadObjectPathAsString(), Options: reader.ReadDictionaryOfStringToVariantValue());
            },
            (Notification<(string Session, Dictionary<string, VariantValue> Options)> n) =>
            {
                if (!n.HasValue || _disposed || n.Value.Session != _session)
                {
                    return;
                }

                var value = n.Value;

                PortalSignal signal;
                try
                {
                    signal = make(value.Options);
                }
                catch (Exception readError)
                {
                    Log.Warn($"Input capture portal: couldn't read {name}: {readError.Message}");
                    return;
                }

                Signal?.Invoke(signal);
            },
            ObserverFlags.None,
            emitOnCapturedContext: false).AsTask()));
    }

    /// <summary>
    /// Calls a method that answers later, with a Response signal on a request object. The watch starts before the
    /// call, at the path the portal will use, so the answer can't be missed.
    /// </summary>
    private (uint Code, Dictionary<string, VariantValue> Results) Request(
        string method,
        string signature,
        WriteArgs args,
        string token,
        TimeSpan timeout,
        CancellationToken cancel)
    {
        var expected = $"/org/freedesktop/portal/desktop/request/{_sender}/{token}";
        var response = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchers = new List<IDisposable>();
        void WatchResponse(string path) =>
            watchers.Add(Wait(Connection.WatchSignalAsync(
                _owner,
                path,
                RequestInterface,
                "Response",
                (m, _) =>
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
                },
                (Notification<(uint, Dictionary<string, VariantValue>)> n) =>
                {
                    if (n.HasValue)
                    {
                        response.TrySetResult(n.Value);
                    }
                    else if (n.Exception is { } ex)
                    {
                        response.TrySetException(ex);
                    }
                },
                ObserverFlags.None,
                emitOnCapturedContext: false).AsTask()));

        try
        {
            WatchResponse(expected);
            var path = Call(PortalBus, PortalPath, InputCapture, method, signature, args, (m, _) => m.GetBodyReader().ReadObjectPathAsString());
            if (path != expected)
            {
                WatchResponse(path); // an old portal that picks its own path
            }

            return Wait(response.Task, timeout, cancel);
        }
        finally
        {
            foreach (var watcher in watchers)
            {
                watcher.Dispose();
            }
        }
    }

    private void Call(string destination, string path, string @interface, string member, string? signature, WriteArgs? args) =>
        Wait(Connection.CallMethodAsync(Build(destination, path, @interface, member, signature, args)));

    private T Call<T>(string destination, string path, string @interface, string member, string? signature, WriteArgs? args, MessageValueReader<T> reader) =>
        Wait(Connection.CallMethodAsync(Build(destination, path, @interface, member, signature, args), reader, null));

    private MessageBuffer Build(string destination, string path, string @interface, string member, string? signature, WriteArgs? args)
    {
        // The writer is a struct: it's passed on by reference, never copied.
        var writer = Connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination, path, @interface, member, signature);
            args?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void WriteOptions(ref MessageWriter w, params (string Key, VariantValue Value)[] options)
    {
        var start = w.WriteDictionaryStart();
        foreach (var (key, value) in options)
        {
            w.WriteDictionaryEntryStart();
            w.WriteString(key);
            w.WriteVariant(value);
        }

        w.WriteDictionaryEnd(start);
    }

    private static VariantValue? Get(Dictionary<string, VariantValue> options, string key) =>
        options.TryGetValue(key, out var value) ? (VariantValue?)Unwrap(value) : null;

    private static VariantValue Unwrap(VariantValue value) => value.Type == VariantValueType.Variant ? Unwrap(value.GetVariantValue()) : value;

    private static string PathOrString(VariantValue value) =>
        Unwrap(value) is var v && v.Type == VariantValueType.ObjectPath ? v.GetObjectPathAsString() : v.GetString();

    private static void Wait(Task task)
    {
        try
        {
            task.WaitAsync(CallTimeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("the desktop didn't answer");
        }
    }

    private static T Wait<T>(Task<T> task) => Wait(task, CallTimeout, CancellationToken.None);

    private static T Wait<T>(Task<T> task, TimeSpan timeout, CancellationToken cancel)
    {
        try
        {
            return task.WaitAsync(timeout, cancel).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("the desktop didn't answer");
        }
    }
}
