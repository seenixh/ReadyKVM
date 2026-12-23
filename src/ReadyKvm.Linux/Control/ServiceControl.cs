using ReadyKvm.Core;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Security;
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Display;

namespace ReadyKvm.Linux.Control;

/// <summary>Carries out the window's requests in the background service, and describes what the service is doing.</summary>
internal sealed class ServiceControl
{
    public const int MaxNameLength = 64;

    private readonly ReadyKvmHost host;
    private readonly LinuxPlatform platform;
    private readonly LinuxClipboard clipboard;
    private readonly string screenFile;
    private readonly Func<string?> updateAvailable;
    private ClipboardTransfer? _transfer;

    public ServiceControl(ReadyKvmHost host, LinuxPlatform platform, LinuxClipboard clipboard, string screenFile, Func<string?> updateAvailable)
    {
        this.host = host;
        this.platform = platform;
        this.clipboard = clipboard;
        this.screenFile = screenFile;
        this.updateAvailable = updateAvailable;
        host.Clipboard.TransferChanged += t => Volatile.Write(ref _transfer, t.Done ? null : t);
    }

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

            case ControlCommand.Disconnect:
                host.Peers.Disconnect(PeerOf(request));
                break;

            case ControlCommand.Reconnect:
                host.Peers.Reconnect(PeerOf(request));
                break;

            case ControlCommand.Wake:
                host.Peers.Wake(PeerOf(request));
                break;

            case ControlCommand.LockAll:
                host.LockAll();
                break;

            case ControlCommand.CancelTransfer:
                host.Clipboard.CancelTransfer();
                break;

            case ControlCommand.Report:
                return new ControlResponse(Describe()) { Report = ReportLines() };

            case ControlCommand.Pause:
                host.SetManualPause(request.Flag ?? throw new ArgumentException("Say whether to pause."));
                break;

            case ControlCommand.SetOptions:
                Apply(request.Options ?? throw new ArgumentException("No settings were given."));
                break;

            case ControlCommand.SetScreen:
                SetScreen(request.Text);
                break;

            case ControlCommand.Pair:
                Pair(PeerOf(request), request.Key);
                break;

            case ControlCommand.Connect:
                Connect(request.Text, request.Key);
                break;

            case ControlCommand.Place:
            {
                var id = PeerOf(request);
                if (request.Row is null && request.Column is null)
                {
                    // The first free place.
                    var full = false;
                    host.UpdateLayout(l => full = !l.Contains(id) && !l.AddToFirstFree(id));
                    if (full)
                    {
                        throw new ArgumentException("The layout is full. Add a row or a column first.");
                    }

                    break;
                }

                var (row, column) = (request.Row ?? -1, request.Column ?? -1);
                host.UpdateLayout(l =>
                {
                    if (row < 0 || column < 0 || row >= l.Rows || column >= l.Columns)
                    {
                        throw new ArgumentException("That place isn't in the layout.");
                    }

                    l.Place(id, row, column);
                });
                break;
            }

            case ControlCommand.Unplace:
            {
                var id = PeerOf(request);
                if (id == host.LocalId)
                {
                    throw new ArgumentException("This PC stays in the layout.");
                }

                host.UpdateLayout(l => l.Remove(id));
                break;
            }

            case ControlCommand.ResizeLayout:
            {
                var rows = request.Row ?? throw new ArgumentException("Say how many rows.");
                var columns = request.Column ?? throw new ArgumentException("Say how many columns.");
                if (rows is < 1 or > MachineLayout.MaxRows || columns is < 1 or > MachineLayout.MaxColumns)
                {
                    throw new ArgumentException($"The layout can have 1 to {MachineLayout.MaxRows} rows and 1 to {MachineLayout.MaxColumns} columns.");
                }

                host.UpdateLayout(l => l.Resize(rows, columns));
                break;
            }

            case ControlCommand.WrapAround:
            {
                var wrap = request.Flag ?? throw new ArgumentException("Say whether to wrap around.");
                host.UpdateLayout(l => l.WrapAround = wrap);
                break;
            }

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
                .Where(p => p.Id != host.LocalId)
                .Select(p =>
                {
                    var blocked = s.BlockedPeers.Any(b => b.Id == p.Id);
                    return new PeerStatus(p.Id, p.Name, p.Address?.ToString(), p.IsConnected, AppInfo.Describe(p, blocked),
                        s.ApprovedPeers.Any(a => a.Id == p.Id) || s.KnownPeers.Any(k => k.Id == p.Id))
                    {
                        CanPair = !p.IsConnected && p.Address is not null && !blocked
                            && p.State is not (PeerState.Connecting or PeerState.IdentityMismatch or PeerState.Blocked or PeerState.Disconnected),
                        InLayout = host.Layout.Contains(p.Id),
                        Blocked = blocked,
                        Disconnected = !blocked && p.State == PeerState.Disconnected,
                        CanWake = !blocked && !p.IsWaking && p.State is PeerState.Unreachable or PeerState.Available or PeerState.Connecting
                            && host.Peers.CanWake(p.Id),
                    };
                })
                .ToList(),
            Approved = s.ApprovedPeers.Select(a => new ApprovedStatus(a.Id, a.Name, a.ApprovedUtc, a.PairingKey is not null)).ToList(),
            Blocked = s.BlockedPeers.Select(b => new BlockedStatus(b.Id, b.Name)).ToList(),
            Options = new ServiceOptions(
                s.ShareClipboard, s.ShareClipboardText, s.ShareClipboardImages, s.ShareClipboardFiles, s.MaxClipboardFilesMb,
                s.DragDropEnabled, s.MaxDragDropMb, s.EffectiveReceivedFolder, s.ShowNotifications, s.CheckForUpdates,
                s.ControlOtherPcs, s.BlockCornerSwitching, s.HotkeysEnabled, s.KeepPrivateCopies, s.CornerPixels, s.EdgeResistance,
                s.WakeSleepingPcs, s.LockTogether),
            UpdateAvailable = updateAvailable(),
            UpdateWaits = UpdateWaits(),
            Transfer = Volatile.Read(ref _transfer) is { } t
                ? new TransferStatus($"{t.What} from {t.SourceName}, {t.Progress:P0} of {Size(t.TotalBytes)}", t.Progress)
                : null,
            ControlMethod = platform.Capture?.Method,
            ControlProblem = s.ControlOtherPcs ? platform.Capture?.Problem is { } problem and not "starting" ? problem : null : null,
            ControlHint = s.ControlOtherPcs ? platform.Capture?.Hint : null,
            LinkedEdges = host.Engine.LinkedEdges().Select(e => e.ToString().ToLowerInvariant()).ToList(),
            PointerOn = host.Engine.ActiveMachine == host.LocalId ? null : host.Peers.Get(host.Engine.ActiveMachine)?.Name ?? "another PC",
            Layout = DescribeLayout(s),
        };
    }

    /// <summary>
    /// Installing an update restarts the service, which takes a few seconds: not something to do in the middle of using
    /// the PCs together, unless the user says so.
    /// </summary>
    private string? UpdateWaits()
    {
        var engine = host.Engine;
        if (host.Files.IsBusy || engine.IsReceivingDrag)
        {
            return "Files are being copied between your PCs, and updating would stop that.";
        }

        if (engine.ControlledBy is var by && by != Guid.Empty)
        {
            return $"{host.Peers.Get(by)?.Name ?? "Another PC"} is using this PC through Ready KVM right now. Updating sends the pointer back there, "
                + "and this PC connects again after a few seconds.";
        }

        return engine.ActiveMachine is var active && active != host.LocalId
            ? $"Your mouse and keyboard are on {host.Peers.Get(active)?.Name ?? "another PC"} right now. Updating brings them back to this PC, "
                + "and the other PCs connect again after a few seconds."
            : null;
    }

    /// <summary>What a report says about the service. The marks in it are those in the service's log.</summary>
    private List<string> ReportLines()
    {
        var capture = platform.Capture;
        IEnumerable<string> lines =
        [
            .. host.DescribeForReport(),
            $"Virtual input: {platform.Injector.Problem ?? "works"}; screens {platform.MonitorSource}",
            $"This PC's mouse and keyboard: {(!host.Settings.Current.ControlOtherPcs ? "used here only" : capture?.Problem is { } p ? $"can't control other PCs: {p}" : $"through {capture?.Method ?? "nothing"}")}",
            $"Clipboard: {clipboard.BackendName ?? "not reachable"}",
        ];
        return lines.Select(LogPrivacy.Scrub).ToList();
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{Math.Max(1, bytes / 1024)} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    /// <summary>The layout grid, as the window draws it.</summary>
    private LayoutStatus DescribeLayout(Core.Settings.AppSettings s)
    {
        var layout = host.Layout;
        var active = host.Engine.ActiveMachine;
        var controlledBy = host.Engine.ControlledBy;
        var cells = new List<LayoutCell>();
        for (var row = 0; row < layout.Rows; row++)
        {
            for (var column = 0; column < layout.Columns; column++)
            {
                var id = layout[row, column];
                if (id == Guid.Empty)
                {
                    cells.Add(new LayoutCell(row, column, null, string.Empty, string.Empty, "empty", false, false));
                    continue;
                }

                if (id == host.LocalId)
                {
                    var detail = controlledBy != Guid.Empty ? $"Used from {host.Peers.Get(controlledBy)?.Name ?? "another PC"}"
                        : host.Engine.IsSuspended ? "Sharing paused"
                        : Displays(host.Engine.LocalMonitors.Count);
                    cells.Add(new LayoutCell(row, column, id, s.MachineName, detail, host.Engine.IsSuspended ? "paused" : "self", true, active == id));
                    continue;
                }

                var peer = host.Peers.Get(id);
                var name = host.NameOf(id) ?? "Unknown PC";
                var (kind, text) = peer switch
                {
                    { IsConnected: true, Suspended: true } => ("paused", peer.SuspendReason ?? "Paused"),
                    { IsConnected: true } => ("online", Displays(peer.Monitors.Count)),
                    { State: PeerState.KeyMismatch } => ("offline", "Key doesn't match"),
                    { State: PeerState.Disconnected } => ("offline", "Disconnected"),
                    { IsWaking: true } => ("offline", "Waking it up…"),
                    { Asleep: true } => ("offline", "Asleep"),
                    _ => ("offline", "Offline"),
                };
                cells.Add(new LayoutCell(row, column, id, name, text, kind, false, active == id));
            }
        }

        return new LayoutStatus(layout.Rows, layout.Columns, layout.WrapAround, cells);
    }

    private static string Displays(int count) => count == 1 ? "1 display" : $"{count} displays";

    /// <summary>Pairs with a PC that uses another security key: this PC keeps its own, and other pairings stay.</summary>
    private void Pair(Guid id, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !SecurityKey.IsValid(key))
        {
            throw new ArgumentException($"Enter the key shown on that PC (at least {SecurityKey.MinimumLength} letters and digits).");
        }

        var peer = host.Peers.Get(id) ?? throw new ArgumentException("That PC isn't on the network now.");
        if (peer.Address is null)
        {
            throw new ArgumentException("That PC's address isn't known yet. Try again in a few seconds.");
        }

        Wait(host.Peers.ConnectManualAsync($"{peer.Address}:{peer.Port}", key));
    }

    private void Connect(string? address, string? key)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            throw new ArgumentException("Enter the other PC's address or name.");
        }

        if (!string.IsNullOrWhiteSpace(key) && !SecurityKey.IsValid(key))
        {
            throw new ArgumentException($"A security key needs at least {SecurityKey.MinimumLength} letters or digits.");
        }

        Wait(host.Peers.ConnectManualAsync(address, string.IsNullOrWhiteSpace(key) ? null : key));
    }

    /// <summary>Waits a few seconds for a connection: the window shows how it went either way (the PC's state).</summary>
    private static void Wait(Task<string?> connecting)
    {
        if (connecting.Wait(TimeSpan.FromSeconds(4)) && connecting.Result is { } error)
        {
            throw new InvalidOperationException(error);
        }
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
            s.ControlOtherPcs = o.ControlOtherPcs;
            s.BlockCornerSwitching = o.BlockCorners;
            s.HotkeysEnabled = o.Hotkeys;
            s.KeepPrivateCopies = o.KeepPrivateCopies;
            s.CornerPixels = Math.Clamp(o.CornerPixels, 1, 200);
            s.EdgeResistance = o.EdgeResistance;
            s.WakeSleepingPcs = o.WakeSleepingPcs;
            s.LockTogether = o.LockTogether;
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
