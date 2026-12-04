using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ReadyKvm.Core.Security;

/// <summary>
/// The shared pairing key. Every PC in a group uses the same key (shown as XXXX-XXXX-XXXX-XXXX).
/// The key never travels over the network; it only seeds the handshake.
/// </summary>
public static class SecurityKey
{
    public const int MinimumLength = 16;

    // No 0/O or 1/I so keys are easy to read aloud and type.
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int Pbkdf2Iterations = 150_000;
    // Crypto labels keep the app's original name: changing them would break every existing pairing.
    private static readonly byte[] PskSalt = Encoding.UTF8.GetBytes("glide-pairing-key-v1");
    private static readonly ConcurrentDictionary<string, byte[]> PskCache = new();

    /// <summary>Pre-shared value used when two PCs pair automatically on a trusted network.</summary>
    public static readonly byte[] TrustedNetworkPsk = SHA256.HashData(Encoding.UTF8.GetBytes("glide-trusted-network-v1"));

    public static string Generate()
    {
        var chars = new char[MinimumLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return Format(new string(chars));
    }

    /// <summary>Upper-cases and strips separators so "abcd-efgh ..." and "ABCDEFGH..." are the same key.</summary>
    public static string Normalize(string? key) =>
        key is null ? string.Empty : new string(key.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static bool IsValid(string? key) => Normalize(key).Length >= MinimumLength;

    /// <summary>True when both are the same key, however they are written.</summary>
    public static bool AreSame(string? a, string? b) => Normalize(a) == Normalize(b);

    public static string Format(string key)
    {
        var normalized = Normalize(key);
        var sb = new StringBuilder();
        for (var i = 0; i < normalized.Length; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                sb.Append('-');
            }

            sb.Append(normalized[i]);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats a key while it's being typed (or pasted): upper case, with a dash after every four letters or digits,
    /// so the dashes never need typing. Returns the new text and where the caret goes: after the same letter or digit
    /// it was after, so typing, deleting and editing in the middle all feel normal.
    /// </summary>
    public static (string Text, int Caret) FormatWhileTyping(string? text, int caret)
    {
        text ??= string.Empty;
        caret = Math.Clamp(caret, 0, text.Length);
        var before = text.Take(caret).Count(char.IsLetterOrDigit);
        var formatted = Format(text);
        var position = before == 0 ? 0 : before + ((before - 1) / 4); // the dashes in front of it
        return (formatted, Math.Min(position, formatted.Length));
    }

    /// <summary>A key's blanks, as an empty key box shows them: ____-____-____-____.</summary>
    public static readonly string Blanks = string.Join('-', Enumerable.Repeat("____", MinimumLength / 4));

    /// <summary>
    /// The blanks still to fill after a key being typed (already formatted), so all the dashes show from the start:
    /// "K7QM-3" leaves "___-____-____". Nothing once a whole key is typed.
    /// </summary>
    public static string BlanksAfter(string? formatted)
    {
        var length = formatted?.Length ?? 0;
        return length < Blanks.Length ? Blanks[length..] : string.Empty;
    }

    /// <summary>Stretches the key with PBKDF2 so captured handshakes cannot be cheaply brute-forced.</summary>
    public static byte[] DerivePsk(string key)
    {
        var normalized = Normalize(key);
        return PskCache.GetOrAdd(normalized, k =>
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(k), PskSalt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32));
    }
}
