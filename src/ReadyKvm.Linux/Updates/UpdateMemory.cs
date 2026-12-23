using System.Text.Json;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Updates;

/// <summary>
/// What's remembered about updates (updates.json in the settings folder). The service, the window and the "readykvm
/// update" command each read it again before they change it, so they agree on it.
/// </summary>
internal sealed record UpdateMemory
{
    public const string FileName = "updates.json";

    /// <summary>When GitHub last answered.</summary>
    public DateTime? LastCheckUtc { get; init; }

    /// <summary>A version the user doesn't want to be reminded of ("0.10.1").</summary>
    public string? SkipVersion { get; init; }

    /// <summary>The version a notification was shown for: each is announced once.</summary>
    public string? Announced { get; init; }

    /// <summary>The version being installed. The window that opens afterwards says how it went, once.</summary>
    public string? Installing { get; init; }

    public static UpdateMemory Load(string folder)
    {
        try
        {
            var file = Path.Combine(folder, FileName);
            return File.Exists(file) ? JsonSerializer.Deserialize<UpdateMemory>(File.ReadAllText(file), ControlProtocol.Json) ?? new UpdateMemory() : new UpdateMemory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UpdateMemory(); // nothing in it is needed to work
        }
    }

    public static UpdateMemory Change(string folder, Func<UpdateMemory, UpdateMemory> change)
    {
        var changed = change(Load(folder));
        try
        {
            var file = Path.Combine(folder, FileName);
            var temp = $"{file}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(changed, ControlProtocol.Json));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"What's known about updates couldn't be saved: {ex.Message}");
        }

        return changed;
    }

    /// <summary>
    /// How the last update went, for the window that opens after it: null if there wasn't one, or it was said before.
    /// </summary>
    public static (bool Installed, string Text)? TakeOutcome(string folder, string currentVersion)
    {
        if (Load(folder).Installing is not { } version)
        {
            return null;
        }

        Change(folder, m => m with { Installing = null });
        return version == currentVersion
            ? (true, $"Updated to version {version}.")
            : (false, $"Version {version} wasn't installed, so this is still version {currentVersion}. The update's log is in the log folder (update.log).");
    }
}
