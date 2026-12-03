using System.Text.Json.Serialization;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;

namespace LiteCMS.Services.Auth;

/// <summary>RFC 6749-style error, returned as JSON (or as a redirect for authorize errors with a valid redirect_uri).</summary>
public sealed class OAuthException(string error, string description, int status = 400) : Exception(description)
{
    public string Error { get; } = error;
    public int Status { get; } = status;
}

public sealed record TokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("scope")] string Scope);

public sealed record AuthorizeRequest(string ClientId, string RedirectUri, string ResponseType, string CodeChallenge, string CodeChallengeMethod,
    string? Scope, string? State, string? Resource);

public sealed record ValidatedToken(User User, AuthSession Session, OAuthToken Token);

/// <summary>
/// OAuth 2.1 authorization server for MCP clients and Studio: authorization code + PKCE (S256 only), public clients,
/// dynamic client registration (RFC 7591), refresh rotation with reuse detection, revocation (RFC 7009).
/// Access tokens are opaque and checked against the database on every request, so a disabled user, revoked session
/// or role change takes effect immediately. Access 30 minutes; refresh tokens end with the session, 24 hours after login.
/// </summary>
public sealed class OAuthServer(AuthContext ctx)
{
    public const string Scope = "litecms";

    public async Task<OAuthClient> RegisterClientAsync(string? name, IReadOnlyList<string>? redirectUris, CancellationToken ct = default)
    {
        if (redirectUris is null || redirectUris.Count == 0) throw new OAuthException("invalid_redirect_uri", "redirect_uris is required.");
        foreach (var u in redirectUris) ValidateRedirectUri(u);
        var client = new OAuthClient
        {
            Name = string.IsNullOrWhiteSpace(name) ? "MCP client" : name.Trim()[..Math.Min(name.Trim().Length, 80)],
            RedirectUris = redirectUris.Distinct().ToArray(), CreatedAt = ctx.Clock.UtcNow,
        };
        await using var s = await ctx.Store.OpenAsync(ct);
        await s.Auth.AddClientAsync(client, ct);
        await s.CommitAsync(ct);
        return client;
    }

    /// <summary>Loopback (any port) or https only; custom schemes and plain http hosts are refused.</summary>
    public static void ValidateRedirectUri(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || !string.IsNullOrEmpty(u.Fragment))
            throw new OAuthException("invalid_redirect_uri", $"'{uri}' is not an absolute URI without a fragment.");
        var loopback = u.Scheme == "http" && (u.Host is "localhost" or "127.0.0.1" or "[::1]");
        if (u.Scheme != "https" && !loopback)
            throw new OAuthException("invalid_redirect_uri", $"'{uri}' must use https, or http on localhost/127.0.0.1.");
    }

    /// <summary>Checks an authorize request. Throws before any redirect when the client or redirect URI is wrong.</summary>
    public async Task<OAuthClient> ValidateAuthorizeAsync(AuthorizeRequest r, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var client = await s.Auth.GetClientAsync(r.ClientId ?? "", ct) ?? throw new OAuthException("invalid_client", "Unknown client_id.");
        if (!RedirectMatches(client, r.RedirectUri)) throw new OAuthException("invalid_request", "redirect_uri is not registered for this client.");
        if (r.ResponseType != "code") throw new OAuthException("unsupported_response_type", "Only response_type=code is supported.");
        if (string.IsNullOrEmpty(r.CodeChallenge) || r.CodeChallengeMethod != "S256")
            throw new OAuthException("invalid_request", "PKCE with code_challenge_method=S256 is required.");
        return client;
    }

    /// <summary>After the user signed in and allowed access: a one-time code bound to the client, redirect URI and PKCE challenge.</summary>
    public async Task<string> IssueCodeAsync(AuthSession session, OAuthClient client, AuthorizeRequest r, CancellationToken ct = default)
    {
        var code = Secrets.Token();
        await using var s = await ctx.Store.OpenAsync(ct);
        await s.Auth.AddCodeAsync(new OAuthCode
        {
            CodeHash = Secrets.Hash(code), ClientId = client.Id, UserId = session.UserId, SessionId = session.Id, RedirectUri = r.RedirectUri,
            CodeChallenge = r.CodeChallenge, Scope = Scope, Resource = r.Resource, ExpiresAt = ctx.Clock.UtcNow + ctx.Options.AuthorizationCodeLifetime,
        }, ct);
        client.LastUsedAt = ctx.Clock.UtcNow;
        await s.Auth.UpdateClientAsync(client, ct);
        await s.Audit.AddAsync(new AuditEntry { At = ctx.Clock.UtcNow, UserId = session.UserId, Agent = client.Name, Action = "oauth_authorize", Summary = $"Allowed {client.Name} to act on your behalf." }, ct);
        await s.CommitAsync(ct);
        return code;
    }

    public async Task<TokenResponse> ExchangeCodeAsync(string? clientId, string? code, string? redirectUri, string? verifier, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var now = ctx.Clock.UtcNow;
        var stored = await s.Auth.GetCodeAsync(Secrets.Hash(code ?? ""), ct) ?? throw new OAuthException("invalid_grant", "Unknown authorization code.");
        if (stored.UsedAt is not null)
        {
            // A code used twice means it leaked: revoke everything issued from that sign-in.
            await s.Auth.RevokeSessionTokensAsync(stored.SessionId, now, ct);
            await s.CommitAsync(ct);
            throw new OAuthException("invalid_grant", "Authorization code was already used.");
        }
        if (stored.ExpiresAt < now) throw new OAuthException("invalid_grant", "Authorization code expired.");
        if (stored.ClientId != clientId) throw new OAuthException("invalid_grant", "Code was issued to another client.");
        if (stored.RedirectUri != redirectUri) throw new OAuthException("invalid_grant", "redirect_uri does not match.");
        if (string.IsNullOrEmpty(verifier) || !Secrets.PkceMatches(verifier, stored.CodeChallenge)) throw new OAuthException("invalid_grant", "PKCE verification failed.");
        stored.UsedAt = now;
        await s.Auth.UpdateCodeAsync(stored, ct);
        var session = await LiveSessionAsync(s, stored.SessionId, ct);
        var result = await IssuePairAsync(s, session, stored.ClientId, ct);
        await s.CommitAsync(ct);
        return result;
    }

    public async Task<TokenResponse> RefreshAsync(string? clientId, string? refreshToken, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var now = ctx.Clock.UtcNow;
        var token = await s.Auth.GetTokenByHashAsync(Secrets.Hash(refreshToken ?? ""), ct);
        if (token is null || token.Kind != TokenKind.Refresh) throw new OAuthException("invalid_grant", "Unknown refresh token.");
        if (token.ClientId != clientId) throw new OAuthException("invalid_grant", "Token was issued to another client.");
        if (token.RevokedAt is not null)
        {
            if (token.ReplacedBy is not null)
            {
                // Rotation reuse: someone replayed an old refresh token. End the whole sign-in.
                await s.Auth.RevokeSessionTokensAsync(token.SessionId, now, ct);
                var session = await s.Auth.GetSessionAsync(token.SessionId, ct);
                if (session is not null) { session.RevokedAt = now; await s.Auth.UpdateSessionAsync(session, ct); }
                await s.Audit.AddAsync(new AuditEntry { At = now, UserId = token.UserId, Action = "oauth_refresh_reuse", Flagged = true, Outcome = "revoked",
                    Summary = "A used refresh token was presented again; the session was ended." }, ct);
                await s.CommitAsync(ct);
            }
            throw new OAuthException("invalid_grant", "Refresh token is no longer valid. Sign in again.");
        }
        if (token.ExpiresAt < now) throw new OAuthException("invalid_grant", "Refresh token expired. Sign in again (once a day).");
        var live = await LiveSessionAsync(s, token.SessionId, ct);
        var result = await IssuePairAsync(s, live, token.ClientId, ct, replacing: token);
        await s.CommitAsync(ct);
        return result;
    }

    public async Task RevokeAsync(string? token, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var t = await s.Auth.GetTokenByHashAsync(Secrets.Hash(token ?? ""), ct);
        if (t is null || t.RevokedAt is not null) return; // RFC 7009: always 200
        if (t.Kind == TokenKind.Refresh) await s.Auth.RevokeSessionTokensAsync(t.SessionId, ctx.Clock.UtcNow, ct);
        else { t.RevokedAt = ctx.Clock.UtcNow; await s.Auth.UpdateTokenAsync(t, ct); }
        await s.CommitAsync(ct);
    }

    /// <summary>Checks an access token: not revoked or expired, session live, user active.</summary>
    public async Task<ValidatedToken?> ValidateAccessTokenAsync(string token, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var now = ctx.Clock.UtcNow;
        var t = await s.Auth.GetTokenByHashAsync(Secrets.Hash(token), ct);
        if (t is null || t.Kind != TokenKind.Access || t.RevokedAt is not null || t.ExpiresAt < now) return null;
        var session = await s.Auth.GetSessionAsync(t.SessionId, ct);
        if (session is null || session.RevokedAt is not null || session.ExpiresAt < now) return null;
        var user = await s.Identity.GetUserAsync(t.UserId, ct);
        return user is { Active: true } ? new ValidatedToken(user, session, t) : null;
    }

    private async Task<AuthSession> LiveSessionAsync(IStoreSession s, string sessionId, CancellationToken ct)
    {
        var session = await s.Auth.GetSessionAsync(sessionId, ct);
        if (session is null || session.RevokedAt is not null || session.ExpiresAt < ctx.Clock.UtcNow)
            throw new OAuthException("invalid_grant", "The sign-in behind this grant has ended. Sign in again.");
        var user = await s.Identity.GetUserAsync(session.UserId, ct);
        if (user is not { Active: true }) throw new OAuthException("invalid_grant", "This account is deactivated.");
        return session;
    }

    private async Task<TokenResponse> IssuePairAsync(IStoreSession s, AuthSession session, string clientId, CancellationToken ct, OAuthToken? replacing = null)
    {
        var now = ctx.Clock.UtcNow;
        var access = Secrets.Token();
        var refresh = Secrets.Token();
        var accessExp = now + ctx.Options.AccessTokenLifetime;
        if (accessExp > session.ExpiresAt) accessExp = session.ExpiresAt;
        await s.Auth.AddTokenAsync(new OAuthToken { Kind = TokenKind.Access, TokenHash = Secrets.Hash(access), ClientId = clientId, UserId = session.UserId,
            SessionId = session.Id, Scope = Scope, CreatedAt = now, ExpiresAt = accessExp }, ct);
        var refreshToken = new OAuthToken { Kind = TokenKind.Refresh, TokenHash = Secrets.Hash(refresh), ClientId = clientId, UserId = session.UserId,
            SessionId = session.Id, Scope = Scope, CreatedAt = now, ExpiresAt = session.ExpiresAt };
        await s.Auth.AddTokenAsync(refreshToken, ct);
        if (replacing is not null)
        {
            replacing.RevokedAt = now;
            replacing.ReplacedBy = refreshToken.Id;
            await s.Auth.UpdateTokenAsync(replacing, ct);
        }
        return new TokenResponse(access, "Bearer", (int)(accessExp - now).TotalSeconds, refresh, Scope);
    }

    private static bool RedirectMatches(OAuthClient client, string redirect)
    {
        if (client.RedirectUris.Contains(redirect)) return true;
        // RFC 8252: loopback redirects may use any port.
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var r) || r.Scheme != "http" || r.Host is not ("localhost" or "127.0.0.1" or "[::1]")) return false;
        return client.RedirectUris.Any(u => Uri.TryCreate(u, UriKind.Absolute, out var x) && x.Scheme == "http" && x.Host == r.Host && x.AbsolutePath == r.AbsolutePath);
    }
}
