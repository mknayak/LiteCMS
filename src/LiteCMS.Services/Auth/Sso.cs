using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;

namespace LiteCMS.Services.Auth;

/// <summary>
/// Single sign-on through the organisation's identity provider (Entra ID, Okta, Google): OpenID Connect authorization
/// code flow with PKCE, state and nonce; ID token validated against the provider's JWKS. SSO only signs in people
/// an Admin has already invited (matched by verified email); it never creates accounts on its own.
/// The provider enforces its own MFA, so an SSO sign-in counts as a fresh step-up.
/// </summary>
public sealed class SsoSignIn(AuthContext ctx)
{
    private readonly Dictionary<string, JsonObject> _discovery = new();

    public IReadOnlyList<(string Key, string Name)> Providers => ctx.Options.Sso.Select(p => (p.Key, p.Name)).ToList();

    public async Task<string> StartAsync(string providerKey, string returnTo, CancellationToken ct = default)
    {
        var p = Provider(providerKey);
        var meta = await DiscoveryAsync(p, ct);
        var state = Secrets.Token();
        var nonce = Secrets.Token();
        var verifier = Secrets.Token(48);
        var challenge = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            await s.Auth.AddChallengeAsync(new LoginChallenge
            {
                Kind = ChallengeKind.Oidc, SecretHash = Secrets.Hash(state), CreatedAt = ctx.Clock.UtcNow, ExpiresAt = ctx.Clock.UtcNow.AddMinutes(10),
                Data = new JsonObject { ["provider"] = p.Key, ["nonce"] = nonce, ["verifier"] = verifier, ["return"] = returnTo }.ToJsonString(),
            }, ct);
            await s.CommitAsync(ct);
        }
        var q = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = p.ClientId, ["redirect_uri"] = RedirectUri(p), ["scope"] = p.Scopes,
            ["state"] = state, ["nonce"] = nonce, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        };
        return meta["authorization_endpoint"]!.ToString() + "?" + string.Join("&", q.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <returns>The new session and where to send the browser next.</returns>
    public async Task<(SessionResult Session, string ReturnTo)> CallbackAsync(string providerKey, string? state, string? code, string? error, string? userAgent, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(error)) throw new CmsException(ErrorCode.Unauthenticated, $"Single sign-on was not completed ({error}).", "Try again or use a passkey.");
        var p = Provider(providerKey);
        LiteCMS.Core.LoginChallenge c;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            c = await s.Auth.GetChallengeBySecretAsync(ChallengeKind.Oidc, Secrets.Hash(state ?? ""), ct)
                ?? throw AuthErrors.SignInFailed("The sign-in request expired. Start again.");
            if (c.ConsumedAt is not null || c.ExpiresAt < ctx.Clock.UtcNow) throw AuthErrors.SignInFailed("The sign-in request expired. Start again.");
            c.ConsumedAt = ctx.Clock.UtcNow;
            await s.Auth.UpdateChallengeAsync(c, ct);
            await s.CommitAsync(ct);
        }
        var data = Json.ParseObject(c.Data);
        if (data["provider"]?.ToString() != p.Key) throw AuthErrors.SignInFailed();

        var meta = await DiscoveryAsync(p, ct);
        var tokens = await ctx.Backchannel.PostFormAsync(meta["token_endpoint"]!.ToString(), new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code ?? "", ["redirect_uri"] = RedirectUri(p), ["client_id"] = p.ClientId,
            ["client_secret"] = p.ClientSecret, ["code_verifier"] = data["verifier"]!.ToString(),
        }, ct);
        var jwks = await ctx.Backchannel.GetJsonAsync(meta["jwks_uri"]!.ToString(), ct);
        JsonObject claims;
        try
        {
            claims = Jwt.ValidateIdToken(tokens["id_token"]?.ToString() ?? "", jwks, meta["issuer"]!.ToString(), p.ClientId, data["nonce"]!.ToString(), ctx.Clock.UtcNow);
        }
        catch (TokenValidationException ex) { throw AuthErrors.SignInFailed(ex.Message); }

        var subject = claims["sub"]?.ToString() ?? throw AuthErrors.SignInFailed("The provider sent no subject.");
        var email = (claims["email"] ?? claims["preferred_username"] ?? claims["upn"])?.ToString();
        var verified = claims["email_verified"] is not JsonValue ev || ev.GetValueKind() != System.Text.Json.JsonValueKind.False;

        await using var s2 = await ctx.Store.OpenAsync(ct);
        var link = await s2.Auth.GetExternalLoginAsync(p.Key, subject, ct);
        User? user = link is null ? null : await s2.Identity.GetUserAsync(link.UserId, ct);
        if (user is null)
        {
            if (email is null || !verified) throw AuthErrors.SignInFailed("Your identity provider didn't share a verified email address.");
            if (p.AllowedDomains.Length > 0 && !p.AllowedDomains.Any(d => email.EndsWith("@" + d, StringComparison.OrdinalIgnoreCase)))
                throw new CmsException(ErrorCode.Forbidden, $"{email} can't use {p.Name} here.", "Use your work account.");
            user = await s2.Identity.GetUserByEmailAsync(email, ct)
                   ?? throw new CmsException(ErrorCode.Forbidden, $"There's no {ctx.Options.ProductName} account for {email}.", "Ask an Admin to invite you.");
            await s2.Auth.AddExternalLoginAsync(new ExternalLogin(p.Key, subject, user.Id, email, ctx.Clock.UtcNow), ct);
        }
        if (!user.Active) throw new CmsException(ErrorCode.Unauthenticated, "This account is deactivated.");
        var session = await Sessions.CreateAsync(ctx, s2, user, $"sso:{p.Key}", userAgent, stepUp: true, ct);
        await s2.CommitAsync(ct);
        return (session, data["return"]?.ToString() ?? "/account");
    }

    private SsoProviderOptions Provider(string key) =>
        ctx.Options.Sso.FirstOrDefault(p => p.Key == key) ?? throw CmsException.NotFound("SSO provider", key);

    private string RedirectUri(SsoProviderOptions p) => ctx.Options.Url($"/login/sso/{p.Key}/callback");

    private async Task<JsonObject> DiscoveryAsync(SsoProviderOptions p, CancellationToken ct)
    {
        if (_discovery.TryGetValue(p.Key, out var cached)) return cached;
        var doc = await ctx.Backchannel.GetJsonAsync(p.Issuer.TrimEnd('/') + "/.well-known/openid-configuration", ct);
        if (doc["issuer"]?.ToString()?.TrimEnd('/') != p.Issuer.TrimEnd('/')) throw new InvalidOperationException($"Discovery issuer mismatch for {p.Key}.");
        return _discovery[p.Key] = doc;
    }
}
