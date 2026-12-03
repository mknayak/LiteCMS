using System.Net.Mail;
using System.Security.Cryptography;
using LiteCMS.Core;
using LiteCMS.Repository;
using LiteCMS.Services;
using LiteCMS.Services.Auth;

namespace LiteCMS.MCP.Auth;

/// <summary>Registers the sign-on services: OAuth server, passkeys/TOTP/email sign-in, SSO, email and secret protection.</summary>
public static class AuthHosting
{
    public static IServiceCollection AddLiteCmsAuth(this IServiceCollection services, IConfiguration config)
    {
        var section = config.GetSection("LiteCMS:Auth");
        var options = new AuthOptions
        {
            Issuer = section["Issuer"] ?? config["LiteCMS:AuthoringBaseUrl"] ?? "http://localhost:5080",
            ProductName = section["ProductName"] ?? "LiteCMS",
            ExtraOrigins = section.GetSection("ExtraOrigins").Get<string[]>() ?? [],
        };
        if (TimeSpan.TryParse(section["SessionLifetime"], out var sl)) options.SessionLifetime = sl;
        if (TimeSpan.TryParse(section["AccessTokenLifetime"], out var al)) options.AccessTokenLifetime = al;
        foreach (var p in section.GetSection("Sso").GetChildren())
            options.Sso.Add(new SsoProviderOptions
            {
                Key = p["Key"] ?? throw new InvalidOperationException("Each LiteCMS:Auth:Sso entry needs a Key."),
                Name = p["Name"] ?? p["Key"]!, Issuer = p["Issuer"] ?? "", ClientId = p["ClientId"] ?? "", ClientSecret = p["ClientSecret"] ?? "",
                Scopes = p["Scopes"] ?? "openid email profile", AllowedDomains = p.GetSection("AllowedDomains").Get<string[]>() ?? [],
            });
        services.AddSingleton(options);

        // ISecretProtector (Data Protection) is registered by AddLiteCms, shared with the Worker.

        var smtp = config.GetSection("LiteCMS:Smtp");
        if (!string.IsNullOrEmpty(smtp["Host"])) services.AddSingleton<IEmailSender>(sp => new SmtpEmailSender(smtp));
        else services.AddSingleton<IEmailSender, LogEmailSender>();

        services.AddHttpClient<IOidcBackchannel, HttpOidcBackchannel>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<AuthContext>(sp => new AuthContext(sp.GetRequiredService<IStore>(), sp.GetRequiredService<IClock>(), options,
            sp.GetRequiredService<IEmailSender>(), sp.GetRequiredService<ISecretProtector>(), sp.GetRequiredService<IOidcBackchannel>()));
        services.AddSingleton<SignIn>();
        services.AddSingleton<Enrolment>();
        services.AddSingleton<OAuthServer>();
        services.AddSingleton<SsoSignIn>();
        return services;
    }

    /// <summary>Wires invites from manage_users to the enrolment emails.</summary>
    public static void UseLiteCmsAuth(this WebApplication app) =>
        app.Services.GetRequiredService<CmsContext>().Invites = app.Services.GetRequiredService<Enrolment>();
}

/// <summary>Development: no SMTP configured, so sign-in emails are written to the console log.</summary>
public sealed class LogEmailSender(ILogger<LogEmailSender> log) : IEmailSender
{
    public Task SendAsync(string to, string subject, string text, CancellationToken ct = default)
    {
        log.LogWarning("EMAIL (no SMTP configured) to {To}: {Subject}\n{Text}", to, subject, text);
        return Task.CompletedTask;
    }
}

public sealed class SmtpEmailSender(IConfigurationSection smtp) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string text, CancellationToken ct = default)
    {
        using var client = new SmtpClient(smtp["Host"], int.TryParse(smtp["Port"], out var port) ? port : 587)
        {
            EnableSsl = !string.Equals(smtp["UseTls"], "false", StringComparison.OrdinalIgnoreCase),
        };
        if (!string.IsNullOrEmpty(smtp["Username"])) client.Credentials = new System.Net.NetworkCredential(smtp["Username"], smtp["Password"]);
        using var msg = new MailMessage(smtp["From"] ?? "litecms@localhost", to, subject, text);
        await client.SendMailAsync(msg, ct);
    }
}

/// <summary>Double-submit CSRF token: a random cookie that forms and fetch calls must echo.</summary>
public static class Csrf
{
    public const string Cookie = "lc_csrf";
    public const string Header = "X-LiteCMS-CSRF";

    public static string Ensure(HttpContext http)
    {
        if (http.Request.Cookies.TryGetValue(Cookie, out var t) && t.Length >= 32) return t;
        t = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        http.Response.Cookies.Append(Cookie, t, new CookieOptions { HttpOnly = false, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/" });
        return t;
    }

    public static bool Valid(HttpContext http, string? supplied) =>
        http.Request.Cookies.TryGetValue(Cookie, out var t) && !string.IsNullOrEmpty(supplied) &&
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(t), System.Text.Encoding.ASCII.GetBytes(supplied));
}
