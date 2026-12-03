using System.Text;
using System.Text.Json;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON. Updates are copy-on-write so any thread can read
/// <see cref="Current"/> without locking. The security key and identity key are stored through the
/// platform's <see cref="ISecretProtector"/> (DPAPI on Windows).
/// </summary>
public sealed class SettingsStore
{
    private readonly object _gate = new();
    private readonly ISecretProtector _secrets;
    private AppSettings _current = new();

    public SettingsStore(string directory, ISecretProtector secrets)
    {
        DirectoryPath = directory;
        FilePath = Path.Combine(directory, "settings.json");
        _secrets = secrets;
    }

    /// <summary>For tests: secrets are stored unencrypted.</summary>
    internal SettingsStore(string directory)
        : this(directory, new FilePermissionSecretProtector())
    {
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

        foreach (var peer in settings.ApprovedPeers)
        {
            peer.PairingKey = Unprotect(peer.ProtectedPairingKey) is { } pairingBytes && Encoding.UTF8.GetString(pairingBytes) is var pairing
                && SecurityKey.IsValid(pairing) ? pairing : null;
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
            foreach (var peer in settings.ApprovedPeers)
            {
                peer.ProtectedPairingKey = peer.PairingKey is { Length: > 0 } pairing ? Protect(Encoding.UTF8.GetBytes(pairing)) : null;
            }

            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, AppSettings.JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings", ex);
        }
    }

    private string Protect(byte[] value) => _secrets.Protect(value);

    private byte[]? Unprotect(string? value) => string.IsNullOrEmpty(value) ? null : _secrets.Unprotect(value);
}
