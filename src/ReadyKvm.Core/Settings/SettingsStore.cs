using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON. Updates are copy-on-write so any thread can read
/// <see cref="Current"/> without locking.
/// </summary>
public sealed class SettingsStore
{
    // Keeps the app's original name: settings encrypted by earlier versions must still decrypt.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Glide.SecurityKey.v1");
    private readonly object _gate = new();
    private AppSettings _current = new();

    public SettingsStore(string directory)
    {
        DirectoryPath = directory;
        FilePath = Path.Combine(directory, "settings.json");
    }

    public string DirectoryPath { get; }

    public string FilePath { get; }

    public AppSettings Current => Volatile.Read(ref _current);

    public event Action? Changed;

    public void Load()
    {
        AppSettings settings;
        try
        {
            settings = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), AppSettings.JsonOptions) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Error("Settings file is unreadable; starting with defaults", ex);
            try
            {
                File.Copy(FilePath, FilePath + ".corrupt", overwrite: true);
            }
            catch
            {
                // Best effort backup.
            }

            settings = new AppSettings();
        }

        settings.SecurityKey = Unprotect(settings.ProtectedSecurityKey) is { } keyBytes ? Encoding.UTF8.GetString(keyBytes) : string.Empty;
        if (!SecurityKey.IsValid(settings.SecurityKey))
        {
            settings.SecurityKey = SecurityKey.Generate();
        }

        settings.IdentityKey = Unprotect(settings.ProtectedIdentityKey) ?? Array.Empty<byte>();
        if (!LocalIdentity.IsValidKey(settings.IdentityKey))
        {
            // New install, or upgrade from a version without identity keys.
            settings.IdentityKey = LocalIdentity.GenerateKey();
        }

        settings.SchemaVersion = Math.Max(settings.SchemaVersion, 2);

        if (settings.MachineId == Guid.Empty)
        {
            settings.MachineId = Guid.NewGuid();
        }

        lock (_gate)
        {
            Volatile.Write(ref _current, settings);
            Save(settings);
        }
    }

    /// <summary>Applies a change to a copy of the settings, saves it, then publishes it.</summary>
    public void Update(Action<AppSettings> mutate)
    {
        lock (_gate)
        {
            var copy = Current.Clone();
            mutate(copy);
            Volatile.Write(ref _current, copy);
            Save(copy);
        }

        Changed?.Invoke();
    }

    private void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            settings.ProtectedSecurityKey = Protect(Encoding.UTF8.GetBytes(settings.SecurityKey));
            settings.ProtectedIdentityKey = Protect(settings.IdentityKey);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, AppSettings.JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings", ex);
        }
    }

    private static string Protect(byte[] value) =>
        Convert.ToBase64String(ProtectedData.Protect(value, Entropy, DataProtectionScope.CurrentUser));

    private static byte[]? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Log.Warn("A stored key could not be decrypted (different Windows user?); a new one was generated");
            return null;
        }
    }
}
