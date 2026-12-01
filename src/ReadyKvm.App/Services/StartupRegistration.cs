using Microsoft.Win32;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.App.Services;

/// <summary>
/// Adds or removes Ready KVM from the current user's "run at sign-in" list. The registry value itself is the
/// source of truth, because the installer can create it too (installer\ReadyKVM.iss uses the same name).
/// </summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled(string? profile)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName(profile)) is string;
        }
        catch
        {
            return false;
        }
    }

    public static void Apply(bool enabled, string? profile)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null)
            {
                return;
            }

            if (enabled && Environment.ProcessPath is { } exe)
            {
                key.SetValue(ValueName(profile), Command(exe, profile));
            }
            else
            {
                key.DeleteValue(ValueName(profile), throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Could not update the start-with-Windows setting", ex);
        }
    }

    /// <summary>
    /// At startup: points an existing entry at this copy of the app (it may have moved), and replaces the entry
    /// made when the app was still called Glide.
    /// </summary>
    public static void Refresh(string? profile)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null || Environment.ProcessPath is not { } exe)
            {
                return;
            }

            var legacyName = string.IsNullOrEmpty(profile) ? LegacyMigration.LegacyName : $"{LegacyMigration.LegacyName} ({profile})";
            var hadLegacy = key.GetValue(legacyName) is not null;
            if (hadLegacy)
            {
                key.DeleteValue(legacyName, throwOnMissingValue: false);
            }

            if (hadLegacy || key.GetValue(ValueName(profile)) is not null)
            {
                key.SetValue(ValueName(profile), Command(exe, profile));
            }
        }
        catch (Exception ex)
        {
            Log.Error("Could not refresh the start-with-Windows entry", ex);
        }
    }

    private static string ValueName(string? profile) => string.IsNullOrEmpty(profile) ? "Ready KVM" : $"Ready KVM ({profile})";

    private static string Command(string exe, string? profile) =>
        string.IsNullOrEmpty(profile) ? $"\"{exe}\" --minimized" : $"\"{exe}\" --minimized --profile \"{profile}\"";
}
