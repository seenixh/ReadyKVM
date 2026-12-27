using ReadyKvm.Core.AutoDisable;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Trust;
using ReadyKvm.Windows;
using ReadyKvm.Windows.Trust;
using Xunit.Abstractions;

namespace ReadyKvm.Core.Tests;

public class AutoDisableAndTrustTests(ITestOutputHelper output)
{
    private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe", "EldenRing.exe", "steam.exe" };

    [Fact]
    public void Running_app_on_the_list_pauses_sharing()
    {
        DisableRule[] rules = [new() { ExeName = "eldenring.exe", DisplayName = "Elden Ring" }];
        Assert.Equal("Elden Ring", AppWatcher.Evaluate(rules, Running, "explorer.exe"));
    }

    [Fact]
    public void Disabled_rules_and_missing_apps_do_not_match()
    {
        DisableRule[] rules =
        [
            new() { ExeName = "eldenring.exe", DisplayName = "Elden Ring", Enabled = false },
            new() { ExeName = "valorant.exe", DisplayName = "Valorant" },
        ];
        Assert.Null(AppWatcher.Evaluate(rules, Running, "explorer.exe"));
    }

    [Fact]
    public void Focus_rule_only_matches_the_foreground_app()
    {
        DisableRule[] rules = [new() { ExeName = "steam", DisplayName = "Steam", Trigger = DisableTrigger.WhileFocused }];
        Assert.Null(AppWatcher.Evaluate(rules, Running, "explorer.exe"));
        Assert.Equal("Steam", AppWatcher.Evaluate(rules, Running, "Steam.exe"));
    }

    [Theory]
    [InlineData("Game", "game.exe")]
    [InlineData("C:\\Games\\Big Game\\BigGame.EXE", "biggame.exe")]
    [InlineData("  tool.exe ", "tool.exe")]
    public void Exe_names_are_normalized(string input, string expected) =>
        Assert.Equal(expected, AppWatcher.NormalizeExe(input));

    [Fact]
    public void Running_apps_can_be_listed()
    {
        var apps = AppWatcher.ListRunningApps();
        output.WriteLine($"{apps.Count} apps with windows");
        Assert.All(apps, a => Assert.EndsWith(".exe", a.ExeName));
    }

    [Fact]
    public void Current_network_can_be_identified()
    {
        var networks = NetworkIdentity.GetConnectedNetworks();
        foreach (var n in networks)
        {
            output.WriteLine($"{n.Name} -> {n.Id} via {n.Via} ({n.Category}, identified: {n.Identified})");
        }

        Assert.All(networks, n => Assert.False(string.IsNullOrWhiteSpace(n.Id)));
    }

    [Fact]
    public void Trusted_mode_is_active_only_on_a_trusted_network()
    {
        var dir = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsStore(dir);
            settings.Load();
            var network = new NetworkDescriptor("nlm:home", "Home", "Ethernet", "Private");
            using var monitor = new TrustedNetworkMonitor(settings, () => [network]);
            monitor.Refresh();

            Assert.False(monitor.IsTrustedActive);
            settings.Update(s => s.TrustedNetworks.Add(new TrustedNetwork { Id = network.Id, Name = network.Name }));
            Assert.False(monitor.IsTrustedActive); // feature still off
            settings.Update(s => s.TrustedNetworkEnabled = true);
            Assert.True(monitor.IsTrustedActive);

            // Windows switches the network to Public: it's still the user's own, so nothing changes.
            network = network with { Category = "Public" };
            monitor.Refresh();
            Assert.True(monitor.IsTrustedActive);
            Assert.Null(monitor.TrustedButPaused);

            // Another network isn't trusted, whatever its type.
            var home = network;
            network = new NetworkDescriptor("nlm:cafe", "Cafe", "Wi-Fi", "Public");
            monitor.Refresh();
            Assert.False(monitor.IsTrustedActive);
            Assert.Null(monitor.TrustedButPaused);

            // It becomes a managed network: trusted pairing pauses and says why.
            network = home with { Category = "Domain" };
            monitor.Refresh();
            Assert.False(monitor.IsTrustedActive);
            Assert.Equal("Home", monitor.TrustedButPaused?.Name);

            network = network with { Category = "Private" };
            monitor.Refresh();
            Assert.True(monitor.IsTrustedActive);
            settings.Update(s => s.TrustedNetworks.Clear());
            Assert.False(monitor.IsTrustedActive);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    [Theory]
    [InlineData("Private", true, true, false)]
    [InlineData("Private", false, true, false)]
    [InlineData("Public", true, true, true)] // most home networks: the user says whether it's theirs
    [InlineData("Public", false, false, true)] // Windows couldn't tell it from another one
    [InlineData("Domain", true, false, true)]
    [InlineData(null, true, false, true)]
    public void Own_networks_can_be_trusted_whichever_type_windows_gives_them(string? category, bool identified, bool canBeTrusted, bool asks)
    {
        var network = new NetworkDescriptor("nlm:n", "Network", "Ethernet", category) { Identified = identified };
        Assert.Equal(canBeTrusted, TrustedNetworkMonitor.CanBeTrusted(network));
        Assert.Equal(asks, TrustedNetworkMonitor.AskBeforeTrusting(network));
    }

    [Fact]
    public void Settings_round_trip_with_encrypted_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
        try
        {
            // DPAPI as on Windows: the test-only store keeps secrets as plain base64.
            var first = new SettingsStore(dir, new DpapiSecretProtector());
            first.Load();
            var key = first.Current.SecurityKey;
            first.Update(s => s.DisableRules.Add(new DisableRule { ExeName = "game.exe" }));

            var json = File.ReadAllText(first.FilePath);
            Assert.DoesNotContain(key, json); // the key is stored encrypted
            Assert.DoesNotContain(Convert.ToBase64String(first.Current.IdentityKey), json);
            Assert.True(LocalIdentity.IsValidKey(first.Current.IdentityKey));

            var second = new SettingsStore(dir, new DpapiSecretProtector());
            second.Load();
            Assert.Equal(key, second.Current.SecurityKey);
            Assert.Equal(first.Current.IdentityKey, second.Current.IdentityKey); // same identity after a restart
            Assert.Equal(first.Current.MachineId, second.Current.MachineId);
            Assert.Single(second.Current.DisableRules);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best effort.
            }
        }
    }
}
