using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Regression: a settings file full of zeros (which a power cut can leave) meant a new machine ID, a new identity and
    /// every pairing gone.
    /// </summary>
    [Theory]
    [InlineData("zeros")]
    [InlineData("empty")]
    [InlineData("half")]
    [InlineData("null")]
    public void A_damaged_settings_file_is_restored_from_the_backup(string damage)
    {
        var before = Saved();
        var file = Path.Combine(_root, "settings.json");
        var contents = File.ReadAllBytes(file);
        File.WriteAllBytes(file, damage switch
        {
            "zeros" => new byte[contents.Length],
            "empty" => [],
            "half" => contents[..(contents.Length / 2)],
            _ => "null"u8.ToArray(),
        });

        var store = new SettingsStore(_root);
        store.Load();
        AssertSame(before, store.Current);
        Assert.Contains("backup copy", store.LoadProblem);

        // And it's whole again
        var again = new SettingsStore(_root);
        again.Load();
        AssertSame(before, again.Current);
        Assert.Null(again.LoadProblem);
    }

    [Fact]
    public void A_damaged_backup_does_not_matter_while_the_file_is_fine()
    {
        var before = Saved();
        File.WriteAllBytes(Path.Combine(_root, "settings.json.bak"), new byte[100]);
        var store = new SettingsStore(_root);
        store.Load();
        AssertSame(before, store.Current);
        Assert.Null(store.LoadProblem);
    }

    [Fact]
    public void Both_damaged_starts_with_new_settings_and_says_so()
    {
        var before = Saved();
        File.WriteAllBytes(Path.Combine(_root, "settings.json"), new byte[100]);
        File.WriteAllBytes(Path.Combine(_root, "settings.json.bak"), new byte[100]);
        var store = new SettingsStore(_root);
        store.Load();
        Assert.NotEqual(before.MachineId, store.Current.MachineId);
        Assert.Contains("no backup copy", store.LoadProblem);
    }

    [Fact]
    public async Task A_file_in_use_for_a_moment_is_waited_for()
    {
        var before = Saved();
        var busy = new FileStream(Path.Combine(_root, "settings.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Delay(300).ContinueWith(_ => busy.Dispose());
        var store = new SettingsStore(_root);
        store.Load();
        await release;
        AssertSame(before, store.Current);
    }

    [Fact]
    public void Deleting_the_settings_file_still_starts_over()
    {
        var before = Saved();
        File.Delete(Path.Combine(_root, "settings.json"));
        var store = new SettingsStore(_root);
        store.Load();
        Assert.NotEqual(before.MachineId, store.Current.MachineId);
    }

    private AppSettings Saved()
    {
        var store = new SettingsStore(_root);
        store.Load();
        store.Update(s =>
        {
            s.KnownPeers.Add(new KnownPeer { Id = Guid.NewGuid(), Name = "DESK" });
            s.ApprovedPeers.Add(new ApprovedPeer { Id = Guid.NewGuid(), Name = "DESK", IdentityKey = "abc" });
        });
        return store.Current;
    }

    private static void AssertSame(AppSettings expected, AppSettings actual)
    {
        Assert.Equal(expected.MachineId, actual.MachineId);
        Assert.Equal(expected.IdentityKey, actual.IdentityKey);
        Assert.Equal(expected.SecurityKey, actual.SecurityKey);
        Assert.Equal(expected.KnownPeers.Single().Id, actual.KnownPeers.Single().Id);
        Assert.Equal(expected.ApprovedPeers.Single().Id, actual.ApprovedPeers.Single().Id);
    }
}
