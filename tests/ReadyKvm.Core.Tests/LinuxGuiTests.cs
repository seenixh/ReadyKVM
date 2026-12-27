using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Updates;
using ReadyKvm.Linux.Gui;
using ReadyKvm.Linux.Gui.ViewModels;
using ReadyKvm.Linux.Input.Capture;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// The Linux window: what it shows and sends, and that every page draws. Set READYKVM_SCREENSHOTS to a folder to
/// also save each page as a picture (light and dark).
/// </summary>
public sealed class LinuxGuiTests
{
    private static readonly Guid SelfId = Guid.NewGuid();
    private static readonly Guid DeskId = Guid.NewGuid();
    private static readonly Guid LaptopId = Guid.NewGuid();
    private static readonly Guid LivingRoomId = Guid.NewGuid();

    private static ServiceStatus SampleStatus(bool paused = false, string? controlledBy = null, string? inputProblem = null) => new()
    {
        Version = "0.6.0",
        MachineName = "steamdeck",
        MachineId = SelfId,
        SecurityKey = "K7QM-3XRW-PZ9D-HT4C",
        Addresses = ["192.168.1.42"],
        TcpPort = 51900,
        DiscoveryPort = 51901,
        Screen = "1280x800 (from the X server)",
        InputProblem = inputProblem,
        Clipboard = "Wayland clipboard",
        Paused = paused,
        ControlledBy = controlledBy,
        Peers =
        [
            new PeerStatus(DeskId, "GAMING-PC", "192.168.1.20", true, "connected (192.168.1.20)", true) { InLayout = true },
            new PeerStatus(LaptopId, "Work laptop", "192.168.1.31", false, "can't be reached", true) { InLayout = true },
            new PeerStatus(LivingRoomId, "Living room PC", "192.168.1.44", false, "uses another security key", false) { CanPair = true },
        ],
        ControlMethod = "Wayland",
        LinkedEdges = ["right"],
        Layout = new LayoutStatus(1, 3, false,
        [
            new LayoutCell(0, 0, SelfId, "steamdeck", "This PC", "self", true, true),
            new LayoutCell(0, 1, DeskId, "GAMING-PC", "Connected", "online", false, false),
            new LayoutCell(0, 2, LaptopId, "Work laptop", "Can't be reached", "offline", false, false),
        ]),
        Approved = [new ApprovedStatus(LaptopId, "Work laptop", new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc), true)],
        Blocked = [new BlockedStatus(Guid.NewGuid(), "Kitchen PC")],
        Options = new ServiceOptions(true, true, true, true, 500, true, 4096, "/home/deck/Downloads/Ready KVM", true, true),
        UpdateAvailable = "0.6.1",
    };

    private sealed class FakeService : IServiceLink
    {
        public ServiceStatus? Status { get; set; } = SampleStatus();

        /// <summary>What was asked for, without the window's own look at the status every few seconds.</summary>
        public List<ControlRequest> Requests { get; } = [];

        public Func<ControlRequest, string?>? Refuse { get; set; }

        public Task<ControlResponse?> SendAsync(ControlRequest request)
        {
            if (request.Command != ControlCommand.Status)
            {
                Requests.Add(request);
            }

            if (Status is null)
            {
                return Task.FromResult<ControlResponse?>(null);
            }

            if (Refuse?.Invoke(request) is { } error)
            {
                return Task.FromResult<ControlResponse?>(new ControlResponse(null, error));
            }

            Status = request.Command switch
            {
                ControlCommand.Pause => Status with { Paused = request.Flag == true },
                ControlCommand.Rename => Status with { MachineName = request.Text ?? "steamdeck", Renamed = request.Text is not null },
                ControlCommand.SetOptions => Status with { Options = request.Options! },
                ControlCommand.Place => Status with { Layout = Place(Status, request.Peer!.Value, request.Row, request.Column) },
                ControlCommand.Unplace => Status with { Layout = Status.Layout! with { Cells = Status.Layout.Cells.Select(c => c.Id == request.Peer ? Empty(c.Row, c.Column) : c).ToList() } },
                ControlCommand.ResizeLayout => Status with { Layout = Resize(Status.Layout!, request.Row!.Value, request.Column!.Value) },
                ControlCommand.WrapAround => Status with { Layout = Status.Layout! with { WrapAround = request.Flag == true } },
                ControlCommand.Pair => Status with
                {
                    Peers = Status.Peers.Select(p => p.Id == request.Peer ? p with { Connected = true, Description = "connected", CanPair = false } : p).ToList(),
                },
                ControlCommand.Disconnect => Status with
                {
                    Peers = Status.Peers.Select(p => p.Id == request.Peer ? p with { Connected = false, Disconnected = true, Description = "disconnected until you reconnect" } : p).ToList(),
                },
                ControlCommand.Reconnect => Status with
                {
                    Peers = Status.Peers.Select(p => p.Id == request.Peer ? p with { Connected = true, Disconnected = false, Description = "connected" } : p).ToList(),
                },
                ControlCommand.Unblock => Status with
                {
                    Peers = Status.Peers.Select(p => p.Id == request.Peer ? p with { Blocked = false, Description = "seen on the network", CanPair = true } : p).ToList(),
                    Blocked = Status.Blocked.Where(b => b.Id != request.Peer).ToList(),
                },
                _ => Status,
            };
            return Task.FromResult<ControlResponse?>(new ControlResponse(Status) { Report = request.Command == ControlCommand.Report ? ["Sharing: on"] : null });
        }

        private static LayoutCell Empty(int row, int column) => new(row, column, null, string.Empty, string.Empty, "empty", false, false);

        private static LayoutStatus Place(ServiceStatus status, Guid id, int? row, int? column)
        {
            var layout = status.Layout!;
            var cells = layout.Cells.ToList();
            var target = row is { } r && column is { } c ? cells.Single(x => x.Row == r && x.Column == c) : cells.FirstOrDefault(x => x.Id is null);
            if (target is null)
            {
                return layout; // full
            }

            var from = cells.FirstOrDefault(x => x.Id == id);
            var name = status.Peers.FirstOrDefault(p => p.Id == id)?.Name ?? status.MachineName;
            var moved = new LayoutCell(target.Row, target.Column, id, name, from?.Detail ?? "Connected", from?.Kind ?? "online", id == status.MachineId, false);
            cells[cells.IndexOf(target)] = moved;
            if (from is not null)
            {
                // Whatever was there swaps places.
                cells[cells.IndexOf(from)] = target with { Row = from.Row, Column = from.Column };
            }

            return layout with { Cells = cells };
        }

        private static LayoutStatus Resize(LayoutStatus layout, int rows, int columns)
        {
            var cells = new List<LayoutCell>();
            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < columns; c++)
                {
                    cells.Add(layout.Cells.FirstOrDefault(x => x.Row == r && x.Column == c) ?? Empty(r, c));
                }
            }

            return new LayoutStatus(rows, columns, layout.WrapAround, cells);
        }
    }

    private sealed class FakeDesktop : IDesktop
    {
        public string? Copied { get; private set; }

        public List<string> Opened { get; } = [];

        public bool Restarted { get; private set; }

        public string LogFolder => "/home/deck/.config/readykvm/logs";

        public string SettingsFolder => "/home/deck/.config/readykvm";

        public Task CopyTextAsync(string text)
        {
            Copied = text;
            return Task.CompletedTask;
        }

        public void Open(string pathOrUrl) => Opened.Add(pathOrUrl);

        /// <summary>What the user answers to a question; every question is kept.</summary>
        public bool Answer { get; set; }

        public List<string> Asked { get; } = [];

        public Task<bool> ConfirmAsync(string title, string text, string goAhead, string notNow)
        {
            Asked.Add(text);
            return Task.FromResult(Answer);
        }

        public Task<string?> PickFolderAsync(string? current) => Task.FromResult<string?>("/home/deck/Received");

        public string? SaveTo { get; set; } = "/home/deck/Desktop/logs.txt";

        public IReadOnlyList<string>? Report { get; private set; }

        public Task<string?> PickSaveFileAsync(string title, string name) => Task.FromResult(SaveTo);

        public Task SaveLogsAsync(string path, IReadOnlyList<string>? service)
        {
            Report = service;
            return Task.CompletedTask;
        }

        public Task<bool?> StartsAtLoginAsync() => Task.FromResult<bool?>(true);

        public Task SetStartsAtLoginAsync(bool enabled) => Task.CompletedTask;

        public Task StartServiceAsync(bool restart = false) => Task.CompletedTask;

        public IReadOnlyList<string> RecentActivity(int lines) =>
        [
            "2026-12-03 09:14:02.118 [INFO ] Ready KVM 0.6.0 for Linux (SteamOS, KDE, Wayland)",
            "2026-12-03 09:14:02.530 [INFO ] Clipboard: Wayland clipboard",
            "2026-12-03 09:14:04.007 [INFO ] Other PCs:",
            "  GAMING-PC: connected (192.168.1.20)",
        ];

        public void Restart() => Restarted = true;
    }

    private sealed class FakeUpdates : IUpdates
    {
        public string CurrentVersion => "0.6.0";

        public bool Installed { get; private set; }

        /// <summary>What happens on the PC until the update is downloaded.</summary>
        public Action? WhileDownloading { get; set; }

        /// <summary>Already up to date: the check finds nothing newer.</summary>
        public bool UpToDate { get; init; }

        public UpdateMemory Memory { get; private set; } = new() { LastCheckUtc = DateTime.UtcNow.Date.AddHours(12).AddDays(-3) };

        public (bool Installed, string Text)? Outcome { get; set; }

        public void Skip(string? version) => Memory = Memory with { SkipVersion = version };

        public (bool Installed, string Text)? TakeOutcome() => Outcome;

        public Task<UpdateInfo?> CheckAsync(CancellationToken ct) => UpToDate ? Task.FromResult<UpdateInfo?>(null) : Task.FromResult<UpdateInfo?>(new UpdateInfo(
            new Version(0, 6, 1), "v0.6.1", $"{AppLinks.ReleasesUrl}/tag/v0.6.1",
            $"{AppLinks.DownloadPrefix}v0.6.1/ReadyKVM-0.6.1-linux-x64.tar.gz", "ReadyKVM-0.6.1-linux-x64.tar.gz", "ABCD")
        {
            Notes = "## What's new\n- **Faster** clipboard on KDE\n- Fixes `readykvm status` on SteamOS",
        });

        public async Task InstallAsync(UpdateInfo update, IProgress<UpdateProgress> status, Func<Task<bool>>? goAhead, CancellationToken ct)
        {
            WhileDownloading?.Invoke();
            if (goAhead is not null && !await goAhead())
            {
                throw new UpdateNotNowException();
            }

            Installed = true;
        }
    }

    // ---- what the window shows and sends ----------------------------------------------------------------------

    [Fact]
    public async Task The_status_card_says_what_Ready_KVM_is_doing()
    {
        var service = new FakeService();
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        Assert.Equal("Starting…", model.StatusTitle);

        await model.RefreshAsync();
        Assert.Equal("Ready", model.StatusTitle);
        Assert.Equal("Connected to GAMING-PC.", model.StatusDetail);
        Assert.True(model.StatusGood);
        Assert.Equal("Version 0.6.1 is available", model.UpdateHint);

        service.Status = SampleStatus(controlledBy: "GAMING-PC");
        await model.RefreshAsync();
        Assert.Equal("In use", model.StatusTitle);

        service.Status = SampleStatus(inputProblem: "This user isn't allowed to use /dev/uinput.");
        await model.RefreshAsync();
        Assert.Equal("Needs permission", model.StatusTitle);
        Assert.True(model.StatusBad);
        Assert.True(model.Devices.HasInputProblem);

        service.Status = null;
        await model.RefreshAsync();
        Assert.Equal("Not running", model.StatusTitle);
        Assert.True(model.NotRunning);
        Assert.True(model.CoverPage);
        model.Page = GuiPage.Settings;
        Assert.False(model.CoverPage);
    }

    [Fact]
    public async Task Pause_rename_and_settings_go_to_the_service()
    {
        var service = new FakeService();
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();

        model.PauseCommand.Execute(null);
        await Task.Yield();
        Assert.True(model.Paused);
        Assert.Equal("Resume", model.PauseText);
        Assert.Equal("Paused", model.StatusTitle);

        model.Devices.RenameCommand.Execute(null);
        Assert.True(model.Devices.EditingName);
        model.Devices.NameText = "  Living room Deck ";
        model.Devices.SaveNameCommand.Execute(null);
        await Task.Yield();
        Assert.Equal("Living room Deck", service.Requests.Last().Text);
        Assert.Equal("Living room Deck", model.Devices.MachineName);
        Assert.False(model.Devices.EditingName);

        // Two quick changes both count.
        model.Sharing.ShareImages = false;
        model.Settings.ShowNotifications = false;
        await Task.Yield();
        Assert.False(service.Status!.Options.ShareImages);
        Assert.False(service.Status.Options.ShowNotifications);
        Assert.False(model.Sharing.ShareImages);
    }

    [Fact]
    public async Task A_refused_change_is_explained_and_undone_on_screen()
    {
        var service = new FakeService { Refuse = r => r.Command == ControlCommand.SetOptions ? "Choose a folder by its full path." : null };
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();

        model.Sharing.ShareFiles = false;
        await Task.Yield();
        Assert.Equal("Choose a folder by its full path.", model.Problem);
        Assert.True(model.Sharing.ShareFiles);

        model.DismissProblemCommand.Execute(null);
        Assert.False(model.HasProblem);
    }

    [Fact]
    public async Task The_key_can_be_copied_and_only_a_real_key_can_be_used()
    {
        var desktop = new FakeDesktop();
        var model = new MainViewModel(new FakeService(), desktop, new FakeUpdates());
        await model.RefreshAsync();

        model.Security.CopyKeyCommand.Execute(null);
        await Task.Yield();
        Assert.Equal("K7QM-3XRW-PZ9D-HT4C", desktop.Copied);

        model.Security.OtherKey = "too short";
        Assert.False(model.Security.UseKeyCommand.CanExecute(null));
        model.Security.OtherKey = "AAAA-BBBB-CCCC-DDDD";
        Assert.True(model.Security.UseKeyCommand.CanExecute(null));

        Assert.Single(model.Security.Approved);
        Assert.Single(model.Security.Blocked);
        Assert.Equal(3, model.Devices.Peers.Count);
        Assert.Equal("GAMING-PC", model.Devices.Peers[0].Name);
    }

    [Fact]
    public async Task A_security_key_is_typed_without_its_dashes_and_comes_out_in_capitals()
    {
        await Session.Value.Dispatch(() =>
        {
            var service = new FakeService();
            var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates()) { Page = GuiPage.Devices };
            var window = new MainWindow(model) { Width = 1040, Height = 900 };
            window.Show();
            model.RefreshAsync().GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            var peer = model.Devices.Peers.Single(p => p.Id == LivingRoomId);
            peer.BeginPairCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var box = window.GetVisualDescendants().OfType<TextBox>()
                .Single(b => ReferenceEquals(b.DataContext, peer) && ReadyKvm.Linux.Gui.KeyEntry.GetIsKey(b));
            var blanks = Assert.IsType<ReadyKvm.Linux.Gui.KeyEntry.Blanks>(AdornerLayer.GetAdorner(box));
            Assert.Equal("____-____-____-____", blanks.Shown); // every dash shows before anything is typed
            SaveFrame(window.CaptureRenderedFrame()!, "key-box-empty");
            box.Focus();
            window.KeyTextInput("k7qm3xrw");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("K7QM-3XRW", box.Text);
            Assert.Equal(9, box.CaretIndex);
            Assert.Equal("-____-____", blanks.Shown);
            SaveFrame(window.CaptureRenderedFrame()!, "key-box-typing"); // draws the blanks (and fails if that throws)
            window.KeyTextInput("-pz9d");
            window.KeyTextInput("ht4c");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("K7QM-3XRW-PZ9D-HT4C", box.Text);
            Assert.Equal("K7QM-3XRW-PZ9D-HT4C", peer.PairKey);
            Assert.Equal(string.Empty, blanks.Shown); // all filled in

            // Pasted with spaces: the same.
            box.Text = "k7qm 3xrw pz9d ht4c";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("K7QM-3XRW-PZ9D-HT4C", peer.PairKey);
            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task A_PC_blocked_here_can_be_unblocked_from_the_Devices_page()
    {
        var kitchen = Guid.NewGuid();
        var service = new FakeService();
        service.Status = service.Status! with
        {
            Peers = [.. service.Status.Peers, new PeerStatus(kitchen, "Kitchen PC", "192.168.1.50", false, "blocked: it can't connect to this PC", false) { Blocked = true }],
            Blocked = [new BlockedStatus(kitchen, "Kitchen PC")],
        };
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();

        var item = model.Devices.Peers.Single(p => p.Id == kitchen);
        Assert.True(item.Blocked);
        Assert.False(item.ShowPair);
        Assert.Equal("Blocked: it can't connect to this PC", item.Detail);
        Assert.DoesNotContain(model.Devices.Peers, p => p.Id != kitchen && p.Blocked);

        item.UnblockCommand.Execute(null);
        await Task.Yield();
        var unblock = service.Requests.Last();
        Assert.Equal((ControlCommand.Unblock, kitchen), (unblock.Command, unblock.Peer));
        Assert.False(item.Blocked);
        Assert.True(item.ShowPair); // it can be paired again
    }

    [Fact]
    public async Task A_connected_PC_can_be_disconnected_and_reconnected_from_the_Devices_page()
    {
        var service = new FakeService();
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();
        var desk = model.Devices.Peers.Single(p => p.Id == DeskId);
        Assert.True(desk.CanDisconnect);
        Assert.False(desk.Disconnected);
        Assert.DoesNotContain(model.Devices.Peers, p => p.Id != DeskId && p.CanDisconnect); // only connected PCs

        desk.DisconnectCommand.Execute(null);
        await Task.Yield();
        var disconnect = service.Requests.Last();
        Assert.Equal((ControlCommand.Disconnect, DeskId), (disconnect.Command, disconnect.Peer));
        Assert.True(desk.Disconnected); // the Reconnect button shows instead
        Assert.False(desk.CanDisconnect);
        Assert.Equal("Disconnected until you reconnect", desk.Detail);

        desk.ReconnectCommand.Execute(null);
        await Task.Yield();
        var reconnect = service.Requests.Last();
        Assert.Equal((ControlCommand.Reconnect, DeskId), (reconnect.Command, reconnect.Peer));
        Assert.False(desk.Disconnected);
        Assert.True(desk.CanDisconnect);
    }

    [Fact]
    public async Task The_layout_can_be_arranged_from_this_PC()
    {
        var service = new FakeService();
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();
        var devices = model.Devices;

        Assert.Equal((1, 3), (devices.Rows, devices.Columns));
        Assert.Equal(["steamdeck", "GAMING-PC", "Work laptop"], devices.Cells.Select(c => c.Name));
        Assert.True(devices.Cells[0].IsSelf);
        Assert.True(devices.Cells[0].HasPointer);
        Assert.True(devices.Cells[1].IsPeerOnline);
        Assert.True(devices.Cells[2].IsOffline);
        Assert.False(devices.Cells[0].RemoveCommand.CanExecute(null)); // this PC stays in the layout
        Assert.Equal("Controls other PCs past the right edge (Wayland)", devices.MouseAndKeyboard);

        // A PC dropped on another place: they swap.
        await devices.MoveAsync(DeskId, 0, 2);
        var place = service.Requests.Last();
        Assert.Equal((ControlCommand.Place, DeskId, 0, 2), (place.Command, place.Peer, place.Row, place.Column));
        Assert.Equal(["steamdeck", "Work laptop", "GAMING-PC"], devices.Cells.Select(c => c.Name));

        // Dropped where it already is: nothing to send.
        var sent = service.Requests.Count;
        await devices.MoveAsync(DeskId, 0, 2);
        Assert.Equal(sent, service.Requests.Count);

        // While a PC is being dragged the places hold still (the tile stays under the pointer); letting go shows
        // what changed meanwhile.
        var shown = devices.Cells.ToList();
        devices.Dragging = true;
        await service.SendAsync(new ControlRequest(ControlCommand.Place) { Peer = LaptopId, Row = 0, Column = 0 });
        await model.RefreshAsync();
        Assert.Equal(shown, devices.Cells);
        devices.Dragging = false;
        Assert.Equal(["Work laptop", "steamdeck", "GAMING-PC"], devices.Cells.Select(c => c.Name));

        // Rows, columns and wrapping around.
        devices.AddRowCommand.Execute(null);
        await Task.Yield();
        Assert.Equal((2, 3), (devices.Rows, devices.Columns));
        Assert.Equal(6, devices.Cells.Count);
        devices.AddRowCommand.Execute(null);
        await Task.Yield();
        Assert.False(devices.AddRowCommand.CanExecute(null)); // 3 rows at most
        devices.RemoveRowCommand.Execute(null);
        await Task.Yield();
        Assert.Equal(2, devices.Rows);
        devices.WrapAround = true;
        await Task.Yield();
        Assert.True(devices.WrapAround);
        Assert.Equal(ControlCommand.WrapAround, service.Requests.Last().Command);

        // Out of the layout, and back in.
        devices.Cells.Single(c => c.Name == "Work laptop").RemoveCommand.Execute(null);
        await Task.Yield();
        Assert.DoesNotContain(devices.Cells, c => c.Name == "Work laptop");
    }

    [Fact]
    public async Task A_PC_with_another_key_can_be_paired_from_this_PC()
    {
        var service = new FakeService { Refuse = r => r is { Command: ControlCommand.Pair, Key: "AAAA-AAAA-AAAA-AAAA" } ? "That key didn't work for Living room PC." : null };
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();
        var peer = model.Devices.Peers.Single(p => p.Name == "Living room PC");
        Assert.True(peer.ShowPair);
        Assert.False(peer.CanAddToLayout);
        Assert.False(peer.ShowForget);

        peer.BeginPairCommand.Execute(null);
        Assert.True(peer.Pairing);
        Assert.False(peer.ShowPair);
        Assert.False(peer.PairCommand.CanExecute(null));

        peer.PairKey = "short";
        peer.PairCommand.Execute(null);
        await Task.Yield();
        Assert.True(peer.HasPairError);
        Assert.DoesNotContain(service.Requests, r => r.Command == ControlCommand.Pair);

        peer.PairKey = "AAAA-AAAA-AAAA-AAAA";
        peer.PairCommand.Execute(null);
        await Task.Yield();
        Assert.Equal("That key didn't work for Living room PC.", peer.PairError);
        Assert.Null(model.Problem); // shown by the PC, not as a problem for the whole window
        Assert.True(peer.Pairing);

        peer.PairKey = " K7QM-3XRW-PZ9D-HT4D ";
        peer.PairCommand.Execute(null);
        await Task.Yield();
        var pair = service.Requests.Last();
        Assert.Equal((ControlCommand.Pair, LivingRoomId, "K7QM-3XRW-PZ9D-HT4D"), (pair.Command, pair.Peer, pair.Key));
        Assert.False(peer.Pairing);
        Assert.True(peer.Connected);
        Assert.Same(peer, model.Devices.Peers.Single(p => p.Name == "Living room PC")); // kept, not remade

        // Now it can go in the layout.
        Assert.True(peer.CanAddToLayout);
        peer.AddToLayoutCommand.Execute(null);
        await Task.Yield();
        var add = service.Requests.Last();
        Assert.Equal((ControlCommand.Place, LivingRoomId, (int?)null), (add.Command, add.Peer, add.Row));
    }

    [Fact]
    public async Task A_PC_that_isnt_found_can_be_connected_by_address()
    {
        var service = new FakeService();
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();
        var devices = model.Devices;
        Assert.False(devices.ConnectCommand.CanExecute(null));

        devices.ConnectAddress = "192.168.7.20";
        devices.ConnectKey = "nope";
        devices.ConnectCommand.Execute(null);
        await Task.Yield();
        Assert.True(devices.ConnectFailed);
        Assert.DoesNotContain(service.Requests, r => r.Command == ControlCommand.Connect);

        devices.ConnectKey = string.Empty;
        devices.ConnectCommand.Execute(null);
        await Task.Yield();
        var connect = service.Requests.Last();
        Assert.Equal((ControlCommand.Connect, "192.168.7.20", (string?)null), (connect.Command, connect.Text, connect.Key));
        Assert.False(devices.ConnectFailed);
        Assert.Equal(string.Empty, devices.ConnectAddress);
    }

    [Fact]
    public async Task What_this_PCs_mouse_and_keyboard_do_is_shown_and_can_be_changed()
    {
        var service = new FakeService();
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates());
        await model.RefreshAsync();
        Assert.True(model.Settings.ControlOtherPcs);
        Assert.Contains("Wayland", model.Settings.ControlDetail);

        model.Settings.ControlOtherPcs = false;
        model.Settings.BlockCorners = false;
        model.Settings.Hotkeys = false;
        await Task.Yield();
        Assert.Equal((false, false, false), (service.Status!.Options.ControlOtherPcs, service.Status.Options.BlockCorners, service.Status.Options.Hotkeys));
        Assert.Equal("Used on this PC only (turned off in Settings)", model.Devices.MouseAndKeyboard);

        service.Status = SampleStatus() with { PointerOn = "GAMING-PC" };
        await model.RefreshAsync();
        Assert.Equal("Controlling", model.StatusTitle);
        Assert.Equal("This PC's mouse and keyboard are on GAMING-PC now.", model.Devices.PointerOn);

        service.Status = SampleStatus() with { ControlProblem = PortalCapture.DeniedMessage, ControlMethod = null };
        await model.RefreshAsync();
        Assert.True(model.Devices.HasControlProblem);
        Assert.StartsWith("They can't now: GNOME", model.Settings.ControlDetail);
        Assert.Equal("Used on this PC only (see above)", model.Devices.MouseAndKeyboard);
        Assert.False(model.Devices.HasControlHint);

        // In a virtual machine: what to change in it.
        var hint = VirtualMachine.MouseHint("VMware");
        service.Status = SampleStatus() with { ControlMethod = "GNOME", ControlHint = hint };
        await model.RefreshAsync();
        Assert.True(model.Devices.HasControlHint);
        Assert.Equal(hint, model.Devices.ControlHint);
        Assert.Contains("This PC is a virtual machine: Devices says", model.Settings.ControlDetail);

        service.Status = SampleStatus() with { ControlProblem = PortalCapture.DeniedMessage, ControlHint = hint };
        await model.RefreshAsync();
        Assert.False(model.Devices.HasControlHint); // what's wrong comes first
    }

    [Fact]
    public async Task An_update_found_by_the_service_can_be_installed_from_Settings()
    {
        var desktop = new FakeDesktop();
        var updates = new FakeUpdates();
        var model = new MainViewModel(new FakeService(), desktop, updates);
        await model.RefreshAsync();
        await Task.Delay(50);

        Assert.True(model.Settings.HasUpdate);
        Assert.Equal("Version 0.6.1 is available", model.Settings.UpdateTitle);
        Assert.Equal("What's new\n• Faster clipboard on KDE\n• Fixes readykvm status on SteamOS", model.Settings.UpdateNotes);
        Assert.True(model.Settings.InstallCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_update_in_the_middle_of_using_the_PC_warns_and_asks_first()
    {
        var inUse = new UpdateWarning("GAMING-PC is using this PC right now.");
        var copying = new UpdateWarning("Files are being copied.", CutsOffCopy: true);
        var service = new FakeService { Status = SampleStatus(controlledBy: "GAMING-PC") with { UpdateWarning = inUse } };
        var updates = new FakeUpdates();
        var desktop = new FakeDesktop();
        var model = new MainViewModel(service, desktop, updates);
        await model.RefreshAsync();
        await Task.Delay(50);

        // Not now: nothing happens, and the next click asks again.
        model.Settings.InstallCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal([inUse.Text], desktop.Asked);
        Assert.False(updates.Installed);
        Assert.False(model.Settings.HasUpdateProblem);
        Assert.True(model.Settings.InstallCommand.CanExecute(null));

        // Update now, but a copy of files starts meanwhile: that's asked about too, and refused.
        desktop.Answer = true;
        updates.WhileDownloading = () =>
        {
            desktop.Answer = false;
            service.Status = service.Status! with { UpdateWarning = copying };
        };
        model.Settings.InstallCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal([inUse.Text, inUse.Text, copying.Text], desktop.Asked);
        Assert.False(updates.Installed);
        Assert.Equal(UpdateWarning.Downloaded, model.Settings.UpdateStatus);

        // Update now: asked once, not again after the download.
        desktop.Asked.Clear();
        desktop.Answer = true;
        updates.WhileDownloading = null;
        model.Settings.InstallCommand.Execute(null);
        await Task.Delay(50);
        Assert.Single(desktop.Asked);
        Assert.True(updates.Installed);
    }

    [Fact]
    public async Task The_question_goes_ahead_only_with_its_own_button()
    {
        await Session.Value.Dispatch(() =>
        {
            var window = new MainWindow(new MainViewModel(new FakeService(), new FakeDesktop(), new FakeUpdates())) { Width = 1040, Height = 720 };
            window.Show();
            var warning = UpdateWarning.Write("GAMING-PC", null, true, "a few seconds")!;
            foreach (var way in new[] { "click", "Enter", "Esc", "close" })
            {
                var question = new ConfirmWindow(UpdateWarning.Title, warning.Text, UpdateWarning.GoAhead, UpdateWarning.NotNow);
                var answer = question.ShowDialog<bool>(window);
                Dispatcher.UIThread.RunJobs();
                SaveFrame(question.CaptureRenderedFrame()!, "question");
                switch (way)
                {
                    case "click":
                        var goAhead = question.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, UpdateWarning.GoAhead));
                        var at = goAhead.TranslatePoint(new Point(goAhead.Bounds.Width / 2, goAhead.Bounds.Height / 2), question)!.Value;
                        question.MouseDown(at, MouseButton.Left);
                        question.MouseUp(at, MouseButton.Left);
                        break;
                    case "Enter":
                        question.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                        break;
                    case "Esc":
                        question.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                        break;
                    default:
                        question.Close();
                        break;
                }

                Dispatcher.UIThread.RunJobs();
                Assert.True(answer.IsCompleted, way);
                Assert.Equal(way == "click", answer.Result);
            }

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public void The_warning_reaches_the_window_and_the_command()
    {
        var status = SampleStatus() with { UpdateWarning = new UpdateWarning("Files are being copied.", CutsOffCopy: true) };
        var json = System.Text.Json.JsonSerializer.Serialize(new ControlResponse(status), ControlProtocol.Json);
        Assert.Equal(status.UpdateWarning, System.Text.Json.JsonSerializer.Deserialize<ControlResponse>(json, ControlProtocol.Json)!.Status!.UpdateWarning);
    }

    [Fact]
    public async Task An_update_goes_in_without_a_question_while_the_PCs_are_not_in_use()
    {
        var updates = new FakeUpdates();
        var desktop = new FakeDesktop();
        var model = new MainViewModel(new FakeService(), desktop, updates);
        await model.RefreshAsync();
        await Task.Delay(50);
        model.Settings.InstallCommand.Execute(null);
        await Task.Delay(50);
        Assert.Empty(desktop.Asked);
        Assert.True(updates.Installed);
    }

    [Fact]
    public async Task A_skipped_version_is_not_hinted_at_but_stays_on_the_page()
    {
        var service = new FakeService();
        var updates = new FakeUpdates();
        var model = new MainViewModel(service, new FakeDesktop(), updates);
        await model.RefreshAsync();
        await Task.Delay(50);
        Assert.True(model.HasUpdateHint);

        model.Settings.SkipCommand.Execute(null);
        Assert.Equal("0.6.1", updates.Memory.SkipVersion);
        Assert.False(model.HasUpdateHint);
        Assert.True(model.Settings.HasUpdate);
        Assert.Equal("Version 0.6.1 is available (skipped)", model.Settings.UpdateTitle);
        Assert.Equal("Don't skip it", model.Settings.SkipText);

        model.Settings.SkipCommand.Execute(null);
        Assert.Null(updates.Memory.SkipVersion);
        Assert.True(model.HasUpdateHint);
    }

    [Fact]
    public void The_window_an_update_opened_again_says_how_it_went()
    {
        var model = new MainViewModel(new FakeService(), new FakeDesktop(), new FakeUpdates { UpToDate = true, Outcome = (true, "Updated to version 0.6.0.") });
        Assert.Equal(GuiPage.Settings, model.Page);
        Assert.True(model.Settings.WasUpdated);
        Assert.False(model.Settings.HasUpdateProblem);

        model = new MainViewModel(new FakeService(), new FakeDesktop(), new FakeUpdates { UpToDate = true, Outcome = (false, "Version 0.6.1 wasn't installed.") });
        Assert.Equal(GuiPage.Settings, model.Page);
        Assert.False(model.Settings.WasUpdated);
        Assert.Equal("Version 0.6.1 wasn't installed.", model.Settings.UpdateProblem);
    }

    [Fact]
    public async Task The_logs_are_saved_where_the_user_says_and_the_page_says_where()
    {
        var desktop = new FakeDesktop { SaveTo = null };
        var model = new MainViewModel(new FakeService(), desktop, new FakeUpdates());
        await model.RefreshAsync();
        model.Settings.SaveLogsCommand.Execute(null);
        await Task.Yield();
        Assert.False(model.Settings.HasSavedLogs); // canceled

        // Saving only saves: no question or suggestion about sending the file to anyone.
        desktop.SaveTo = "/home/deck/Desktop/logs.txt";
        model.Settings.SaveLogsCommand.Execute(null);
        await Task.Yield();
        Assert.True(model.Settings.HasSavedLogs);
        Assert.Equal("Saved to /home/deck/Desktop/logs.txt", model.Settings.SavedLogsText);
        Assert.Equal(["Sharing: on"], desktop.Report);
        Assert.Empty(desktop.Asked);
        Assert.Empty(desktop.Opened);

        // Reporting a problem is its own button: it saves them too, and opens GitHub's form.
        desktop.SaveTo = "/home/deck/Desktop/report.txt";
        model.Settings.ReportProblemCommand.Execute(null);
        await Task.Yield();
        Assert.Equal("Saved to /home/deck/Desktop/report.txt", model.Settings.SavedLogsText);
        Assert.StartsWith($"{AppLinks.IssuesUrl}/new?body=", desktop.Opened.Single());
    }

    // ---- drawing the pages ----------------------------------------------------------------------------------

    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(GuiTestApp)));

    [Fact]
    public async Task Every_page_draws_in_light_and_dark()
    {
        var folder = Environment.GetEnvironmentVariable("READYKVM_SCREENSHOTS");
        await Session.Value.Dispatch(() =>
        {
            foreach (var (theme, themeName) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
            {
                Application.Current!.RequestedThemeVariant = theme;
                foreach (var page in Enum.GetValues<GuiPage>())
                {
                    Draw(page, themeName, SampleStatus(), folder);
                }
            }

            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Draw(GuiPage.Devices, "whole", SampleStatus(), folder, height: 1500);
            Draw(GuiPage.Devices, "gnome", SampleStatus() with
            {
                ControlMethod = null,
                ControlProblem = PortalCapture.AskingMessage,
            }, folder);
            Draw(GuiPage.Devices, "vm", SampleStatus() with
            {
                ControlMethod = "GNOME",
                ControlHint = VirtualMachine.MouseHint("VMware"),
            }, folder);
            Draw(GuiPage.Settings, "whole", SampleStatus(), folder, height: 2000);
            Draw(GuiPage.Sharing, "whole", SampleStatus(), folder, height: 1000);
            Draw(GuiPage.Devices, "stopped", null, folder);
            Draw(GuiPage.Settings, "stopped", null, folder, height: 1400);
            Draw(GuiPage.Devices, "problem", SampleStatus(inputProblem:
                "This user isn't allowed to use /dev/uinput, so other PCs can't move the mouse or type here. Run the Ready KVM installer again (install.sh), which adds the permission, then log out and back in."), folder);

            // The README's picture of the Linux window (docs/images/devices-linux.png): the Steam Deck to the right of
            // a gaming PC and a laptop, the same desk as the Windows picture beside it.
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Draw(GuiPage.Devices, "readme", ReadmeStatus(), folder, height: 868, width: 1120, updates: new FakeUpdates { UpToDate = true });
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        }, CancellationToken.None);
    }

    private static ServiceStatus ReadmeStatus() => SampleStatus() with
    {
        Peers =
        [
            new PeerStatus(DeskId, "GAMING-PC", "192.168.1.20", true, "connected (192.168.1.20)", true) { InLayout = true },
            new PeerStatus(LaptopId, "WORK-LAPTOP", "192.168.1.31", true, "connected (192.168.1.31)", true) { InLayout = true },
        ],
        LinkedEdges = ["left"],
        Layout = new LayoutStatus(1, 3, false,
        [
            new LayoutCell(0, 0, LaptopId, "WORK-LAPTOP", "Connected", "online", false, false),
            new LayoutCell(0, 1, DeskId, "GAMING-PC", "Connected", "online", false, true),
            new LayoutCell(0, 2, SelfId, "steamdeck", "This PC", "self", true, false),
        ]),
        UpdateAvailable = null,
    };

    [Fact]
    public async Task PCs_can_be_dragged_around_the_layout_with_the_mouse()
    {
        await Session.Value.Dispatch(() =>
        {
            var service = new FakeService();
            var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates()) { Page = GuiPage.Devices };
            var window = new MainWindow(model) { Width = 1040, Height = 900 };
            window.Show();
            model.RefreshAsync().GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var page = window.GetVisualDescendants().OfType<ReadyKvm.Linux.Gui.Pages.DevicesPage>().Single();
            var items = page.FindControl<ItemsControl>("LayoutItems")!;
            Point Center(int index)
            {
                var container = items.ContainerFromIndex(index)!;
                return container.TranslatePoint(new Point(container.Bounds.Width / 2, container.Bounds.Height / 2), window)!.Value;
            }

            // Drag GAMING-PC onto the third place.
            var from = Center(1);
            var to = Center(2);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Vector(2, 0));
            Assert.False(model.Devices.Dragging); // not yet: a press that barely moves isn't a drag
            window.MouseMove(from + new Vector(20, 0));
            Assert.True(model.Devices.Dragging);
            window.MouseMove(to);
            Assert.True(model.Devices.Cells[2].IsDropTarget);
            window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var place = service.Requests.Last();
            Assert.Equal((ControlCommand.Place, DeskId, 0, 2), (place.Command, place.Peer, place.Row, place.Column));
            Assert.DoesNotContain(model.Devices.Cells, c => c.IsDropTarget);
            Assert.False(model.Devices.Dragging);

            // A click without dragging moves nothing.
            window.UpdateLayout();
            var sent = service.Requests.Count;
            var self = Center(0);
            window.MouseDown(self, MouseButton.Left);
            window.MouseUp(self, MouseButton.Left);
            window.MouseDown(Center(1), MouseButton.Left);
            window.MouseUp(Center(1), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(sent, service.Requests.Count);

            // The dragged PC is drawn above the others: held exactly over its neighbour (a later one, which is
            // otherwise drawn last), the neighbour's place shows the dragged PC.
            window.UpdateLayout();
            var spot = new Vector(items.ContainerFromIndex(0)!.Bounds.Width * 0.25, items.ContainerFromIndex(0)!.Bounds.Height * 0.5);
            Point At(int index) => Center(index) - new Vector(items.ContainerFromIndex(index)!.Bounds.Width / 2, items.ContainerFromIndex(index)!.Bounds.Height / 2) + spot;
            var still = window.CaptureRenderedFrame()!;
            var dragged = Pixel(still, At(0));
            var neighbour = Pixel(still, At(1));
            Assert.NotEqual(dragged, neighbour); // or this proves nothing
            window.MouseDown(Center(0), MouseButton.Left);
            window.MouseMove(Center(1));
            var lifted = window.CaptureRenderedFrame()!;
            SaveFrame(lifted, "devices-dragging");
            Assert.Equal(dragged, Pixel(lifted, At(1)));
            window.MouseMove(Center(1) + new Vector(-50, 70)); // part way along, and below the row
            SaveFrame(window.CaptureRenderedFrame()!, "devices-dragging-off");

            // It stays inside the grid: pulled down towards the Rows buttons under its only row, it doesn't follow.
            var addRow = page.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, model.Devices.AddRowCommand));
            var below = addRow.TranslatePoint(new Point(addRow.Bounds.Width / 2, addRow.Bounds.Height / 2), window)!.Value;
            var button = Pixel(lifted, below);
            Assert.False(Alike(dragged, button));
            window.MouseMove(Center(0) + (below - At(0)));
            Assert.True(Alike(button, Pixel(window.CaptureRenderedFrame()!, below)));

            window.MouseUp(Center(0), MouseButton.Left); // let go where it started: nothing moves
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(sent, service.Requests.Count);

            // With two rows it goes wherever it's dragged: down and to the right lands on the place diagonally below.
            model.Devices.AddRowCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal((2, 3), (model.Devices.Rows, model.Devices.Columns));
            window.MouseDown(Center(0), MouseButton.Left);
            window.MouseMove(Center(0) + new Vector(0, 20));
            window.MouseMove(Center(4) - new Vector(40, 0)); // mostly over the place below and to the right
            Assert.True(model.Devices.Cells[4].IsDropTarget);
            Assert.False(model.Devices.Cells[3].IsDropTarget);
            window.MouseUp(Center(4) - new Vector(40, 0), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            place = service.Requests.Last();
            Assert.Equal((ControlCommand.Place, SelfId, 1, 1), (place.Command, place.Peer, place.Row, place.Column));

            // In a window too narrow for the grid, it shrinks to fit instead of the PCs covering each other, and
            // dragging still lands where the pointer is.
            model.Devices.AddColumnCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.Close();
            window = new MainWindow(model) { Width = 820, Height = 900 }; // its narrowest (a size set before it shows)
            Assert.Equal(820, window.MinWidth);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            items = window.GetVisualDescendants().OfType<ReadyKvm.Linux.Gui.Pages.DevicesPage>().Single().FindControl<ItemsControl>("LayoutItems")!;
            Assert.Equal(4, model.Devices.Columns);
            Rect Bounds(int index)
            {
                var container = items.ContainerFromIndex(index)!;
                var topLeft = container.TranslatePoint(default, window)!.Value;
                var bottomRight = container.TranslatePoint(new Point(container.Bounds.Width, container.Bounds.Height), window)!.Value;
                return new Rect(topLeft, bottomRight);
            }

            for (var i = 0; i < 3; i++)
            {
                Assert.True(Bounds(i).Right <= Bounds(i + 1).X + 0.5, $"place {i} overlaps place {i + 1}");
            }

            Assert.True(Bounds(0).Width < 160); // shrunk
            SaveFrame(window.CaptureRenderedFrame()!, "devices-narrow");
            window.MouseDown(Center(1), MouseButton.Left);
            window.MouseMove(Center(1) + new Vector(10, 0));
            window.MouseMove(Center(2));
            Assert.True(model.Devices.Cells[2].IsDropTarget);
            window.MouseUp(Center(1), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.Close();
        }, CancellationToken.None);
    }

    /// <summary>The colour of one pixel of a drawn frame (the headless window draws at scale 1).</summary>
    private static uint Pixel(Avalonia.Media.Imaging.WriteableBitmap frame, Point point)
    {
        using var buffer = frame.Lock();
        var offset = ((int)point.Y * buffer.RowBytes) + ((int)point.X * 4);
        return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address, offset);
    }

    /// <summary>Two colours that differ only by rounding (a gradient sampled half a pixel apart).</summary>
    private static bool Alike(uint a, uint b) =>
        Enumerable.Range(0, 4).All(i => Math.Abs((int)((a >> (i * 8)) & 0xFF) - (int)((b >> (i * 8)) & 0xFF)) <= 3);

    /// <summary>Saves a drawn frame for a look, when READYKVM_SCREENSHOTS names a folder.</summary>
    private static void SaveFrame(Avalonia.Media.Imaging.WriteableBitmap frame, string name)
    {
        if (Environment.GetEnvironmentVariable("READYKVM_SCREENSHOTS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            frame.Save(Path.Combine(folder, $"{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
    }

    private static void Draw(GuiPage page, string name, ServiceStatus? status, string? folder, int height = 720, int width = 1040, IUpdates? updates = null)
    {
        var service = new FakeService { Status = status };
        var model = new MainViewModel(service, new FakeDesktop(), updates ?? new FakeUpdates()) { Page = page };
        var window = new MainWindow(model) { Width = width, Height = height };
        window.Show();
        model.RefreshAsync().GetAwaiter().GetResult();
        if (page == GuiPage.Settings)
        {
            model.Settings.RefreshActivityCommand.Execute(null);
        }

        // Let the quiet update check finish, so its card is drawn.
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
        }

        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
            frame.Save(Path.Combine(folder, $"{page.ToString().ToLowerInvariant()}-{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }

        window.Close();
    }
}

/// <summary>Ready KVM's window, drawn without a screen.</summary>
internal static class GuiTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<GuiApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont();
}
