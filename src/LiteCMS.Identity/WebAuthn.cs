using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LiteCMS.Identity;

/// <summary>A passkey as stored: credential id, COSE public key, signature counter.</summary>
public sealed record PasskeyCredential(byte[] CredentialId, byte[] PublicKeyCose, uint SignCount, Guid Aaguid, bool BackupEligible);

public sealed class WebAuthnException(string message) : Exception(message);

/// <summary>
/// WebAuthn relying-party checks for passkeys (Level 2/3): registration with attestation "none" (we trust the user's
/// device, not a vendor certificate chain), and assertion verification with ES256 (-7) or RS256 (-257).
/// Checks type, challenge, origin, RP ID hash, user presence/verification and the signature counter.
/// </summary>
public static class WebAuthn
{
    public const int Es256 = -7;
    public const int Rs256 = -257;

    public static PasskeyCredential VerifyRegistration(string clientDataJsonB64, string attestationObjectB64, string expectedChallenge,
        IReadOnlyCollection<string> allowedOrigins, string rpId, bool requireUserVerification = true)
    {
        var clientData = Base64Url.Decode(clientDataJsonB64);
        CheckClientData(clientData, "webauthn.create", expectedChallenge, allowedOrigins);

        var att = Cbor.Decode(Base64Url.Decode(attestationObjectB64)) as Dictionary<object, object?>
                  ?? throw new WebAuthnException("Attestation object is not a CBOR map.");
        var authData = att.TryGetValue("authData", out var ad) && ad is byte[] b ? b : throw new WebAuthnException("Missing authData.");
        var parsed = AuthData.Parse(authData);
        CheckRp(parsed, rpId, requireUserVerification);
        if (!parsed.AttestedCredential) throw new WebAuthnException("No attested credential data.");
        var key = Cbor.Decode(parsed.CredentialPublicKey!) as Dictionary<object, object?> ?? throw new WebAuthnException("Bad COSE key.");
        _ = Cose.Algorithm(key); // throws if unsupported
        return new PasskeyCredential(parsed.CredentialId!, parsed.CredentialPublicKey!, parsed.SignCount, parsed.Aaguid, parsed.BackupEligible);
    }

    /// <returns>The new signature counter.</returns>
    public static uint VerifyAssertion(PasskeyCredential credential, string clientDataJsonB64, string authenticatorDataB64, string signatureB64,
        string expectedChallenge, IReadOnlyCollection<string> allowedOrigins, string rpId, bool requireUserVerification = true)
    {
        var clientData = Base64Url.Decode(clientDataJsonB64);
        CheckClientData(clientData, "webauthn.get", expectedChallenge, allowedOrigins);
        var authData = Base64Url.Decode(authenticatorDataB64);
        var parsed = AuthData.Parse(authData);
        CheckRp(parsed, rpId, requireUserVerification);

        var signed = new byte[authData.Length + 32];
        authData.CopyTo(signed, 0);
        SHA256.HashData(clientData).CopyTo(signed, authData.Length);
        var key = Cbor.Decode(credential.PublicKeyCose) as Dictionary<object, object?> ?? throw new WebAuthnException("Bad stored key.");
        if (!Cose.Verify(key, signed, Base64Url.Decode(signatureB64))) throw new WebAuthnException("Signature is not valid.");

        // A counter that does not increase signals a cloned authenticator (synced passkeys report 0 and are exempt).
        if (parsed.SignCount != 0 || credential.SignCount != 0)
            if (parsed.SignCount <= credential.SignCount) throw new WebAuthnException("Signature counter did not increase (possible cloned key).");
        return parsed.SignCount;
    }

    private static void CheckClientData(byte[] clientData, string type, string challenge, IReadOnlyCollection<string> origins)
    {
        using var doc = JsonDocument.Parse(clientData);
        var root = doc.RootElement;
        if (root.GetProperty("type").GetString() != type) throw new WebAuthnException($"clientData.type must be {type}.");
        var c = root.GetProperty("challenge").GetString() ?? "";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(c), Encoding.ASCII.GetBytes(challenge)))
            throw new WebAuthnException("Challenge does not match.");
        var origin = root.GetProperty("origin").GetString();
        if (origin is null || !origins.Contains(origin)) throw new WebAuthnException($"Origin {origin} is not allowed.");
        if (root.TryGetProperty("crossOrigin", out var co) && co.ValueKind == JsonValueKind.True) throw new WebAuthnException("Cross-origin ceremonies are not allowed.");
    }

    private static void CheckRp(AuthData a, string rpId, bool requireUv)
    {
        if (!CryptographicOperations.FixedTimeEquals(a.RpIdHash, SHA256.HashData(Encoding.UTF8.GetBytes(rpId))))
            throw new WebAuthnException("RP ID hash does not match.");
        if (!a.UserPresent) throw new WebAuthnException("User presence flag not set.");
        if (requireUv && !a.UserVerified) throw new WebAuthnException("User verification (biometric or PIN) is required.");
    }

    public sealed record AuthData(byte[] RpIdHash, bool UserPresent, bool UserVerified, bool BackupEligible, bool AttestedCredential,
        uint SignCount, Guid Aaguid, byte[]? CredentialId, byte[]? CredentialPublicKey)
    {
        public static AuthData Parse(byte[] d)
        {
            if (d.Length < 37) throw new WebAuthnException("authData too short.");
            var flags = d[32];
            var count = (uint)(d[33] << 24 | d[34] << 16 | d[35] << 8 | d[36]);
            var at = (flags & 0x40) != 0;
            if (!at) return new(d[..32], (flags & 1) != 0, (flags & 4) != 0, (flags & 8) != 0, false, count, Guid.Empty, null, null);
            if (d.Length < 55) throw new WebAuthnException("Attested credential data too short.");
            var aaguid = new Guid(d.AsSpan(37, 16), bigEndian: true);
            var idLen = d[53] << 8 | d[54];
            if (d.Length < 55 + idLen) throw new WebAuthnException("Credential id truncated.");
            var credId = d[55..(55 + idLen)];
            var keyStart = 55 + idLen;
            var keyLen = Cbor.ItemLength(d, keyStart);
            return new(d[..32], (flags & 1) != 0, (flags & 4) != 0, (flags & 8) != 0, true, count, aaguid, credId, d[keyStart..(keyStart + keyLen)]);
        }
    }
}

/// <summary>COSE_Key (RFC 9052/9053) → .NET keys. Supports EC2 P-256 (ES256) and RSA (RS256).</summary>
public static class Cose
{
    public static int Algorithm(Dictionary<object, object?> key)
    {
        var alg = Convert.ToInt32(key[3L]);
        if (alg is not (WebAuthn.Es256 or WebAuthn.Rs256)) throw new WebAuthnException($"Unsupported COSE algorithm {alg}; use ES256 or RS256.");
        return alg;
    }

    public static bool Verify(Dictionary<object, object?> key, byte[] data, byte[] signature)
    {
        switch (Algorithm(key))
        {
            case WebAuthn.Es256:
                using (var ec = ECDsa.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = (byte[])key[-2L]!, Y = (byte[])key[-3L]! },
                }))
                    return ec.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            default:
                using (var rsa = RSA.Create(new RSAParameters { Modulus = (byte[])key[-1L]!, Exponent = (byte[])key[-2L]! }))
                    return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
    }

    public static byte[] EncodeEs256(ECParameters p) => Cbor.EncodeMap(new()
    {
        [1L] = 2L, [3L] = (long)WebAuthn.Es256, [-1L] = 1L, [-2L] = p.Q.X!, [-3L] = p.Q.Y!,
    });
}

/// <summary>Minimal CBOR (RFC 8949) for WebAuthn: unsigned/negative ints, byte/text strings, arrays, maps, simple values.</summary>
public static class Cbor
{
    public static object? Decode(byte[] data)
    {
        var pos = 0;
        var v = Read(data, ref pos, 0);
        return v;
    }

    /// <summary>Length in bytes of the CBOR item starting at <paramref name="start"/>.</summary>
    public static int ItemLength(byte[] data, int start)
    {
        var pos = start;
        Read(data, ref pos, 0);
        return pos - start;
    }

    private static object? Read(byte[] d, ref int p, int depth)
    {
        if (depth > 16) throw new WebAuthnException("CBOR nesting too deep.");
        if (p >= d.Length) throw new WebAuthnException("CBOR truncated.");
        var ib = d[p++];
        var major = ib >> 5;
        var info = ib & 0x1f;
        ulong arg = info switch
        {
            < 24 => (ulong)info,
            24 => Take(d, ref p, 1),
            25 => Take(d, ref p, 2),
            26 => Take(d, ref p, 4),
            27 => Take(d, ref p, 8),
            _ => throw new WebAuthnException("Indefinite-length CBOR is not supported."),
        };
        switch (major)
        {
            case 0: return (long)arg;
            case 1: return -1 - (long)arg;
            case 2:
            case 3:
                if (arg > (ulong)(d.Length - p)) throw new WebAuthnException("CBOR string truncated.");
                var bytes = d[p..(p + (int)arg)];
                p += (int)arg;
                return major == 2 ? bytes : Encoding.UTF8.GetString(bytes);
            case 4:
                var list = new List<object?>();
                for (ulong i = 0; i < arg; i++) list.Add(Read(d, ref p, depth + 1));
                return list;
            case 5:
                var map = new Dictionary<object, object?>();
                for (ulong i = 0; i < arg; i++)
                {
                    var k = Read(d, ref p, depth + 1) ?? throw new WebAuthnException("Null CBOR map key.");
                    map[k] = Read(d, ref p, depth + 1);
                }
                return map;
            case 7:
                return info switch { 20 => false, 21 => true, 22 => null, _ => throw new WebAuthnException("Unsupported CBOR simple value.") };
            default:
                throw new WebAuthnException("Unsupported CBOR type.");
        }
    }

    private static ulong Take(byte[] d, ref int p, int n)
    {
        if (p + n > d.Length) throw new WebAuthnException("CBOR truncated.");
        ulong v = 0;
        for (var i = 0; i < n; i++) v = (v << 8) | d[p++];
        return v;
    }

    // ---- encoding (used by tests and for building COSE keys)
    public static byte[] EncodeMap(Dictionary<object, object> map)
    {
        var o = new List<byte>();
        Head(o, 5, (ulong)map.Count);
        foreach (var (k, v) in map) { Write(o, k); Write(o, v); }
        return o.ToArray();
    }

    public static byte[] Encode(object value) { var o = new List<byte>(); Write(o, value); return o.ToArray(); }

    private static void Write(List<byte> o, object v)
    {
        switch (v)
        {
            case long l when l >= 0: Head(o, 0, (ulong)l); break;
            case long l: Head(o, 1, (ulong)(-1 - l)); break;
            case int i: Write(o, (long)i); break;
            case byte[] b: Head(o, 2, (ulong)b.Length); o.AddRange(b); break;
            case string s: var u = Encoding.UTF8.GetBytes(s); Head(o, 3, (ulong)u.Length); o.AddRange(u); break;
            case Dictionary<object, object> m: o.AddRange(EncodeMap(m)); break;
            default: throw new ArgumentException($"Cannot CBOR-encode {v.GetType()}");
        }
    }

    private static void Head(List<byte> o, int major, ulong arg)
    {
        var m = (byte)(major << 5);
        if (arg < 24) o.Add((byte)(m | (byte)arg));
        else if (arg <= 0xff) { o.Add((byte)(m | 24)); o.Add((byte)arg); }
        else if (arg <= 0xffff) { o.Add((byte)(m | 25)); o.Add((byte)(arg >> 8)); o.Add((byte)arg); }
        else { o.Add((byte)(m | 26)); for (var s = 24; s >= 0; s -= 8) o.Add((byte)(arg >> s)); }
    }
}
