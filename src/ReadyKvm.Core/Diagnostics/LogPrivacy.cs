using System.Text.RegularExpressions;

namespace ReadyKvm.Core.Diagnostics;

/// <summary>
/// Takes the personal details out of what's logged, before it's written: the user's account name and home folder, the
/// names of their PCs and networks, files named in error messages, email, IP and hardware addresses, and IDs. A log can then be sent to someone, or
/// attached to a report anyone can read, as it is.
/// </summary>
public static class LogPrivacy
{
    public const string UserMark = "<user>", PcMark = "<pc>", EmailMark = "<email>", IpMark = "<ip>", MacMark = "<mac>",
        NetworkMark = "<network>", IdMark = "<id>", ProfileMark = "<home>", FileMark = "<file>";

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // C:\Users\name, /home/name or /Users/name: another account's folder, or one the profile path missed
    private static readonly Regex UsersFolder = new(
        @"(?<lead>[\\/](?:users|home)[\\/]+)(?!(?:public|default|all users|default user|linuxbrew)(?:[\\/]|$))[^\\/\r\n:*?""<>|\s']+",
        Options | RegexOptions.Compiled);

    private static readonly Regex Email = new(
        @"[A-Z0-9._%+-]+@[A-Z0-9-]+(?:\.[A-Z0-9-]+)*\.[A-Z]{2,}", Options | RegexOptions.Compiled);

    // Four numbers 0-255, but not a version number (1.7.0.0, Version=10.0.0.0) and not this PC itself (127.x.x.x)
    private static readonly Regex Ipv4 = new(
        @"(?<![\w.=-])(?<!version\s*)(?!127\.)(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?!\w|\.\d)",
        Options | RegexOptions.Compiled);

    // An IPv6 address in brackets, as in [2001:db8::1]:51900
    private static readonly Regex Ipv6 = new(@"\[(?!::1\])[0-9A-F]*:[0-9A-F:]*:[0-9A-F:.%\w]*\]", Options | RegexOptions.Compiled);

    // An IPv6 address without brackets: fe80::1c2b:3a4d%12 (not ::1, a time such as 12:05:09, or C++'s name::name)
    private static readonly Regex Ipv6Bare = new(
        @"(?<![\w:.])(?!::1(?![\w:]))(?:(?:[0-9A-F]{1,4}:){7}[0-9A-F]{1,4}|(?:[0-9A-F]{1,4}:){0,6}[0-9A-F]{0,4}::(?:[0-9A-F]{1,4}:){0,6}[0-9A-F]{1,4})(?:%\w+)?(?![\w:]|\.\d)",
        Options | RegexOptions.Compiled);

    // A file or folder as error messages quote it: 'C:\Users\name\Documents\Letter.docx' or "/home/name/Letter.odt"
    private static readonly Regex QuotedPath = new(
        @"(?<q>['""])(?:[A-Z]:[\\/]|\\\\|/(?=[^/'""\r\n]+/)|<home>[\\/])[^'""\r\n]*?(?<ext>\.[A-Z0-9]{1,6})?\k<q>", Options | RegexOptions.Compiled);

    // Ready KVM's own files, whose names help and say nothing about the user
    private static readonly Regex OwnFile = new(
        @"[\\/]\.?ready ?kvm(?:-update)?[\\/](?:profiles[\\/]\w+[\\/])?(?:logs(?:[\\/][\w.]+)?|(?:settings|updates|control|window|status|screen|readykvm)[\w.-]*|package[\\/].*)['""]$",
        Options | RegexOptions.Compiled);

    // A network adapter's hardware address: 1A-2B-3C-4D-5E-6F or 1a:2b:3c:4d:5e:6f
    private static readonly Regex Mac = new(@"(?<![\w:-])[0-9A-F]{2}(?<sep>[:-])(?:[0-9A-F]{2}\k<sep>){4}[0-9A-F]{2}(?![\w:-])", Options | RegexOptions.Compiled);

    // The IDs of PCs, networks and copies
    private static readonly Regex Id = new(
        @"\{?(?<![0-9A-F])[0-9A-F]{8}-(?:[0-9A-F]{4}-){3}[0-9A-F]{12}(?![0-9A-F])\}?|(?<![0-9A-F])[0-9A-F]{32}(?![0-9A-F])", Options | RegexOptions.Compiled);

    // A Windows account's security ID
    private static readonly Regex Sid = new(@"\bS-1-5-21(?:-\d+){3,}", Options | RegexOptions.Compiled);

    // Words too common to mask as a name: a PC called "Desktop" mustn't take that word out of every line
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "users", "admin", "administrator", "owner", "guest", "system", "root", "home", "default", "public",
        "ready", "kvm", "readykvm", "another", "unknown", "unknown pc", "this pc", "network", "pointer", "windows", "linux", "mouse",
        "keyboard", "clipboard", "screen", "input", "helper", "window", "portal", "wayland", "gnome", "session",
    };

    /// <summary>Far more than anyone has; every name is looked for in every line.</summary>
    private const int MaxNames = 300;

    private static readonly string Profile = ProfileFolder();
    private static readonly Regex? UserName = WholeWord(Environment.UserName);
    private static readonly Regex? MachineName = WholeWord(Environment.MachineName);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Marks = new(StringComparer.OrdinalIgnoreCase);
    private static (Regex Pattern, string Mark)[] _names = [];
    private static int _pcs = 1;

    /// <summary>What this PC calls itself, if that isn't its Windows or Linux name.</summary>
    public static void AddThisPc(string? name) => Add(name, () => PcMark);

    /// <summary>
    /// Another PC: it's called &lt;pc-2&gt;, &lt;pc-3&gt; and so on, so a log still shows which PC did what. (Names of
    /// PCs seen on the network count too: they often have their owner's name in them.)
    /// </summary>
    public static void AddPc(string? name) => Add(name, () => $"<pc-{++_pcs}>");

    /// <summary>A network's name: a Wi-Fi's name can tell where someone lives.</summary>
    public static void AddNetwork(string? name) => Add(name, () => NetworkMark);

    /// <summary>The text with the personal details in it masked.</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            if (Profile.Length > 3)
            {
                text = text.Replace(Profile, ProfileMark, StringComparison.OrdinalIgnoreCase)
                    .Replace(Profile.Replace('\\', '/'), ProfileMark, StringComparison.OrdinalIgnoreCase);
            }

            text = QuotedPath.Replace(text, m => OwnFile.IsMatch(m.Value) ? m.Value : $"{m.Groups["q"].Value}{FileMark}{m.Groups["ext"].Value}{m.Groups["q"].Value}");
            text = UsersFolder.Replace(text, m => m.Groups["lead"].Value + UserMark);
            text = Email.Replace(text, EmailMark);
            text = Id.Replace(text, IdMark);
            text = Sid.Replace(text, IdMark);
            text = Mac.Replace(text, MacMark);
            text = Ipv6.Replace(text, "[" + IpMark + "]");
            text = Ipv4.Replace(text, IpMark);
            text = Ipv6Bare.Replace(text, IpMark);
            foreach (var (pattern, mark) in Volatile.Read(ref _names))
            {
                text = pattern.Replace(text, mark);
            }

            if (MachineName is not null)
            {
                text = MachineName.Replace(text, PcMark);
            }

            if (UserName is not null)
            {
                text = UserName.Replace(text, UserMark);
            }

            return text;
        }
        catch
        {
            // Masking must never lose the fact that there was a line: with no way to mask it, say so instead
            return "(a line that couldn't be checked for personal details was left out)";
        }
    }

    private static void Add(string? name, Func<string> mark)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (Gate)
        {
            if (Marks.ContainsKey(name) || Marks.Count >= MaxNames || name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                || Pattern(name) is not { } pattern)
            {
                return;
            }

            var chosen = mark();
            Marks[name] = chosen;

            // Longer names first: "Office PC 2" before "Office PC"
            Volatile.Write(ref _names, [.. _names.Append((pattern, chosen)).OrderByDescending(n => n.Item1.ToString().Length)]);
        }
    }

    private static Regex? WholeWord(string? word) => Pattern(word?.Trim());

    private static Regex? Pattern(string? word) =>
        string.IsNullOrEmpty(word) || word.Length < 3 || CommonWords.Contains(word)
            ? null
            : new Regex(@"(?<![\w<])" + Regex.Escape(word) + @"(?![\w>])", Options);

    private static string ProfileFolder()
    {
        try
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        }
        catch
        {
            return string.Empty;
        }
    }
}
