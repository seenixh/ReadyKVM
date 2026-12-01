using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ReadyKvm.Core.Security;

/// <summary>
/// This PC's identity: its id, name and long-term identity key (ECDSA P-256). The private key never leaves
/// the PC. Every connection proves ownership of it, so a PC you approved once can't be impersonated by a
/// device that merely copies its id or name.
/// </summary>
public sealed class LocalIdentity
{
    // Crypto labels keep the app's original name: changing them would break existing identities and codes.
    private static readonly byte[] ProofLabel = Encoding.ASCII.GetBytes("glide-identity-proof-v2");
    private static readonly byte[] CodeLabel = Encoding.ASCII.GetBytes("glide-verification-code-v1");
    private readonly byte[] _privateKey;

    public LocalIdentity(Guid machineId, string machineName, byte[] identityPrivateKey)
        : this(machineId, machineName, identityPrivateKey, advertisedPublicKey: null)
    {
    }

    /// <summary>Test hook: advertise a public key that does not match the private key (an impersonator).</summary>
    internal LocalIdentity(Guid machineId, string machineName, byte[] identityPrivateKey, byte[]? advertisedPublicKey)
    {
        MachineId = machineId;
        MachineName = machineName;
        _privateKey = identityPrivateKey;
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(identityPrivateKey, out _);
        PublicKey = advertisedPublicKey ?? key.ExportSubjectPublicKeyInfo();
    }

    public Guid MachineId { get; }

    public string MachineName { get; }

    /// <summary>The identity public key (SubjectPublicKeyInfo), shared with other PCs.</summary>
    public byte[] PublicKey { get; }

    public static byte[] GenerateKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKey();
    }

    public static bool IsValidKey(byte[]? privateKey)
    {
        if (privateKey is not { Length: > 0 })
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(privateKey, out _);
            return key.KeySize == 256;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static LocalIdentity CreateNew(Guid machineId, string machineName) => new(machineId, machineName, GenerateKey());

    /// <summary>
    /// Six-digit code that two PCs both display for the same pair of identities. If a device sat in the middle of
    /// the connection, each PC would see a different code.
    /// </summary>
    public static string VerificationCode(byte[] identityA, byte[] identityB)
    {
        var (first, second) = identityA.AsSpan().SequenceCompareTo(identityB) <= 0 ? (identityA, identityB) : (identityB, identityA);
        var hash = SHA256.HashData([.. CodeLabel, .. first, .. second]);
        var number = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return $"{number / 1000:000} {number % 1000:000}";
    }

    internal byte[] SignProof(string role, byte[] transcript)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(_privateKey, out _);
        return key.SignData(ProofData(role, transcript), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    internal static bool VerifyProof(byte[] publicKey, string role, byte[] transcript, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.KeySize == 256
                && key.VerifyData(ProofData(role, transcript), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] ProofData(string role, byte[] transcript) => [.. ProofLabel, .. Encoding.ASCII.GetBytes(role), .. transcript];
}
