using System.Security.Cryptography;
using System.Text;

namespace LiteCMS.Identity;

/// <summary>
/// TOTP (RFC 6238): 30-second steps, 6 digits, HMAC-SHA1 for compatibility with every authenticator app.
/// Accepts ±1 step for clock drift; the caller stores the last used step to block replays.
/// </summary>
public static class Totp
{
    public const int StepSeconds = 30;
    public const int Digits = 6;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static long StepAt(DateTimeOffset t) => t.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        for (var i = 7; i >= 0; i--) { counter[i] = (byte)(step & 0xff); step >>= 8; }
        var hash = HMACSHA1.HashData(secret, counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    /// <summary>Returns the matched step, or null. Steps at or before <paramref name="lastUsedStep"/> are refused (replay).</summary>
    public static long? Verify(byte[] secret, string code, DateTimeOffset now, long? lastUsedStep)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != Digits) return null;
        var current = StepAt(now);
        for (var d = -1; d <= 1; d++)
        {
            var step = current + d;
            if (lastUsedStep is { } last && step <= last) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), Encoding.ASCII.GetBytes(code)))
                return step;
        }
        return null;
    }

    /// <summary>otpauth:// URI for authenticator apps (shown as a QR code at enrolment).</summary>
    public static string Uri(byte[] secret, string issuer, string account) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}" +
        $"?secret={Base32.Encode(secret)}&issuer={System.Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
}

public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(byte[] data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] Decode(string text)
    {
        var clean = text.Trim().TrimEnd('=').Replace(" ", "").ToUpperInvariant();
        var bytes = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in clean)
        {
            var v = Alphabet.IndexOf(c);
            if (v < 0) throw new FormatException("Invalid base32 character.");
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8) { bytes.Add((byte)((buffer >> (bits - 8)) & 0xff)); bits -= 8; }
        }
        return bytes.ToArray();
    }
}

/// <summary>Random secrets, hashing and PKCE.</summary>
public static class Secrets
{
    /// <summary>A URL-safe random token (default 256 bits).</summary>
    public static string Token(int bytes = 32) => Base64Url.Encode(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>Stored form of any bearer secret: SHA-256, hex. The secret itself is never stored.</summary>
    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public static bool Matches(string secret, string storedHash) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(secret)), Encoding.ASCII.GetBytes(storedHash));

    /// <summary>6-digit email sign-in code.</summary>
    public static string EmailCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// <summary>10 single-use recovery codes like 7KQ2-M9XA (no ambiguous characters).</summary>
    public static IReadOnlyList<string> RecoveryCodes(int count = 10)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return Enumerable.Range(0, count).Select(_ =>
        {
            var c = RandomNumberGenerator.GetString(chars, 8);
            return $"{c[..4]}-{c[4..]}";
        }).ToList();
    }

    public static string NormalizeRecoveryCode(string code) => code.Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "") is var c && c.Length == 8 ? $"{c[..4]}-{c[4..]}" : code.Trim().ToUpperInvariant();

    /// <summary>PKCE S256 (OAuth 2.1 requires it): BASE64URL(SHA256(verifier)) == challenge.</summary>
    public static bool PkceMatches(string verifier, string challenge)
    {
        if (verifier.Length is < 43 or > 128) return false;
        var computed = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }
}

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        t += (t.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException("Invalid base64url.") };
        return Convert.FromBase64String(t);
    }
}
