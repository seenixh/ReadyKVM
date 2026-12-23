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
        FilePath = Path.Combine(directory, FileName);
        BackupPath = FilePath + ".bak";
        _secrets = secrets;
    }

    /// <summary>For tests: secrets are stored unencrypted.</summary>
    internal SettingsStore(string directory)
        : this(directory, new FilePermissionSecretProtector())
    {
    }

    public string DirectoryPath { get; }

    public const string FileName = "settings.json";

    public string FilePath { get; }

    /// <summary>A second copy, written after the first: a power cut can damage one of them, not both.</summary>
    public string BackupPath { get; }

    /// <summary>What happened to the settings when they were loaded, if the user should know; null otherwise.</summary>
    public string? LoadProblem { get; private set; }

    public AppSettings Current => Volatile.Read(ref _current);

    public event Action? Changed;

    public void Load()
    {
        LoadProblem = null;
        AppSettings settings;
        try
        {
            settings = File.Exists(FilePath) ? Read(FilePath) : new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Error("The settings file can't be read", ex);
            try
            {
                File.Copy(FilePath, FilePath + ".corrupt", overwrite: true);
            }
            catch
            {
                // Best effort: only to look into it.
            }

            settings = ReadBackup() ?? new AppSettings();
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
        settings.CornerPixels = Math.Clamp(settings.CornerPixels, 1, 200);
        KeepNamesOutOfLog(settings);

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
            KeepNamesOutOfLog(copy);
            Volatile.Write(ref _current, copy);
            Save(copy);
        }

        Changed?.Invoke();
    }

    /// <summary>The names of the user's PCs and networks: the log shows a mark instead.</summary>
    public static void KeepNamesOutOfLog(AppSettings settings)
    {
        LogPrivacy.AddThisPc(settings.MachineNameOverride);
        foreach (var name in settings.KnownPeers.Select(k => k.Name)
            .Concat(settings.ApprovedPeers.Select(a => a.Name))
            .Concat(settings.BlockedPeers.Select(b => b.Name))
            .Concat(settings.LayoutNames.Values))
        {
            LogPrivacy.AddPc(name);
        }

        foreach (var network in settings.TrustedNetworks)
        {
            LogPrivacy.AddNetwork(network.Name);
        }
    }

    /// <summary>
    /// Reads a settings file. One that's in use for a moment (by a backup program or a virus scanner) is tried again:
    /// starting without this PC's identity and pairings because of that would lose them.
    /// </summary>
    private static AppSettings Read(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), AppSettings.JsonOptions)
                    ?? throw new InvalidDataException("The file has no settings in it.");
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(100);
            }
        }
    }

    private AppSettings? ReadBackup()
    {
        try
        {
            if (File.Exists(BackupPath))
            {
                var settings = Read(BackupPath);
                Log.Warn("The settings were restored from their backup copy");
                LoadProblem = "The settings file was damaged, so Ready KVM is using its backup copy. Your paired PCs and settings are kept.";
                return settings;
            }
        }
        catch (Exception ex)
        {
            Log.Error("The backup copy of the settings can't be read either", ex);
        }

        Log.Warn("Starting with new settings");
        LoadProblem = "The settings file was damaged and there's no backup copy, so Ready KVM started with new settings. Pair your PCs again on the Devices page.";
        return null;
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

            var json = JsonSerializer.SerializeToUtf8Bytes(settings, AppSettings.JsonOptions);
            WriteSafely(FilePath, json);
            WriteSafely(BackupPath, json);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings", ex);
        }
    }

    /// <summary>Writes a file so that a crash or power cut leaves the old one or the new one, never half of it.</summary>
    private static void WriteSafely(string path, byte[] contents)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(contents);
            stream.Flush(flushToDisk: true); // before it takes the old one's place, not some time after
        }

        File.Move(temp, path, overwrite: true);
    }

    private string Protect(byte[] value) => _secrets.Protect(value);

    private byte[]? Unprotect(string? value) => string.IsNullOrEmpty(value) ? null : _secrets.Unprotect(value);
}
