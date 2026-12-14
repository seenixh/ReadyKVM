using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Windows.Updates;

namespace ReadyKvm.App.Services;

/// <summary>
/// What the Updates card needs from Ready KVM: its settings and log, and when an update must wait. Ready KVM never
/// updates in the middle of using your PCs, since it closes for about a minute while Setup runs.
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

    public string? BusyReason(bool downloaded)
    {
        var engine = _host.Engine;
        var waits = downloaded ? " The update is downloaded and waits: click Download and install again then." : "";
        if (engine.ControlledBy is var by && by != Guid.Empty)
        {
            return $"{NameOf(by)} is using this PC through Ready KVM right now. Updating closes Ready KVM for about a minute, " +
                   "which would cut it off, so Ready KVM doesn't update now. Click Download and install with this PC's own keyboard " +
                   "and mouse. (To update from here anyway, run the installer from the release page.)";
        }

        if (engine.ActiveMachine is var active && active != _host.LocalId)
        {
            return $"Your keyboard and mouse are on {NameOf(active)} right now, so Ready KVM doesn't update in the middle of that." +
                   (downloaded ? " The update is downloaded and waits: click Download and install again when you're back on this PC." : "");
        }

        if (_host.Files.IsBusy || engine.IsReceivingDrag)
        {
            return "Files are being copied between your PCs. Ready KVM updates once they're done." + waits;
        }

        return null;
    }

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

    private string NameOf(Guid id) => _host.Peers.Get(id)?.Name ?? "Another PC";
}
