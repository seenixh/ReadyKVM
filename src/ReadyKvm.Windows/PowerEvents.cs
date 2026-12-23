using System.Runtime.InteropServices;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Windows;

/// <summary>
/// Says when this PC goes to sleep and when it wakes, also on PCs with Modern Standby (Windows doesn't send those the
/// window message that .NET's own event waits for). The handlers run on a thread of Windows and must be quick.
/// </summary>
public sealed class PowerEvents : IDisposable
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x4, PbtApmResumeSuspend = 0x7, PbtApmResumeAutomatic = 0x12;

    private readonly Callback _callback; // kept: Windows holds only a pointer to it
    private readonly Action _sleeping;
    private readonly Action _awake;
    private IntPtr _registration;

    public PowerEvents(Action sleeping, Action awake)
    {
        _sleeping = sleeping;
        _awake = awake;
        _callback = OnPowerEvent;
        var parameters = new SubscribeParameters { Callback = Marshal.GetFunctionPointerForDelegate(_callback) };
        var error = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref parameters, out _registration);
        if (error != 0)
        {
            Log.Warn($"Windows won't say when this PC sleeps (error {error}); it's noticed afterwards instead");
        }
    }

    private delegate uint Callback(IntPtr context, uint type, IntPtr setting);

    public void Dispose()
    {
        if (_registration != IntPtr.Zero)
        {
            PowerUnregisterSuspendResumeNotification(_registration);
            _registration = IntPtr.Zero;
        }

        GC.KeepAlive(_callback);
    }

    private uint OnPowerEvent(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            switch (type)
            {
                case PbtApmSuspend:
                    _sleeping();
                    break;
                case PbtApmResumeAutomatic or PbtApmResumeSuspend:
                    _awake();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Handling sleep or waking up failed", ex); // never let it out into Windows
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref SubscribeParameters recipient, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);
}
