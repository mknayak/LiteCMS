using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;

namespace LiteCMS.Services.Auth;

public sealed class SsoProviderOptions
{
    /// <summary>Short key used in URLs, e.g. entra, okta, google.</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>OIDC issuer, e.g. https://login.microsoftonline.com/{tenant}/v2.0 or https://accounts.google.com.</summary>
    public string Issuer { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string Scopes { get; set; } = "openid email profile";
    /// <summary>Optional: only these email domains may sign in with this provider.</summary>
    public string[] AllowedDomains { get; set; } = [];
}

public sealed class AuthOptions
{
    /// <summary>Public base URL of LiteCMS.MCP: OAuth issuer, WebAuthn origin, links in emails.</summary>
    public string Issuer { get; set; } = "http://localhost:5080";
    /// <summary>Extra WebAuthn origins (e.g. a second host name). The issuer's origin is always allowed.</summary>
    public string[] ExtraOrigins { get; set; } = [];
    public string ProductName { get; set; } = "LiteCMS";
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>Sessions and refresh tokens end 24 hours after login: users sign in once a day.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan StepUpWindow { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan EmailCodeLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan InviteLifetime { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan AuthorizationCodeLifetime { get; set; } = TimeSpan.FromMinutes(2);
    public int MaxFailedAttempts { get; set; } = 5;
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);
    public List<SsoProviderOptions> Sso { get; set; } = [];

    public string RpId => new Uri(Issuer).Host;
    public IReadOnlyCollection<string> Origins =>
        new[] { new Uri(Issuer).GetLeftPart(UriPartial.Authority) }.Concat(ExtraOrigins.Select(o => o.TrimEnd('/'))).Distinct().ToList();
    public string Url(string path) => Issuer.TrimEnd('/') + path;
}

/// <summary>Sends sign-in codes, invites and security notices.</summary>
public interface IEmailSender
{
    Task SendAsync(string to, string subject, string text, CancellationToken ct = default);
}

/// <summary>Encrypts secrets at rest (TOTP secrets). Hosts back it with ASP.NET Core Data Protection.</summary>
public interface ISecretProtector
{
    string Protect(byte[] secret);
    byte[] Unprotect(string protectedSecret);
}

/// <summary>No encryption (base64 with a marker). Tests and tools only; hosts register Data Protection.</summary>
public sealed class PlainSecretProtector : ISecretProtector
{
    public string Protect(byte[] secret) => "plain:" + Convert.ToBase64String(secret);
    public byte[] Unprotect(string protectedSecret) => Convert.FromBase64String(protectedSecret.StartsWith("plain:") ? protectedSecret[6..] : protectedSecret);
}

/// <summary>HTTP calls to SSO providers (discovery, JWKS, token endpoint). Replaceable in tests.</summary>
public interface IOidcBackchannel
{
    Task<JsonObject> GetJsonAsync(string url, CancellationToken ct = default);
    Task<JsonObject> PostFormAsync(string url, IReadOnlyDictionary<string, string> form, CancellationToken ct = default);
}

public sealed class HttpOidcBackchannel(HttpClient http) : IOidcBackchannel
{
    public async Task<JsonObject> GetJsonAsync(string url, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<JsonObject>(url, ct) ?? throw new InvalidOperationException($"Empty response from {url}");

    public async Task<JsonObject> PostFormAsync(string url, IReadOnlyDictionary<string, string> form, CancellationToken ct = default)
    {
        using var res = await http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        var body = await res.Content.ReadFromJsonAsync<JsonObject>(ct) ?? new JsonObject();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Token endpoint returned {(int)res.StatusCode}: {body["error_description"] ?? body["error"]}");
        return body;
    }
}

/// <summary>Everything the sign-in use cases need.</summary>
public sealed class AuthContext(IStore store, IClock clock, AuthOptions options, IEmailSender email, ISecretProtector protector, IOidcBackchannel backchannel)
{
    public IStore Store { get; } = store;
    public IClock Clock { get; } = clock;
    public AuthOptions Options { get; } = options;
    public IEmailSender Email { get; } = email;
    public ISecretProtector Protector { get; } = protector;
    public IOidcBackchannel Backchannel { get; } = backchannel;
}

/// <summary>A signed-in browser: the cookie value (shown once) and the session.</summary>
public sealed record SessionResult(string CookieValue, AuthSession Session, User User, string? Notice = null);

public static class AuthErrors
{
    public static CmsException SignInFailed(string? fix = null) =>
        new(ErrorCode.Unauthenticated, "That didn't work.", fix ?? "Check the code and try again, or start over.");
}

internal static class Sessions
{
    public static async Task<SessionResult> CreateAsync(AuthContext ctx, IStoreSession s, User user, string method, string? userAgent, bool stepUp, CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var secret = Secrets.Token();
        var session = new AuthSession
        {
            UserId = user.Id, SecretHash = Secrets.Hash(secret), Method = method, CreatedAt = now, ExpiresAt = now + ctx.Options.SessionLifetime,
            StepUpAt = stepUp ? now : null, UserAgent = userAgent?.Length > 200 ? userAgent[..200] : userAgent,
        };
        await s.Auth.AddSessionAsync(session, ct);
        user.FailedAttempts = 0;
        user.LockedUntil = null;
        user.EmailVerifiedAt ??= now;
        await s.Identity.UpdateUserAsync(user, ct);
        await s.Audit.AddAsync(new AuditEntry { At = now, UserId = user.Id, Agent = "browser", Action = "sign_in", Summary = $"Signed in with {method}." }, ct);
        return new SessionResult(secret, session, user);
    }

    /// <summary>Counts a failed attempt; locks sign-in after too many.</summary>
    public static async Task FailAsync(AuthContext ctx, IStoreSession s, User user, CancellationToken ct)
    {
        user.FailedAttempts++;
        if (user.FailedAttempts >= ctx.Options.MaxFailedAttempts)
        {
            user.LockedUntil = ctx.Clock.UtcNow + ctx.Options.LockoutDuration;
            user.FailedAttempts = 0;
            await s.Audit.AddAsync(new AuditEntry { At = ctx.Clock.UtcNow, UserId = user.Id, Agent = "browser", Action = "sign_in_locked", Outcome = "locked", Flagged = true,
                Summary = $"Sign-in locked for {ctx.Options.LockoutDuration.TotalMinutes:0} minutes after repeated failures." }, ct);
        }
        await s.Identity.UpdateUserAsync(user, ct);
    }

    public static void EnsureNotLocked(AuthContext ctx, User user)
    {
        if (user.LockedUntil is { } until && until > ctx.Clock.UtcNow)
            throw new CmsException(ErrorCode.Unauthenticated, "Too many attempts.", $"Sign-in is paused until {until:HH:mm} UTC.");
    }
}
