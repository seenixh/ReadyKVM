using Avalonia;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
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
    private static readonly Guid DeskId = Guid.NewGuid();
    private static readonly Guid LaptopId = Guid.NewGuid();

    private static ServiceStatus SampleStatus(bool paused = false, string? controlledBy = null, string? inputProblem = null) => new()
    {
        Version = "0.6.0",
        MachineName = "steamdeck",
        MachineId = Guid.NewGuid(),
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
            new PeerStatus(DeskId, "GAMING-PC", "192.168.1.20", true, "connected (192.168.1.20)", true),
            new PeerStatus(LaptopId, "Work laptop", "192.168.1.31", false, "can't be reached", true),
        ],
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
                _ => Status,
            };
            return Task.FromResult<ControlResponse?>(new ControlResponse(Status));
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
        Assert.Equal(2, model.Devices.Peers.Count);
        Assert.Equal("GAMING-PC", model.Devices.Peers[0].Name);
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
            Draw(GuiPage.Settings, "whole", SampleStatus(), folder, height: 1700);
            Draw(GuiPage.Sharing, "whole", SampleStatus(), folder, height: 1000);
            Draw(GuiPage.Devices, "stopped", null, folder);
            Draw(GuiPage.Settings, "stopped", null, folder, height: 1400);
            Draw(GuiPage.Devices, "problem", SampleStatus(inputProblem:
                "This user isn't allowed to use /dev/uinput, so other PCs can't move the mouse or type here. Run the Ready KVM installer again (install.sh), which adds the permission, then log out and back in."), folder);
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
