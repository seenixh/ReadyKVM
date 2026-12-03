using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Gui;
using ReadyKvm.Linux.Gui.ViewModels;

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

        public List<ControlRequest> Requests { get; } = [];

        public Func<ControlRequest, string?>? Refuse { get; set; }

        public Task<ControlResponse?> SendAsync(ControlRequest request)
        {
            Requests.Add(request);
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
                _ => Status,
            };
            return Task.FromResult<ControlResponse?>(new ControlResponse(Status));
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

        public Task<string?> PickFolderAsync(string? current) => Task.FromResult<string?>("/home/deck/Received");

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

        public Task<UpdateInfo?> CheckAsync(CancellationToken ct) => Task.FromResult<UpdateInfo?>(new UpdateInfo(
            new Version(0, 6, 1), "v0.6.1", $"{AppLinks.ReleasesUrl}/tag/v0.6.1",
            $"{AppLinks.DownloadPrefix}v0.6.1/ReadyKVM-0.6.1-linux-x64.tar.gz", "ReadyKVM-0.6.1-linux-x64.tar.gz", "ABCD")
        {
            Notes = "## What's new\n- **Faster** clipboard on KDE\n- Fixes `readykvm status` on SteamOS",
        });

        public Task InstallAsync(UpdateInfo update, IProgress<string> status, CancellationToken ct)
        {
            Installed = true;
            return Task.CompletedTask;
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

        // Click a PC, then where it goes: they swap.
        await devices.ClickAsync(devices.Cells[1]);
        Assert.True(devices.Moving);
        Assert.True(devices.Cells[1].IsSelected);
        Assert.Equal("Now click where GAMING-PC goes.", devices.LayoutHint);
        await devices.ClickAsync(devices.Cells[2]);
        var place = service.Requests.Last();
        Assert.Equal((ControlCommand.Place, DeskId, 0, 2), (place.Command, place.Peer, place.Row, place.Column));
        Assert.False(devices.Moving);
        Assert.Equal(["steamdeck", "Work laptop", "GAMING-PC"], devices.Cells.Select(c => c.Name));

        // Clicking the picked PC again puts it down; Cancel does too.
        await devices.ClickAsync(devices.Cells[2]);
        await devices.ClickAsync(devices.Cells[2]);
        Assert.False(devices.Moving);
        await devices.ClickAsync(devices.Cells[0]);
        devices.CancelMoveCommand.Execute(null);
        Assert.False(devices.Moving);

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

        service.Status = SampleStatus() with { ControlProblem = "GNOME on Wayland doesn't let apps take the mouse at the screen's edge.", ControlMethod = null };
        await model.RefreshAsync();
        Assert.True(model.Devices.HasControlProblem);
        Assert.StartsWith("They can't now: GNOME", model.Settings.ControlDetail);
        Assert.Equal("Used on this PC only (see above)", model.Devices.MouseAndKeyboard);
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
                ControlProblem = "GNOME on Wayland doesn't let apps take the mouse at the screen's edge. Choose \"GNOME on Xorg\" when you log in to use this PC's mouse and keyboard for other PCs",
            }, folder);
            Draw(GuiPage.Settings, "whole", SampleStatus(), folder, height: 2000);
            Draw(GuiPage.Sharing, "whole", SampleStatus(), folder, height: 1000);
            Draw(GuiPage.Devices, "stopped", null, folder);
            Draw(GuiPage.Settings, "stopped", null, folder, height: 1400);
            Draw(GuiPage.Devices, "problem", SampleStatus(inputProblem:
                "This user isn't allowed to use /dev/uinput, so other PCs can't move the mouse or type here. Run the Ready KVM installer again (install.sh), which adds the permission, then log out and back in."), folder);
        }, CancellationToken.None);
    }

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
            window.MouseMove(from + new Vector(20, 0));
            Assert.False(model.Devices.Moving); // a drag, not a pick
            window.MouseMove(to);
            Assert.True(model.Devices.Cells[2].IsDropTarget);
            window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var place = service.Requests.Last();
            Assert.Equal((ControlCommand.Place, DeskId, 0, 2), (place.Command, place.Peer, place.Row, place.Column));
            Assert.DoesNotContain(model.Devices.Cells, c => c.IsDropTarget);

            // A click without moving picks it, and a click on another place puts it there.
            window.UpdateLayout();
            var self = Center(0);
            window.MouseDown(self, MouseButton.Left);
            window.MouseUp(self, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(model.Devices.Moving);
            Assert.True(model.Devices.Cells[0].IsSelected);
            var last = Center(1);
            window.MouseDown(last, MouseButton.Left);
            window.MouseUp(last, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            place = service.Requests.Last();
            Assert.Equal((SelfId, 0, 1), (place.Peer, place.Row, place.Column));
            window.Close();
        }, CancellationToken.None);
    }

    private static void Draw(GuiPage page, string name, ServiceStatus? status, string? folder, int height = 720)
    {
        var service = new FakeService { Status = status };
        var model = new MainViewModel(service, new FakeDesktop(), new FakeUpdates()) { Page = page };
        var window = new MainWindow(model) { Width = 1040, Height = height };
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
