using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiteCMS.Identity;

public sealed class TokenValidationException(string message) : Exception(message);

/// <summary>
/// Validates OpenID Connect ID tokens from an SSO provider (Entra ID, Okta, Google): RS256 or ES256 against the
/// provider's JWKS, then iss, aud, exp/nbf (2-minute skew) and nonce.
/// </summary>
public static class Jwt
{
    public static JsonObject ValidateIdToken(string jwt, JsonObject jwks, string issuer, string audience, string? nonce, DateTimeOffset now)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) throw new TokenValidationException("ID token is not a compact JWT.");
        var header = JsonNode.Parse(Base64Url.Decode(parts[0]))!.AsObject();
        var payload = JsonNode.Parse(Base64Url.Decode(parts[1]))!.AsObject();
        var alg = header["alg"]?.ToString();
        var kid = header["kid"]?.ToString();
        var keys = (jwks["keys"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(k => kid is null || k["kid"]?.ToString() == kid).ToList();
        if (keys.Count == 0) throw new TokenValidationException($"No signing key '{kid}' in the provider's JWKS.");
        var signed = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var sig = Base64Url.Decode(parts[2]);
        var ok = alg switch
        {
            "RS256" => keys.Where(k => k["kty"]?.ToString() == "RSA").Any(k => VerifyRsa(k, signed, sig)),
            "ES256" => keys.Where(k => k["kty"]?.ToString() == "EC").Any(k => VerifyEc(k, signed, sig)),
            _ => throw new TokenValidationException($"Unsupported ID token algorithm '{alg}'."),
        };
        if (!ok) throw new TokenValidationException("ID token signature is not valid.");

        if (payload["iss"]?.ToString() != issuer) throw new TokenValidationException("ID token issuer does not match.");
        var aud = payload["aud"];
        var audOk = aud is JsonArray arr ? arr.Any(a => a?.ToString() == audience) : aud?.ToString() == audience;
        if (!audOk) throw new TokenValidationException("ID token audience does not match.");
        var skew = TimeSpan.FromMinutes(2);
        if (payload["exp"] is not JsonValue exp || DateTimeOffset.FromUnixTimeSeconds(exp.GetValue<long>()) < now - skew)
            throw new TokenValidationException("ID token has expired.");
        if (payload["nbf"] is JsonValue nbf && DateTimeOffset.FromUnixTimeSeconds(nbf.GetValue<long>()) > now + skew)
            throw new TokenValidationException("ID token is not valid yet.");
        if (nonce is not null && payload["nonce"]?.ToString() != nonce) throw new TokenValidationException("ID token nonce does not match.");
        return payload;
    }

    private static bool VerifyRsa(JsonObject k, byte[] data, byte[] sig)
    {
        using var rsa = RSA.Create(new RSAParameters { Modulus = Base64Url.Decode(k["n"]!.ToString()), Exponent = Base64Url.Decode(k["e"]!.ToString()) });
        return rsa.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool VerifyEc(JsonObject k, byte[] data, byte[] sig)
    {
        if (k["crv"]?.ToString() != "P-256") return false;
        using var ec = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Base64Url.Decode(k["x"]!.ToString()), Y = Base64Url.Decode(k["y"]!.ToString()) },
        });
        return ec.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>Builds an RS256 JWT (used by tests to play an identity provider).</summary>
    public static string SignRs256(JsonObject payload, RSA key, string kid)
    {
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = kid };
        var h = Base64Url.Encode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        var p = Base64Url.Encode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var sig = key.SignData(Encoding.ASCII.GetBytes($"{h}.{p}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{h}.{p}.{Base64Url.Encode(sig)}";
    }

    public static JsonObject JwkOf(RSA key, string kid)
    {
        var p = key.ExportParameters(false);
        return new JsonObject { ["kty"] = "RSA", ["kid"] = kid, ["use"] = "sig", ["alg"] = "RS256", ["n"] = Base64Url.Encode(p.Modulus), ["e"] = Base64Url.Encode(p.Exponent) };
    }
}
