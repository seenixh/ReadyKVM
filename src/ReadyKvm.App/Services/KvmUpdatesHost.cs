using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Updates;
using ReadyKvm.Windows.Updates;

namespace ReadyKvm.App.Services;

/// <summary>
/// What the Updates card needs from Ready KVM: its settings and log, and the warning when an update would interrupt PCs
/// that are using each other, since Ready KVM closes for about a minute while Setup runs.
/// </summary>
public sealed class KvmUpdatesHost : IUpdatesHost
{
    private readonly ReadyKvmHost _host;

    public KvmUpdatesHost(ReadyKvmHost host) => _host = host;

    public string AppName => "Ready KVM";

    public string DataFolder => _host.DataDirectory;

    public bool CheckForUpdates
    {
        get => _host.Settings.Current.CheckForUpdates;
        set => _host.Settings.Update(s => s.CheckForUpdates = value);
    }

    public bool AsksForApproval => !ProjectLinks.IsElevated;

    public string NoticeWhere => "Click here, or open Settings, to see what's new and install it.";

    public string HowText =>
        "Windows asks for administrator approval. Then Ready KVM closes, Setup installs the new version, and Ready KVM opens " +
        "again. Your settings, pairings and approvals are kept. Your other PCs lose this one for about a minute and connect " +
        "again by themselves.";

    public UpdateWarning? WouldInterrupt()
    {
        var warning = UpdateWarning.For(_host, "about a minute");
        return warning is not null && _host.Engine.ControlledBy != Guid.Empty && AsksForApproval && !ServiceSetup.IsRunning()
            ? warning with
            {
                Text = warning.Text + "\n\nWindows asks for administrator approval first. Only this PC's own keyboard and mouse can give it, " +
                       "because \"Use this PC's lock screen and admin windows from other PCs\" is off in Settings.",
            }
            : warning;
    }

    public bool Confirm(UpdateWarning warning) =>
        Reports.Ask(UpdateWarning.Title, warning.Text, UpdateWarning.GoAhead, UpdateWarning.NotNow);

    public void Log(string text, bool warning = false)
    {
        if (warning)
        {
            Core.Diagnostics.Log.Warn(text);
        }
        else
        {
            Core.Diagnostics.Log.Info(text);
        }
    }
}
