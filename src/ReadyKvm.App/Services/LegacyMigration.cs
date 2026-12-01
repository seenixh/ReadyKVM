using System.Diagnostics;
using System.IO;
using System.Windows;

namespace ReadyKvm.App.Services;

/// <summary>Carries settings over from when the app was called Glide.</summary>
internal static class LegacyMigration
{
    public const string LegacyName = "Glide";

    /// <summary>
    /// Moves %LOCALAPPDATA%\Glide to the new data folder the first time Ready KVM runs, so pairings, approvals,
    /// the identity key and the layout are kept. Returns a note for the log, or null if there was nothing to do.
    /// </summary>
    public static string? MigrateData(string localAppData, string newRoot)
    {
        var legacy = Path.Combine(localAppData, LegacyName);
        if (File.Exists(Path.Combine(newRoot, "settings.json")) || !File.Exists(Path.Combine(legacy, "settings.json")))
        {
            return null;
        }

        if (!Directory.Exists(newRoot))
        {
            try
            {
                Directory.Move(legacy, newRoot);
                return $"Moved settings from {legacy}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Something still has a file open there (the old app's log): copy just the settings.
            }
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(legacy, "settings.json", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(newRoot, Path.GetRelativePath(legacy, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: false);
            }

            return $"Copied settings from {legacy}";
        }
        catch (Exception ex)
        {
            return $"Could not copy settings from {legacy}: {ex.Message}";
        }
    }

    /// <summary>
    /// The old app uses the same network ports, so both can't run at once. Offers to close it.
    /// </summary>
    public static void OfferToCloseOldVersion()
    {
        var running = Process.GetProcessesByName(LegacyName);
        try
        {
            if (running.Length == 0)
            {
                return;
            }

            var answer = MessageBox.Show(
                "Glide, the earlier version of this app, is still running. Both use the same network ports, so only one can run at a time.\n\nClose Glide now?",
                "Ready KVM", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            foreach (var process in running)
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(3000);
                }
                catch
                {
                    // Already gone, or not ours to close.
                }
            }
        }
        finally
        {
            foreach (var process in running)
            {
                process.Dispose();
            }
        }
    }
}
