using System.Text;

namespace ReadyKvm.Core.Diagnostics;

/// <summary>Some of the logs in a report: a heading, and the files under it (oldest first).</summary>
public sealed record LogSection(string Title, IReadOnlyList<string> Files);

/// <summary>
/// The logs saved to one text file, to send for a problem to be looked at: what this copy is (its version, the system, how
/// it's set up), then its logs. Everything in it is masked for personal details (see <see cref="LogPrivacy"/>), so it can
/// be read before it's sent.
/// </summary>
public static class LogReport
{
    /// <summary>Of a longer log, only the newest part goes into the report.</summary>
    private const int MaxLogBytes = 3_000_000;

    /// <summary>"ReadyKVM-logs-2026-12-23-1840.txt"</summary>
    public static string FileName => $"ReadyKVM-logs-{DateTime.Now:yyyy-MM-dd-HHmm}.txt";

    /// <summary>Writes the report. Reading and masking the logs can take a second or two.</summary>
    /// <param name="path">The file to write.</param>
    /// <param name="about">What this copy is and how it's set up.</param>
    /// <param name="sections">The logs to put in.</param>
    public static void Save(string path, IEnumerable<string> about, IEnumerable<LogSection> sections)
    {
        Log.Flush(TimeSpan.FromSeconds(1));
        var text = new StringBuilder();
        text.AppendLine($"Ready KVM logs, saved {DateTime.Now:yyyy-MM-dd HH:mm}");
        text.AppendLine("Personal details are masked: " + string.Join(", ", LogPrivacy.UserMark, LogPrivacy.PcMark, "<pc-2>", LogPrivacy.NetworkMark,
            LogPrivacy.EmailMark, LogPrivacy.IpMark, LogPrivacy.MacMark, LogPrivacy.IdMark, LogPrivacy.ProfileMark, LogPrivacy.FileMark) + " stand in for them.");
        text.AppendLine();
        text.AppendLine("== This copy ==");
        foreach (var line in about)
        {
            text.AppendLine(line);
        }

        foreach (var section in sections)
        {
            text.AppendLine();
            text.AppendLine($"== {section.Title} ==");
            var any = false;
            foreach (var file in section.Files)
            {
                if (Read(file) is not { Length: > 0 } log)
                {
                    continue;
                }

                text.AppendLine($"--- {Path.GetFileName(file)} ---");
                text.Append(log);
                if (!log.EndsWith('\n'))
                {
                    text.AppendLine();
                }

                any = true;
            }

            if (!any)
            {
                text.AppendLine("(none)");
            }
        }

        // Masked once more as a whole: lines written by versions from before the masking, and the installers' own logs.
        File.WriteAllText(path, LogPrivacy.Scrub(text.ToString()), new UTF8Encoding(false));
    }

    /// <summary>The address of GitHub's form for a new issue, with the version and system filled in (nothing personal).</summary>
    /// <param name="howToSave">How to save the logs, for someone who gets to the form without them.</param>
    public static string IssueUrl(string issuesUrl, string version, string system, string howToSave)
    {
        var body =
            "**What happened?**\n\n\n" +
            "**What did you expect to happen?**\n\n\n" +
            "**How to make it happen again** (if you know)\n\n\n" +
            $"**Logs**\n{howToSave}, then drag the file it saved into this box.\n\n" +
            $"---\nReady KVM {version} · {system}";
        return $"{issuesUrl}/new?body={Uri.EscapeDataString(body)}";
    }

    /// <summary>
    /// Masks the logs of versions from before the masking, once: they had the names and addresses of the user's PCs in them.
    /// Call when those names are known (the settings are loaded).
    /// </summary>
    public static void MaskOldLogs(string folder, string? inUse)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.log"))
            {
                if (string.Equals(file, inUse, StringComparison.OrdinalIgnoreCase) || Log.IsMasked(file) || Read(file) is not { } text)
                {
                    continue;
                }

                var changed = File.GetLastWriteTimeUtc(file);
                var temp = file + ".tmp";
                File.WriteAllText(temp, Log.Header + Environment.NewLine + LogPrivacy.Scrub(text), new UTF8Encoding(false));
                File.Move(temp, file, overwrite: true);
                File.SetLastWriteTimeUtc(file, changed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another copy is writing to it. The next start tries again, and a report is masked as a whole anyway.
        }
    }

    /// <summary>Reads a log, even while the app is writing to it. Null if it isn't there or can't be read.</summary>
    private static string? Read(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cut = stream.Length > MaxLogBytes;
            if (cut)
            {
                stream.Seek(-MaxLogBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            if (!cut)
            {
                return reader.ReadToEnd();
            }

            reader.ReadLine(); // the rest of a line
            return "(older lines left out)" + Environment.NewLine + reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"(couldn't be read: {ex.Message})";
        }
    }
}
