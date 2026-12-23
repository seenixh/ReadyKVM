using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Core.Tests;

/// <summary>What the logs leave out, and the file they're saved to for a report.</summary>
public sealed class LogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));

    public LogTests() => Directory.CreateDirectory(_root);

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

    [Theory]
    [InlineData(@"Saved to C:\Users\someone\Desktop\x.txt", @"Saved to C:\Users\<user>\Desktop\x.txt")]
    [InlineData("Reading /home/someone/.config/readykvm", "Reading /home/<user>/.config/readykvm")]
    [InlineData(@"C:\Users\Public\Documents stays", @"C:\Users\Public\Documents stays")]
    [InlineData("Mail to jane.doe@example.co.uk failed", "Mail to <email> failed")]
    [InlineData("Connected to 192.168.1.42:51900", "Connected to <ip>:51900")]
    [InlineData("Connected to [2001:db8::1c2b:3a4d]:51900", "Connected to [<ip>]:51900")]
    [InlineData("Link fe80::1c2b:3a4d%12 is up", "Link <ip> is up")]
    [InlineData("Waking 1A-2B-3C-4D-5E-6F", "Waking <mac>")]
    [InlineData("Peer 0f8fad5b-d9cb-469f-a165-70867728950e said no", "Peer <id> said no")]
    [InlineData("Account S-1-5-21-1111111111-2222222222-3333333333-1001", "Account <id>")]
    [InlineData(@"Could not find file 'D:\Taxes\Letter to the bank.pdf'.", "Could not find file '<file>.pdf'.")]
    [InlineData(@"Access to the path '\\server\share\Jane' is denied.", "Access to the path '<file>' is denied.")]
    [InlineData("Could not find file '/home/someone/Letter.odt'.", "Could not find file '<file>.odt'.")]
    [InlineData(@"The file 'C:\Users\someone\AppData\Local\Ready KVM\settings.json' is in use", @"The file 'C:\Users\<user>\AppData\Local\Ready KVM\settings.json' is in use")]
    [InlineData(@"The file 'C:\Users\someone\Downloads\Ready KVM\Letter.pdf' is in use", "The file '<file>.pdf' is in use")]
    [InlineData("It isn't there, and it can't be read/written", "It isn't there, and it can't be read/written")]
    [InlineData("Listening on 127.0.0.1:51900 and [::1]:51900", "Listening on 127.0.0.1:51900 and [::1]:51900")]
    [InlineData("Ready KVM version 1.7.0.0, Version=10.0.0.0", "Ready KVM version 1.7.0.0, Version=10.0.0.0")]
    [InlineData("At 12:05:09 the screen was 2560x1440 at 0,0", "At 12:05:09 the screen was 2560x1440 at 0,0")]
    public void Personal_details_are_masked_and_the_rest_stays(string line, string expected) =>
        Assert.Equal(expected, LogPrivacy.Scrub(line));

    [Fact]
    public void This_pc_and_its_user_are_masked()
    {
        var masked = LogPrivacy.Scrub($"On {Environment.MachineName}: {Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}{Path.DirectorySeparatorChar}file.txt");
        Assert.DoesNotContain(Environment.MachineName, masked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(LogPrivacy.ProfileMark, masked);
    }

    [Fact]
    public void Each_pc_keeps_its_own_mark_and_longer_names_go_first()
    {
        LogPrivacy.AddPc("Zebrabox");
        LogPrivacy.AddPc("Zebrabox Upstairs");
        LogPrivacy.AddNetwork("Quokka Wi-Fi 5");
        var one = LogPrivacy.Scrub("Zebrabox");
        var two = LogPrivacy.Scrub("Zebrabox Upstairs");

        Assert.Matches(@"^<pc-\d+>$", one);
        Assert.Matches(@"^<pc-\d+>$", two);
        Assert.NotEqual(one, two);
        Assert.Equal($"{two} lost {one}, on {LogPrivacy.NetworkMark}", LogPrivacy.Scrub("Zebrabox Upstairs lost ZEBRABOX, on Quokka Wi-Fi 5"));
        Assert.Equal("Zebraboxes are fine", LogPrivacy.Scrub("Zebraboxes are fine"));
    }

    [Fact]
    public void Common_words_are_not_masked_as_names()
    {
        LogPrivacy.AddPc("Clipboard");
        LogPrivacy.AddPc("PC");
        Assert.Equal("Clipboard of the PC", LogPrivacy.Scrub("Clipboard of the PC"));
    }

    [Fact]
    public void An_error_is_logged_with_its_cause_and_place()
    {
        Exception caught;
        try
        {
            try
            {
                throw new IOException("the disk is full");
            }
            catch (IOException inner)
            {
                throw new InvalidOperationException("couldn't save", inner);
            }
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        var text = Log.Describe(caught);
        Assert.Contains("InvalidOperationException: couldn't save (0x", text);
        Assert.Contains("caused by IOException: the disk is full", text);
        Assert.Contains(nameof(An_error_is_logged_with_its_cause_and_place), text);
    }

    [Fact]
    public void An_error_that_names_a_file_is_logged_without_the_name()
    {
        var error = Log.NamesFile(new IOException("Letter to Jane.pdf arrived incomplete."), "a file arrived incomplete");
        Assert.Contains("Letter to Jane.pdf", error.Message);
        Assert.DoesNotContain("Letter", Log.Describe(new InvalidOperationException("copying failed", error)));
        Assert.Contains("a file arrived incomplete", Log.Describe(error));
    }

    [Fact]
    public void The_saved_file_has_everything_and_nothing_personal()
    {
        LogPrivacy.AddPc("Wombatstation");
        var log = Path.Combine(_root, "readykvm.log");
        File.WriteAllText(log, "INFO Wombatstation at 10.1.2.3 connected\nERROR C:\\Users\\someone\\x failed");
        var report = Path.Combine(_root, LogReport.FileName);

        LogReport.Save(report, ["Ready KVM 0.10.0", "PC Wombatstation: connected"],
        [
            new LogSection("The app's log (oldest first)", [Log.PreviousPath(log), log]),
            new LogSection("The logs of updates the app installed", []),
        ]);

        var text = File.ReadAllText(report);
        Assert.StartsWith("Ready KVM logs, saved ", text);
        Assert.Contains("== This copy ==", text);
        Assert.Contains("Ready KVM 0.10.0", text);
        Assert.Contains("--- readykvm.log ---", text);
        Assert.Contains("at <ip> connected", text);
        Assert.Contains(@"C:\Users\<user>\x failed", text);
        Assert.Contains("(none)", text);
        Assert.DoesNotContain("Wombatstation", text);
        Assert.DoesNotContain("10.1.2.3", text);
        Assert.DoesNotContain("someone", text);
    }

    [Fact]
    public void A_long_log_is_cut_to_its_newest_part()
    {
        var log = Path.Combine(_root, "long.log");
        File.WriteAllLines(log, Enumerable.Range(0, 60_000).Select(i => $"line {i:000000} {new string('x', 60)}"));
        var report = Path.Combine(_root, "report.txt");
        LogReport.Save(report, [], [new LogSection("Log", [log])]);

        var text = File.ReadAllText(report);
        Assert.Contains("(older lines left out)", text);
        Assert.Contains("line 059999", text);
        Assert.DoesNotContain("line 000000", text);
    }

    [Fact]
    public void Logs_from_before_the_masking_are_masked_once()
    {
        LogPrivacy.AddPc("Numbatdesk");
        var old = Path.Combine(_root, "readykvm.previous.log");
        var inUse = Path.Combine(_root, "readykvm.log");
        File.WriteAllText(old, "INFO Numbatdesk at 10.9.8.7 connected\n");
        File.WriteAllText(inUse, "INFO Numbatdesk again\n");

        LogReport.MaskOldLogs(_root, inUse);
        var text = File.ReadAllText(old);
        Assert.StartsWith(Log.Header, text);
        Assert.Contains("at <ip> connected", text);
        Assert.DoesNotContain("Numbatdesk", text);
        Assert.Contains("Numbatdesk", File.ReadAllText(inUse)); // the writer's own file is left alone

        LogReport.MaskOldLogs(_root, inUse);
        Assert.Equal(text, File.ReadAllText(old));
    }

    [Fact]
    public void The_report_form_has_the_version_and_nothing_personal()
    {
        var url = LogReport.IssueUrl("https://github.com/seenixh/ReadyKVM/issues", "0.10.0", "Windows 11 25H2 (build 26300.1), X64", "Settings, Save logs");
        var body = Uri.UnescapeDataString(url);
        Assert.StartsWith("https://github.com/seenixh/ReadyKVM/issues/new?body=", url);
        Assert.Contains("Ready KVM 0.10.0 · Windows 11 25H2", body);
        Assert.DoesNotContain(Environment.UserName, body, StringComparison.OrdinalIgnoreCase);
        Assert.True(url.Length < 2000);
    }
}
