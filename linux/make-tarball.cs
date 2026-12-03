// Packs a folder into a .tar.gz with Linux file permissions (files made on Windows have none): the program
// and *.sh scripts are executable. Text files get Linux line endings.
// Usage: dotnet run make-tarball.cs -- <folder> <output.tar.gz>
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: dotnet run make-tarball.cs -- <folder> <output.tar.gz>");
    return 2;
}

var source = Path.GetFullPath(args[0]).TrimEnd(Path.DirectorySeparatorChar);
var output = Path.GetFullPath(args[1]);
var root = Path.GetFileName(source);
string[] textExtensions = [".sh", ".service", ".desktop", ".txt", ".rules", ".md", ".svg"];
const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
const UnixFileMode Regular = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

using (var file = File.Create(output))
using (var gzip = new GZipStream(file, CompressionLevel.SmallestSize))
using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
{
    var now = DateTimeOffset.UtcNow;
    tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, root + "/") { Mode = Executable, ModificationTime = now });
    foreach (var path in Directory.GetFiles(source).Order(StringComparer.Ordinal))
    {
        var name = Path.GetFileName(path);
        var data = File.ReadAllBytes(path);
        if (textExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
        {
            data = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("\r\n", "\n"));
        }

        var executable = name == "readykvm" || name.EndsWith(".sh", StringComparison.Ordinal);
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{root}/{name}")
        {
            Mode = executable ? Executable : Regular,
            ModificationTime = now,
            DataStream = new MemoryStream(data),
        });
        Console.WriteLine($"  {(executable ? "rwxr-xr-x" : "rw-r--r--")}  {root}/{name}");
    }
}

Console.WriteLine($"Wrote {output}");
return 0;
