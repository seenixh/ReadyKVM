namespace ReadyKvm.Core.Protocol;

/// <summary>A file or folder that is part of a transfer. Paths are relative and use '/' separators.</summary>
public sealed record FileEntry(string RelativePath, long Size, bool IsDirectory);

/// <summary>Describes a set of files offered for transfer (clipboard copy or drag and drop).</summary>
public sealed record FileManifest(IReadOnlyList<FileEntry> Entries)
{
    public static readonly FileManifest Empty = new(Array.Empty<FileEntry>());

    /// <summary>
    /// What was selected (or is in a selected folder) but couldn't be read, so it isn't part of the offer. Only known
    /// on the PC the files are on: it isn't sent.
    /// </summary>
    public IReadOnlyList<string> Skipped { get; init; } = Array.Empty<string>();

    public long TotalBytes => Entries.Where(e => !e.IsDirectory).Sum(e => e.Size);

    public int FileCount => Entries.Count(e => !e.IsDirectory);

    /// <summary>Distinct top-level names (what the user actually selected).</summary>
    public IReadOnlyList<string> TopLevelNames =>
        Entries.Select(e => e.RelativePath.Split('/')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public string Describe()
    {
        var top = TopLevelNames;
        return top.Count == 1 ? top[0] : $"{top.Count} items";
    }

    /// <summary>For the log, without the names: they can say a lot about someone.</summary>
    public string Summary => $"{FileCount:N0} file{(FileCount == 1 ? string.Empty : "s")}, {TotalBytes / 1048576.0:0.0} MB";

    public void Write(PacketWriter w)
    {
        w.I32(Entries.Count);
        foreach (var e in Entries)
        {
            w.String(e.RelativePath).I64(e.Size).Bool(e.IsDirectory);
        }
    }

    public static FileManifest Read(PacketReader r)
    {
        var count = r.I32();
        if (count < 0 || count > 100_000)
        {
            throw new InvalidDataException("Too many files in manifest.");
        }

        var entries = new List<FileEntry>(count);
        for (var i = 0; i < count; i++)
        {
            entries.Add(new FileEntry(r.RequiredString(), r.I64(), r.Bool()));
        }

        return new FileManifest(entries);
    }
}
