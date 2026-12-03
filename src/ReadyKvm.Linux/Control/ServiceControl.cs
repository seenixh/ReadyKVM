using ReadyKvm.Core;
using ReadyKvm.Core.Security;
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Display;

namespace ReadyKvm.Linux.Control;

/// <summary>Carries out the window's requests in the background service, and describes what the service is doing.</summary>
internal sealed class ServiceControl(ReadyKvmHost host, LinuxPlatform platform, LinuxClipboard clipboard, string screenFile, Func<string?> updateAvailable)
{
    public const int MaxNameLength = 64;

    public ControlResponse Handle(ControlRequest request)
    {
        switch (request.Command)
        {
            case ControlCommand.Status:
                break;

            case ControlCommand.Rename:
            {
                var name = request.Text?.Trim();
                if (name is { Length: > MaxNameLength })
                {
                    throw new ArgumentException($"Please use a name of {MaxNameLength} characters or fewer.");
                }

                host.Settings.Update(s => s.MachineNameOverride = string.IsNullOrWhiteSpace(name) ? null : name);
                host.Peers.BroadcastLocalInfo();
                break;
            }

            case ControlCommand.SetKey:
                host.SetSecurityKey(request.Text ?? throw new ArgumentException("Enter a security key."));
                break;

            case ControlCommand.NewKey:
                host.SetSecurityKey(SecurityKey.Generate());
                break;

            case ControlCommand.Forget:
                host.ForgetPeer(PeerOf(request));
                break;

            case ControlCommand.Unblock:
                host.Peers.Unblock(PeerOf(request));
                break;

            case ControlCommand.Pause:
                host.SetManualPause(request.Flag ?? throw new ArgumentException("Say whether to pause."));
                break;

            case ControlCommand.SetOptions:
                Apply(request.Options ?? throw new ArgumentException("No settings were given."));
                break;

            case ControlCommand.SetScreen:
                SetScreen(request.Text);
                break;

            default:
                throw new ArgumentException($"Unknown request {request.Command}.");
        }

        return new ControlResponse(Describe());
    }

    public ServiceStatus Describe()
    {
        var s = host.Settings.Current;
        var controller = host.Engine.ControlledBy;
        return new ServiceStatus
        {
            Version = AppInfo.Version,
            MachineName = s.MachineName,
            Renamed = !string.IsNullOrWhiteSpace(s.MachineNameOverride),
            MachineId = s.MachineId,
            SecurityKey = s.SecurityKey,
            Addresses = AppInfo.Addresses(),
            TcpPort = host.Peers.ListenPort,
            DiscoveryPort = s.DiscoveryPort,
            Screen = $"{string.Join(", ", platform.GetMonitors())} ({platform.MonitorSource})",
            ScreenOverride = ReadScreenOverride(),
            InputProblem = platform.Injector.Problem,
            NetworkProblem = host.Peers.StartupError,
            Clipboard = clipboard.BackendName,
            Paused = host.Status == SharingStatus.PausedByUser,
            ControlledBy = controller == Guid.Empty ? null : host.Peers.Get(controller)?.Name ?? "another PC",
            Peers = host.Peers.Peers
                .Select(p => new PeerStatus(p.Id, p.Name, p.Address?.ToString(), p.IsConnected, AppInfo.Describe(p),
                    s.ApprovedPeers.Any(a => a.Id == p.Id) || s.KnownPeers.Any(k => k.Id == p.Id)))
                .ToList(),
            Approved = s.ApprovedPeers.Select(a => new ApprovedStatus(a.Id, a.Name, a.ApprovedUtc, a.PairingKey is not null)).ToList(),
            Blocked = s.BlockedPeers.Select(b => new BlockedStatus(b.Id, b.Name)).ToList(),
            Options = new ServiceOptions(
                s.ShareClipboard, s.ShareClipboardText, s.ShareClipboardImages, s.ShareClipboardFiles, s.MaxClipboardFilesMb,
                s.DragDropEnabled, s.MaxDragDropMb, s.EffectiveReceivedFolder, s.ShowNotifications, s.CheckForUpdates),
            UpdateAvailable = updateAvailable(),
        };
    }

    private static Guid PeerOf(ControlRequest request) => request.Peer ?? throw new ArgumentException("No PC was given.");

    private void Apply(ServiceOptions o)
    {
        var folder = string.IsNullOrWhiteSpace(o.ReceivedFilesFolder) ? null : o.ReceivedFilesFolder.Trim();
        if (folder is not null && !Path.IsPathFullyQualified(folder))
        {
            throw new ArgumentException("Choose a folder by its full path.");
        }

        host.Settings.Update(s =>
        {
            s.ShareClipboard = o.ShareClipboard;
            s.ShareClipboardText = o.ShareText;
            s.ShareClipboardImages = o.ShareImages;
            s.ShareClipboardFiles = o.ShareFiles;
            s.MaxClipboardFilesMb = Math.Clamp(o.MaxClipboardFilesMb, 1, 1_000_000);
            s.DragDropEnabled = o.DragDrop;
            s.MaxDragDropMb = Math.Clamp(o.MaxDragDropMb, 1, 1_000_000);

            // The default folder stays the default (null), so it follows the user's home folder.
            s.ReceivedFilesFolder = folder is null || folder == new Core.Settings.AppSettings().EffectiveReceivedFolder ? null : folder;
            s.ShowNotifications = o.ShowNotifications;
            s.CheckForUpdates = o.CheckForUpdates;
        });
    }

    /// <summary>Sets the screen layout by hand, or goes back to detecting it (null). The service reads it within 5 seconds.</summary>
    private void SetScreen(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "auto")
        {
            File.Delete(screenFile);
            return;
        }

        if (LinuxDisplays.Parse(text) is null)
        {
            throw new ArgumentException("Write the size as WIDTHxHEIGHT, like 1920x1080, or WIDTHxHEIGHT+LEFT+TOP for each monitor.");
        }

        File.WriteAllText(screenFile, text.Trim() + "\n");
    }

    private string? ReadScreenOverride()
    {
        try
        {
            return File.Exists(screenFile) ? File.ReadAllText(screenFile).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
