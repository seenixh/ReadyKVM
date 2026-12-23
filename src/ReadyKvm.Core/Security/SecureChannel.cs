using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Security;

public enum AuthMode : byte
{
    /// <summary>Both PCs share the same security key.</summary>
    SecurityKey = 1,

    /// <summary>Both PCs have Trusted Network mode on and are connected to a network the user marked as trusted.</summary>
    TrustedNetwork = 2,
}

public enum HandshakeFailure : byte
{
    ProtocolError = 1,
    VersionMismatch = 2,
    AuthenticationFailed = 3,
    Blocked = 4,
    TrustedNetworkUnavailable = 5,
    SelfConnection = 6,
    IdentityInvalid = 7,
}

public sealed class HandshakeException : Exception
{
    public HandshakeException(HandshakeFailure reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    public HandshakeFailure Reason { get; }
}

/// <summary>A pre-shared secret for the handshake, with the security key it comes from (null in trusted network mode).</summary>
public sealed class HandshakeSecret
{
    public static readonly HandshakeSecret TrustedNetwork = new(SecurityKey.TrustedNetworkPsk, null);

    private HandshakeSecret(byte[] psk, string? key)
    {
        Psk = psk;
        Key = key;
    }

    public byte[] Psk { get; }

    public string? Key { get; }

    public static HandshakeSecret FromKey(string key) => new(SecurityKey.DerivePsk(key), SecurityKey.Format(key));
}

/// <summary>Supplies secrets and access rules to the handshake.</summary>
public interface IHandshakePolicy
{
    /// <summary>
    /// The secrets this PC accepts from a PC in a mode, the likeliest first. Empty if that mode is not allowed right
    /// now. <see cref="Guid.Empty"/> asks for the secrets to use with a PC that isn't known yet.
    /// </summary>
    IReadOnlyList<HandshakeSecret> GetSecrets(AuthMode mode, Guid peerId);

    bool IsBlocked(Guid peerId);
}

/// <summary>
/// An authenticated, encrypted, length-framed channel over a TCP stream.
/// <para>
/// Handshake (protocol 2): each side sends an ephemeral P-256 ECDH key and its long-term identity public key.
/// Session keys come from HKDF(ECDH secret, salt = pre-shared secret, info = transcript hash), so only a peer
/// that knows the pre-shared secret derives the same keys. Each side then sends an encrypted confirmation that
/// includes a signature over the transcript made with its identity key, proving it owns that identity.
/// All later frames use AES-256-GCM with per-direction keys and counter nonces.
/// </para>
/// <para>
/// In <see cref="AuthMode.SecurityKey"/> mode the pre-shared secret is the PBKDF2-stretched security key,
/// which authorizes both ends. In <see cref="AuthMode.TrustedNetwork"/> mode it is a fixed value: traffic is
/// still encrypted, and the identity proof lets the user approve each new PC once (comparing
/// <see cref="VerificationCode"/> on both screens) and recognise it afterwards.
/// </para>
/// <para>
/// The accepting PC may know more than one key for the connecting PC (its own key, and the key the two were
/// paired with). It tries each against the connecting PC's confirmation; nothing about the keys goes on the wire.
/// </para>
/// </summary>
public sealed class SecureChannel : IDisposable
{
    public const byte ProtocolVersion = 2;
    public const int MaxFrameSize = 64 * 1024 * 1024;
    private const uint Magic = 0x31444C47; // "GLD1"
    private const int TagSize = 16;
    private const int NonceSize = 12;
    private const int MaxHelloSize = 8 * 1024;
    private const int MaxIdentityKeySize = 512;
    private const int ConfirmHashSize = 32;
    private const int SignatureSize = 64;

    private readonly Stream _stream;
    private readonly AesGcm _sendAead;
    private readonly AesGcm _receiveAead;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly byte[] _sendNonce = new byte[NonceSize];
    private readonly byte[] _receiveNonce = new byte[NonceSize];
    private readonly byte[] _lengthBuffer = new byte[4];
    private ulong _sendCounter;
    private ulong _receiveCounter;

    private SecureChannel(
        Stream stream, byte[] sendKey, byte[] receiveKey, Guid remoteId, string remoteName,
        byte[] remoteIdentityKey, byte[] localIdentityKey, AuthMode mode, bool isInitiator, string? usedKey)
    {
        _stream = stream;
        _sendAead = new AesGcm(sendKey, TagSize);
        _receiveAead = new AesGcm(receiveKey, TagSize);
        RemoteId = remoteId;
        RemoteName = remoteName;
        RemoteIdentityKey = remoteIdentityKey;
        VerificationCode = LocalIdentity.VerificationCode(localIdentityKey, remoteIdentityKey);
        Mode = mode;
        IsInitiator = isInitiator;
        UsedKey = usedKey;
    }

    public Guid RemoteId { get; }

    public string RemoteName { get; }

    /// <summary>The other PC's identity public key, already proven by its signature.</summary>
    public byte[] RemoteIdentityKey { get; }

    /// <summary>Six-digit code both PCs can show to confirm they are talking to each other directly.</summary>
    public string VerificationCode { get; }

    public AuthMode Mode { get; }

    public bool IsInitiator { get; }

    /// <summary>The security key that authenticated this connection (null in trusted network mode).</summary>
    internal string? UsedKey { get; }

    /// <summary>Connects with the first secret the policy gives for a PC that isn't known yet (this PC's own key).</summary>
    public static Task<SecureChannel> ConnectAsync(
        Stream stream, LocalIdentity local, AuthMode mode, IHandshakePolicy policy, CancellationToken ct) =>
        ConnectAsync(stream, local, mode, policy.GetSecrets(mode, Guid.Empty).FirstOrDefault(), policy, ct);

    public static async Task<SecureChannel> ConnectAsync(
        Stream stream, LocalIdentity local, AuthMode mode, HandshakeSecret? secret, IHandshakePolicy policy, CancellationToken ct)
    {
        var psk = secret?.Psk ?? throw new HandshakeException(
            mode == AuthMode.TrustedNetwork ? HandshakeFailure.TrustedNetworkUnavailable : HandshakeFailure.AuthenticationFailed,
            mode == AuthMode.TrustedNetwork ? "This PC is not on a trusted network." : "No security key is set.");

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var hello = new PacketWriter()
            .U32(Magic)
            .U8(ProtocolVersion)
            .U8((byte)mode)
            .Guid(local.MachineId)
            .String(local.MachineName)
            .Bytes(ecdh.PublicKey.ExportSubjectPublicKeyInfo())
            .Raw(RandomNumberGenerator.GetBytes(32))
            .Bytes(local.PublicKey)
            .ToArray();
        await WritePlainFrameAsync(stream, hello, ct).ConfigureAwait(false);

        var reply = await ReadPlainFrameAsync(stream, MaxHelloSize, ct).ConfigureAwait(false)
            ?? throw new HandshakeException(HandshakeFailure.ProtocolError, "The other PC closed the connection during the handshake.");

        Guid remoteId;
        string remoteName;
        byte[] remoteKey;
        byte[] remoteIdentity;
        try
        {
            var r = new PacketReader(reply);
            if (r.U32() != Magic)
            {
                throw new HandshakeException(HandshakeFailure.ProtocolError, "The other side is not running Ready KVM.");
            }

            var version = r.U8();
            if (r.U8() != 0)
            {
                var reason = (HandshakeFailure)r.U8();
                throw new HandshakeException(reason, r.String() ?? "The other PC rejected the connection.");
            }

            if (version != ProtocolVersion)
            {
                throw new HandshakeException(HandshakeFailure.VersionMismatch, "The other PC runs a different Ready KVM version. Update both PCs to the same version.");
            }

            remoteId = r.Guid();
            remoteName = r.RequiredString();
            Diagnostics.LogPrivacy.AddPc(remoteName);
            remoteKey = r.RequiredBytes();
            _ = r.Raw(32);
            remoteIdentity = ReadIdentityKey(r);
        }
        catch (InvalidDataException)
        {
            throw new HandshakeException(HandshakeFailure.ProtocolError, "Malformed handshake from the other PC.");
        }

        if (remoteId == local.MachineId)
        {
            throw new HandshakeException(HandshakeFailure.SelfConnection, "Tried to connect to this same PC.");
        }

        if (policy.IsBlocked(remoteId))
        {
            throw new HandshakeException(HandshakeFailure.Blocked, $"{remoteName} is blocked.");
        }

        var keys = DeriveKeys(ecdh, remoteKey, psk, hello, reply);
        var channel = new SecureChannel(stream, keys.ClientToServer, keys.ServerToClient, remoteId, remoteName,
            remoteIdentity, local.PublicKey, mode, isInitiator: true, secret.Key);
        try
        {
            await channel.SendAsync(Confirmation(local, "client", keys.Transcript), ct).ConfigureAwait(false);
            var confirm = await channel.ReceiveAsync(ct).ConfigureAwait(false);
            if (confirm is null || !HashMatches(confirm, "server", keys.Transcript))
            {
                throw AuthFailed(mode);
            }

            if (!LocalIdentity.VerifyProof(remoteIdentity, "server", keys.Transcript, confirm.AsSpan(ConfirmHashSize)))
            {
                throw IdentityInvalid(remoteName);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or InvalidDataException)
        {
            channel.Dispose();
            throw AuthFailed(mode);
        }
        catch
        {
            channel.Dispose();
            throw;
        }

        return channel;
    }

    public static async Task<SecureChannel> AcceptAsync(
        Stream stream, LocalIdentity local, IHandshakePolicy policy, CancellationToken ct)
    {
        var hello = await ReadPlainFrameAsync(stream, MaxHelloSize, ct).ConfigureAwait(false)
            ?? throw new HandshakeException(HandshakeFailure.ProtocolError, "Connection closed before the handshake.");

        AuthMode mode;
        Guid remoteId;
        string remoteName;
        byte[] remoteKey;
        byte[] remoteIdentity;
        try
        {
            var r = new PacketReader(hello);
            if (r.U32() != Magic)
            {
                throw new HandshakeException(HandshakeFailure.ProtocolError, "Not a Ready KVM client.");
            }

            if (r.U8() != ProtocolVersion)
            {
                const string text = "This PC runs a different Ready KVM version. Update both PCs to the same version.";
                await RejectAsync(stream, HandshakeFailure.VersionMismatch, text, ct).ConfigureAwait(false);
                throw new HandshakeException(HandshakeFailure.VersionMismatch, "A PC with a different Ready KVM version tried to connect.");
            }

            mode = (AuthMode)r.U8();
            remoteId = r.Guid();
            remoteName = r.RequiredString();
            Diagnostics.LogPrivacy.AddPc(remoteName);
            remoteKey = r.RequiredBytes();
            _ = r.Raw(32);
            remoteIdentity = ReadIdentityKey(r);
        }
        catch (InvalidDataException)
        {
            throw new HandshakeException(HandshakeFailure.ProtocolError, "Malformed handshake.");
        }

        if (remoteId == local.MachineId)
        {
            await RejectAsync(stream, HandshakeFailure.SelfConnection, "That is this PC.", ct).ConfigureAwait(false);
            throw new HandshakeException(HandshakeFailure.SelfConnection, "Connection from self.");
        }

        if (policy.IsBlocked(remoteId))
        {
            await RejectAsync(stream, HandshakeFailure.Blocked, "This PC has blocked you.", ct).ConfigureAwait(false);
            throw new HandshakeException(HandshakeFailure.Blocked, $"Blocked PC {remoteName} tried to connect.");
        }

        var secrets = mode is AuthMode.SecurityKey or AuthMode.TrustedNetwork ? policy.GetSecrets(mode, remoteId) : [];
        if (secrets.Count == 0)
        {
            var reason = mode == AuthMode.TrustedNetwork ? HandshakeFailure.TrustedNetworkUnavailable : HandshakeFailure.AuthenticationFailed;
            var text = mode == AuthMode.TrustedNetwork
                ? "Trusted network pairing is not active on the other PC."
                : "The other PC does not accept security-key pairing.";
            await RejectAsync(stream, reason, text, ct).ConfigureAwait(false);
            throw new HandshakeException(reason, text);
        }

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var reply = new PacketWriter()
            .U32(Magic)
            .U8(ProtocolVersion)
            .U8(0)
            .Guid(local.MachineId)
            .String(local.MachineName)
            .Bytes(ecdh.PublicKey.ExportSubjectPublicKeyInfo())
            .Raw(RandomNumberGenerator.GetBytes(32))
            .Bytes(local.PublicKey)
            .ToArray();
        await WritePlainFrameAsync(stream, reply, ct).ConfigureAwait(false);

        // The client's confirmation shows which secret it used: only the right one decrypts it.
        byte[]? frame;
        try
        {
            frame = await ReadSealedFrameAsync(stream, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw AuthFailed(mode);
        }

        if (frame is null)
        {
            throw AuthFailed(mode);
        }

        foreach (var secret in secrets)
        {
            var keys = DeriveKeys(ecdh, remoteKey, secret.Psk, hello, reply);
            var channel = new SecureChannel(stream, keys.ServerToClient, keys.ClientToServer, remoteId, remoteName,
                remoteIdentity, local.PublicKey, mode, isInitiator: false, secret.Key);
            if (!channel.TryOpen(frame, out var confirm))
            {
                channel.Dispose();
                continue;
            }

            try
            {
                if (!HashMatches(confirm, "client", keys.Transcript))
                {
                    throw AuthFailed(mode);
                }

                if (!LocalIdentity.VerifyProof(remoteIdentity, "client", keys.Transcript, confirm.AsSpan(ConfirmHashSize)))
                {
                    throw IdentityInvalid(remoteName);
                }

                await channel.SendAsync(Confirmation(local, "server", keys.Transcript), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or InvalidDataException)
            {
                channel.Dispose();
                throw AuthFailed(mode);
            }
            catch
            {
                channel.Dispose();
                throw;
            }

            return channel;
        }

        throw AuthFailed(mode);
    }

    /// <summary>Encrypts and sends one frame. Safe to call from multiple threads.</summary>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxFrameSize - TagSize)
        {
            throw new InvalidOperationException("Message too large.");
        }

        var frame = new byte[4 + payload.Length + TagSize];
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Seal(payload.Span, frame);
            await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Receives and decrypts one frame. Returns null when the connection closed cleanly. Single reader only.</summary>
    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        var read = await _stream.ReadAtLeastAsync(_lengthBuffer, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < 4)
        {
            throw new EndOfStreamException();
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(_lengthBuffer);
        if (length < TagSize || length > MaxFrameSize)
        {
            throw new InvalidDataException("Invalid frame length.");
        }

        var frame = new byte[length];
        await _stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
        return Open(frame);
    }

    public void Dispose()
    {
        _sendAead.Dispose();
        _receiveAead.Dispose();
        _sendLock.Dispose();
    }

    private void Seal(ReadOnlySpan<byte> payload, byte[] frame)
    {
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length + TagSize);
        BinaryPrimitives.WriteUInt64LittleEndian(_sendNonce.AsSpan(4), _sendCounter++);
        _sendAead.Encrypt(_sendNonce, payload, frame.AsSpan(4, payload.Length), frame.AsSpan(4 + payload.Length, TagSize));
    }

    private byte[] Open(byte[] frame)
    {
        var plain = new byte[frame.Length - TagSize];
        BinaryPrimitives.WriteUInt64LittleEndian(_receiveNonce.AsSpan(4), _receiveCounter++);
        _receiveAead.Decrypt(_receiveNonce, frame.AsSpan(0, plain.Length), frame.AsSpan(plain.Length, TagSize), plain);
        return plain;
    }

    private bool TryOpen(byte[] frame, out byte[] plain)
    {
        try
        {
            plain = Open(frame);
            return true;
        }
        catch (CryptographicException)
        {
            plain = [];
            return false;
        }
    }

    /// <summary>Reads one encrypted frame without decrypting it (the handshake's confirmation, which is small).</summary>
    private static async Task<byte[]?> ReadSealedFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < 4)
        {
            throw new EndOfStreamException();
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < TagSize || length > MaxHelloSize)
        {
            throw new InvalidDataException("Invalid frame length.");
        }

        var frame = new byte[length];
        await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
        return frame;
    }

    private static byte[] ReadIdentityKey(PacketReader r)
    {
        var key = r.RequiredBytes();
        if (key.Length is 0 or > MaxIdentityKeySize)
        {
            throw new InvalidDataException("Invalid identity key.");
        }

        return key;
    }

    private static HandshakeException AuthFailed(AuthMode mode) => new(
        HandshakeFailure.AuthenticationFailed,
        mode == AuthMode.SecurityKey
            ? "Security keys do not match. Use the same key on both PCs."
            : "Trusted network pairing failed.");

    private static HandshakeException IdentityInvalid(string name) => new(
        HandshakeFailure.IdentityInvalid, $"{name} could not prove its identity.");

    /// <summary>Encrypted confirmation: transcript hash (proves the session keys) + identity signature (proves the identity key).</summary>
    private static byte[] Confirmation(LocalIdentity local, string role, byte[] transcript) =>
        [.. ConfirmHash(role, transcript), .. local.SignProof(role, transcript)];

    private static bool HashMatches(byte[] confirmation, string role, byte[] transcript) =>
        confirmation.Length == ConfirmHashSize + SignatureSize
        && CryptographicOperations.FixedTimeEquals(confirmation.AsSpan(0, ConfirmHashSize), ConfirmHash(role, transcript));

    private static byte[] ConfirmHash(string role, byte[] transcript) =>
        SHA256.HashData([.. Encoding.ASCII.GetBytes(role + " finished"), .. transcript]);

    private static (byte[] ClientToServer, byte[] ServerToClient, byte[] Transcript) DeriveKeys(
        ECDiffieHellman local, byte[] remotePublicKey, byte[] psk, byte[] clientHello, byte[] serverHello)
    {
        byte[] shared;
        try
        {
            using var remote = ECDiffieHellman.Create();
            remote.ImportSubjectPublicKeyInfo(remotePublicKey, out _);
            shared = local.DeriveRawSecretAgreement(remote.PublicKey);
        }
        catch (CryptographicException)
        {
            throw new HandshakeException(HandshakeFailure.ProtocolError, "Invalid key exchange data.");
        }

        var transcript = SHA256.HashData([.. clientHello, .. serverHello]);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, shared, psk);
        // Labels keep the app's original name so PCs on earlier versions of this protocol still interoperate.
        var c2s = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, [.. "glide c2s"u8.ToArray(), .. transcript]);
        var s2c = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, [.. "glide s2c"u8.ToArray(), .. transcript]);
        CryptographicOperations.ZeroMemory(shared);
        CryptographicOperations.ZeroMemory(prk);
        return (c2s, s2c, transcript);
    }

    private static async Task WritePlainFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadPlainFrameAsync(Stream stream, int maxSize, CancellationToken ct)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read < 4)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxSize)
        {
            throw new HandshakeException(HandshakeFailure.ProtocolError, "Invalid handshake frame.");
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return payload;
    }

    private static async Task RejectAsync(Stream stream, HandshakeFailure reason, string message, CancellationToken ct)
    {
        try
        {
            var reply = new PacketWriter().U32(Magic).U8(ProtocolVersion).U8(1).U8((byte)reason).String(message).ToArray();
            await WritePlainFrameAsync(stream, reply, ct).ConfigureAwait(false);
        }
        catch
        {
            // The connection is being dropped anyway.
        }
    }
}
