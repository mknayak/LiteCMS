using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Services;
using LiteCMS.Services.Admin;
using LiteCMS.Services.Auth;
using LiteCMS.Tests.Support;
using Xunit;

namespace LiteCMS.Tests;

public sealed class OtpPrimitiveTests
{
    // RFC 6238 Appendix B, SHA-1 secret "12345678901234567890"; 6-digit codes are the last 6 digits of the 8-digit vectors.
    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void Totp_matches_rfc6238_vectors(long unix, string expected)
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(expected, Totp.Code(secret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unix))));
    }

    [Fact]
    public void Totp_accepts_one_step_of_drift_and_blocks_replay()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var prev = Totp.Code(secret, Totp.StepAt(now) - 1);
        var step = Totp.Verify(secret, prev, now, null);
        Assert.Equal(Totp.StepAt(now) - 1, step);
        Assert.Null(Totp.Verify(secret, prev, now, step));                                    // same code again
        Assert.Null(Totp.Verify(secret, Totp.Code(secret, Totp.StepAt(now) - 2), now, null)); // too old
        Assert.Equal("JBSWY3DPEHPK3PXP", Base32.Encode(Base32.Decode("JBSWY3DPEHPK3PXP")));
    }

    [Fact]
    public void Pkce_s256_matches_rfc7636_example()
    {
        Assert.True(Secrets.PkceMatches("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk", "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"));
        Assert.False(Secrets.PkceMatches("wrong", "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"));
    }

    [Fact]
    public void Recovery_codes_are_ten_distinct_and_normalise()
    {
        var codes = Secrets.RecoveryCodes();
        Assert.Equal(10, codes.Distinct().Count());
        Assert.Equal(codes[0], Secrets.NormalizeRecoveryCode(codes[0].Replace("-", "").ToLowerInvariant()));
    }

    [Fact]
    public void Qr_code_svg_is_produced_for_an_otpauth_uri()
    {
        var qr = QrCode.Encode(Totp.Uri(Totp.NewSecret(), "LiteCMS", "a@b.c"));
        Assert.StartsWith("<svg", qr.ToSvg());
    }
}

/// <summary>Sign-on end to end over the in-memory store: invite → enrol → sign in → OAuth → step-up → revocation.</summary>
public sealed class SignOnTests
{
    private sealed class Mailbox : IEmailSender
    {
        public List<(string To, string Subject, string Text)> Sent { get; } = [];
        public Task SendAsync(string to, string subject, string text, CancellationToken ct = default) { Sent.Add((to, subject, text)); return Task.CompletedTask; }
        public string LastTo(string to) => Sent.Last(m => m.To == to).Text;
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(byte[] secret) => "p:" + Convert.ToBase64String(secret);
        public byte[] Unprotect(string s) => Convert.FromBase64String(s[2..]);
    }

    private sealed class FakeIdp : IOidcBackchannel
    {
        public RSA Key { get; } = RSA.Create(2048);
        public string Issuer => "https://idp.test";
        public JsonObject? NextClaims { get; set; }
        public Task<JsonObject> GetJsonAsync(string url, CancellationToken ct = default) => Task.FromResult(url switch
        {
            "https://idp.test/.well-known/openid-configuration" => new JsonObject
            {
                ["issuer"] = Issuer, ["authorization_endpoint"] = Issuer + "/authorize", ["token_endpoint"] = Issuer + "/token", ["jwks_uri"] = Issuer + "/jwks",
            },
            "https://idp.test/jwks" => new JsonObject { ["keys"] = new JsonArray(Jwt.JwkOf(Key, "k1")) },
            _ => throw new InvalidOperationException(url),
        });
        public Task<JsonObject> PostFormAsync(string url, IReadOnlyDictionary<string, string> form, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject { ["id_token"] = Jwt.SignRs256(NextClaims!, Key, "k1") });
    }

    private sealed class Rig
    {
        public required TestCms Cms { get; init; }
        public required AuthContext Auth { get; init; }
        public required SignIn SignIn { get; init; }
        public required Enrolment Enrolment { get; init; }
        public required OAuthServer OAuth { get; init; }
        public required Mailbox Mail { get; init; }
        public required FakeIdp Idp { get; init; }
        public string LastClientId { get; private set; } = "";
        public Authenticator Authenticator => new(Cms.Store, Cms.Clock, Cms.Ctx.Options, OAuth);

        public static async Task<Rig> CreateAsync()
        {
            var cms = await TestCms.CreateAsync();
            var mail = new Mailbox();
            var idp = new FakeIdp();
            var opts = new AuthOptions { Issuer = "https://cms.test" };
            opts.Sso.Add(new SsoProviderOptions { Key = "corp", Name = "Corp SSO", Issuer = idp.Issuer, ClientId = "litecms", ClientSecret = "s", AllowedDomains = ["demo.local"] });
            var auth = new AuthContext(cms.Store, cms.Clock, opts, mail, new PlainProtector(), idp);
            var signIn = new SignIn(auth);
            var enrol = new Enrolment(auth, signIn);
            cms.Ctx.Invites = enrol;
            return new Rig { Cms = cms, Auth = auth, SignIn = signIn, Enrolment = enrol, OAuth = new OAuthServer(auth), Mail = mail, Idp = idp };
        }

        public async Task<string> UserIdAsync(string email)
        {
            await using var s = await Cms.Store.OpenAsync();
            return (await s.Identity.GetUserByEmailAsync(email))!.Id;
        }

        public string InviteToken(string email) => Between(Mail.LastTo(email), "/enrol?token=", "\n");
        public string EmailCode(string email) => Between(Mail.Sent.Last(m => m.To == email).Subject + "\n", "code: ", "\n");

        /// <summary>Invites (if needed) and enrols with an authenticator app. Returns the TOTP secret and a signed-in cookie.</summary>
        public async Task<(byte[] Secret, string Cookie, IReadOnlyList<string> Recovery)> EnrolTotpAsync(string email)
        {
            await Enrolment.SendInviteAsync(await UserIdAsync(email), "test");
            var token = InviteToken(email);
            var setup = await Enrolment.BeginTotpAsync(Enrolment.Subject.Invite(token));
            Assert.Contains("<svg", setup.QrSvg);
            var secret = Base32.Decode(setup.Secret);
            await Enrolment.ConfirmTotpAsync(Enrolment.Subject.Invite(token), Totp.Code(secret, Totp.StepAt(Cms.Clock.UtcNow)));
            var done = await Enrolment.CompleteInviteAsync(token, "test");
            Cms.Clock.Advance(TimeSpan.FromSeconds(31)); // next TOTP step for later checks
            return (secret, done.Session.CookieValue, done.RecoveryCodes);
        }

        public async Task<TokenResponse> OAuthTokensAsync(SessionResult session)
        {
            var client = await OAuth.RegisterClientAsync("VS Code", ["http://127.0.0.1:33418/callback"]);
            LastClientId = client.Id;
            var verifier = Secrets.Token(48);
            var challenge = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var req = new AuthorizeRequest(client.Id, "http://127.0.0.1:50123/callback", "code", challenge, "S256", "litecms", "xyz", null);
            await OAuth.ValidateAuthorizeAsync(req);
            var code = await OAuth.IssueCodeAsync(session.Session, client, req);
            return await OAuth.ExchangeCodeAsync(client.Id, code, req.RedirectUri, verifier);
        }

        public string Code(byte[] secret) => LiteCMS.Identity.Totp.Code(secret, LiteCMS.Identity.Totp.StepAt(Cms.Clock.UtcNow));
    }

    private static string Between(string s, string a, string b)
    {
        var i = s.IndexOf(a, StringComparison.Ordinal) + a.Length;
        var j = s.IndexOf(b, i, StringComparison.Ordinal);
        return (j < 0 ? s[i..] : s[i..j]).Trim();
    }

    [Fact]
    public async Task Invite_enrol_totp_then_email_code_sign_in_and_recovery_code()
    {
        var rig = await Rig.CreateAsync();
        var (secret, _, recovery) = await rig.EnrolTotpAsync("admin@demo.local");
        Assert.Equal(10, recovery.Count);

        var challenge = await rig.SignIn.StartEmailAsync("admin@demo.local");
        var second = await rig.SignIn.VerifyEmailCodeAsync(challenge, rig.EmailCode("admin@demo.local"));
        var session = await rig.SignIn.VerifySecondFactorAsync(second, rig.Code(secret), "test");
        Assert.Equal("email+totp", session.Session.Method);

        // Recovery code works once.
        rig.Cms.Clock.Advance(TimeSpan.FromMinutes(1));
        var c2 = await rig.SignIn.VerifyEmailCodeAsync(await rig.SignIn.StartEmailAsync("admin@demo.local"), rig.EmailCode("admin@demo.local"));
        var viaRecovery = await rig.SignIn.VerifySecondFactorAsync(c2, recovery[0].ToLowerInvariant(), "test");
        Assert.NotNull(viaRecovery.Notice);
        var c3 = await rig.SignIn.VerifyEmailCodeAsync(await rig.SignIn.StartEmailAsync("admin@demo.local"), rig.EmailCode("admin@demo.local"));
        await Assert.ThrowsAsync<CmsException>(() => rig.SignIn.VerifySecondFactorAsync(c3, recovery[0], "test"));
    }

    [Fact]
    public async Task Unknown_email_gets_the_same_answer_and_no_mail()
    {
        var rig = await Rig.CreateAsync();
        var id = await rig.SignIn.StartEmailAsync("nobody@demo.local");
        Assert.False(string.IsNullOrEmpty(id));
        Assert.DoesNotContain(rig.Mail.Sent, m => m.To == "nobody@demo.local");
        await Assert.ThrowsAsync<CmsException>(() => rig.SignIn.VerifyEmailCodeAsync(id, "123456"));
    }

    [Fact]
    public async Task Five_wrong_codes_lock_the_account()
    {
        var rig = await Rig.CreateAsync();
        var (secret, _, _) = await rig.EnrolTotpAsync("admin@demo.local");
        for (var i = 0; i < 5; i++)
        {
            var c = await rig.SignIn.VerifyEmailCodeAsync(await rig.SignIn.StartEmailAsync("admin@demo.local"), rig.EmailCode("admin@demo.local"));
            await Assert.ThrowsAsync<CmsException>(() => rig.SignIn.VerifySecondFactorAsync(c, "000000", "test"));
        }
        var locked = await rig.SignIn.VerifyEmailCodeAsync(await rig.SignIn.StartEmailAsync("admin@demo.local"), rig.EmailCode("admin@demo.local"))
            .ContinueWith(t => t.IsFaulted ? null : t.Result);
        if (locked is not null)
            await Assert.ThrowsAsync<CmsException>(() => rig.SignIn.VerifySecondFactorAsync(locked, rig.Code(secret), "test"));
        rig.Cms.Clock.Advance(TimeSpan.FromMinutes(16));
        var ok = await rig.SignIn.VerifyEmailCodeAsync(await rig.SignIn.StartEmailAsync("admin@demo.local"), rig.EmailCode("admin@demo.local"));
        await rig.SignIn.VerifySecondFactorAsync(ok, rig.Code(secret), "test");
    }

    [Fact]
    public async Task OAuth_tokens_authenticate_mcp_calls_and_refresh_rotates_with_reuse_detection()
    {
        var rig = await Rig.CreateAsync();
        var (secret, cookie, _) = await rig.EnrolTotpAsync("admin@demo.local");
        var session = (await rig.SignIn.GetSessionAsync(cookie))!.Value;
        var tokens = await rig.OAuthTokensAsync(new SessionResult(cookie, session.Session, session.User));
        Assert.Equal(1800, tokens.ExpiresIn);

        var caller = await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "vscode");
        Assert.Equal("admin@demo.local", caller.Email);

        // Access token expires after 30 minutes; refresh gives a new pair.
        rig.Cms.Clock.Advance(TimeSpan.FromMinutes(31));
        await Assert.ThrowsAsync<CmsException>(() => rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "vscode"));
        var clientId = (await FirstClientIdAsync(rig));
        var refreshed = await rig.OAuth.RefreshAsync(clientId, tokens.RefreshToken);
        await rig.Authenticator.AuthenticateAsync(refreshed.AccessToken, "vscode");

        // Replaying the old refresh token ends the whole sign-in.
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.RefreshAsync(clientId, tokens.RefreshToken));
        await Assert.ThrowsAsync<CmsException>(() => rig.Authenticator.AuthenticateAsync(refreshed.AccessToken, "vscode"));
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.RefreshAsync(clientId, refreshed.RefreshToken));
        _ = secret;
    }

    [Fact]
    public async Task Refresh_stops_24_hours_after_sign_in()
    {
        var rig = await Rig.CreateAsync();
        var (_, cookie, _) = await rig.EnrolTotpAsync("admin@demo.local");
        var session = (await rig.SignIn.GetSessionAsync(cookie))!.Value;
        var tokens = await rig.OAuthTokensAsync(new SessionResult(cookie, session.Session, session.User));
        var clientId = await FirstClientIdAsync(rig);
        var current = tokens;
        for (var h = 0; h < 23; h++) { rig.Cms.Clock.Advance(TimeSpan.FromHours(1)); current = await rig.OAuth.RefreshAsync(clientId, current.RefreshToken); }
        Assert.True(current.ExpiresIn < 3600);
        rig.Cms.Clock.Advance(TimeSpan.FromHours(1.1));
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.RefreshAsync(clientId, current.RefreshToken));
    }

    [Fact]
    public async Task Pkce_redirect_and_code_reuse_are_enforced()
    {
        var rig = await Rig.CreateAsync();
        var (_, cookie, _) = await rig.EnrolTotpAsync("admin@demo.local");
        var session = (await rig.SignIn.GetSessionAsync(cookie))!.Value;
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.RegisterClientAsync("x", ["http://evil.example/cb"]));
        var client = await rig.OAuth.RegisterClientAsync("x", ["https://app.example/cb"]);
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.ValidateAuthorizeAsync(new AuthorizeRequest(client.Id, "https://app.example/other", "code", "c", "S256", null, null, null)));
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.ValidateAuthorizeAsync(new AuthorizeRequest(client.Id, "https://app.example/cb", "code", "c", "plain", null, null, null)));

        var verifier = Secrets.Token(48);
        var req = new AuthorizeRequest(client.Id, "https://app.example/cb", "code", Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), "S256", null, null, null);
        var code = await rig.OAuth.IssueCodeAsync(session.Session, client, req);
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.ExchangeCodeAsync(client.Id, code, req.RedirectUri, "wrong-verifier"));
        var ok = await rig.OAuth.ExchangeCodeAsync(client.Id, code, req.RedirectUri, verifier);
        await Assert.ThrowsAsync<OAuthException>(() => rig.OAuth.ExchangeCodeAsync(client.Id, code, req.RedirectUri, verifier));
        // Reuse revoked what the first exchange issued.
        await Assert.ThrowsAsync<CmsException>(() => rig.Authenticator.AuthenticateAsync(ok.AccessToken, "x"));
    }

    [Fact]
    public async Task Admin_writes_need_a_recent_step_up_and_dry_runs_do_not()
    {
        var rig = await Rig.CreateAsync();
        var (secret, cookie, _) = await rig.EnrolTotpAsync("admin@demo.local");
        var session = (await rig.SignIn.GetSessionAsync(cookie))!.Value;
        var tokens = await rig.OAuthTokensAsync(new SessionResult(cookie, session.Session, session.User));

        // Within 15 minutes of signing in: allowed.
        var fresh = await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "vscode");
        await new ManageGroups(rig.Cms.Ctx).CreateAsync(fresh, "demo", "Editors", ["author"], WriteOptions.Default);

        rig.Cms.Clock.Advance(TimeSpan.FromMinutes(16));
        var stale = await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "vscode");
        var ex = await Assert.ThrowsAsync<CmsException>(() => new ManageGroups(rig.Cms.Ctx).CreateAsync(stale, "demo", "Reviewers", ["approver"], WriteOptions.Default));
        Assert.Equal(ErrorCode.StepUpRequired, ex.Code);
        Assert.Contains("https://cms.test/step-up", ex.Fix);
        await new ManageGroups(rig.Cms.Ctx).CreateAsync(stale, "demo", "Reviewers", ["approver"], new WriteOptions(DryRun: true));

        // Confirm with the authenticator app on the step-up page; the same token now works.
        await rig.SignIn.StepUpWithTotpAsync(cookie, rig.Code(secret));
        var stepped = await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "vscode");
        await new ManageGroups(rig.Cms.Ctx).CreateAsync(stepped, "demo", "Reviewers", ["approver"], WriteOptions.Default);
    }

    [Fact]
    public async Task Deactivation_and_reset_revoke_sign_ins_immediately()
    {
        var rig = await Rig.CreateAsync();
        var (_, cookie, _) = await rig.EnrolTotpAsync("approver@demo.local");
        var session = (await rig.SignIn.GetSessionAsync(cookie))!.Value;
        var tokens = await rig.OAuthTokensAsync(new SessionResult(cookie, session.Session, session.User));
        await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "x");

        var users = new ManageUsers(rig.Cms.Ctx);
        await users.ResetSignInAsync(rig.Cms.Admin, "approver@demo.local", "Lost phone", WriteOptions.Default);
        await Assert.ThrowsAsync<CmsException>(() => rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "x"));
        Assert.Null(await rig.SignIn.GetSessionAsync(cookie));
        Assert.Contains(rig.Mail.Sent, m => m.To == "approver@demo.local" && m.Subject.Contains("reset"));
        Assert.Contains("/enrol?token=", rig.Mail.LastTo("approver@demo.local"));

        // Re-enrol, then deactivate: the new token stops working at once.
        var again = await rig.EnrolTotpAsync("approver@demo.local");
        var s2 = (await rig.SignIn.GetSessionAsync(again.Cookie))!.Value;
        var t2 = await rig.OAuthTokensAsync(new SessionResult(again.Cookie, s2.Session, s2.User));
        await users.SetActiveAsync(rig.Cms.Admin, "approver@demo.local", false, WriteOptions.Default);
        await Assert.ThrowsAsync<CmsException>(() => rig.Authenticator.AuthenticateAsync(t2.AccessToken, "x"));
    }

    [Fact]
    public async Task Passkey_registration_sign_in_and_counter_check()
    {
        var rig = await Rig.CreateAsync();
        await rig.Enrolment.SendInviteAsync(await rig.UserIdAsync("admin@demo.local"), "test");
        var token = rig.InviteToken("admin@demo.local");
        var device = new FakeAuthenticator("cms.test", "https://cms.test");

        var (regId, regOptions) = await rig.Enrolment.BeginPasskeyAsync(Enrolment.Subject.Invite(token));
        await rig.Enrolment.FinishPasskeyAsync(Enrolment.Subject.Invite(token), regId, device.Create(regOptions["challenge"]!.ToString()), "Laptop");
        await rig.Enrolment.CompleteInviteAsync(token, "test");

        var (loginId, loginOptions) = await rig.SignIn.PasskeyOptionsAsync();
        var session = await rig.SignIn.PasskeySignInAsync(loginId, device.Get(loginOptions["challenge"]!.ToString()), "test");
        Assert.Equal("passkey", session.Session.Method);

        // A cloned authenticator replaying an old counter is refused.
        device.Counter -= 1;
        var (id3, o3) = await rig.SignIn.PasskeyOptionsAsync();
        await Assert.ThrowsAsync<CmsException>(() => rig.SignIn.PasskeySignInAsync(id3, device.Get(o3["challenge"]!.ToString()), "test"));

        // Wrong origin is refused.
        var phishing = new FakeAuthenticator("cms.test", "https://cms-test.evil") { Key = device.Key, CredentialId = device.CredentialId, Counter = 100 };
        var (id4, o4) = await rig.SignIn.PasskeyOptionsAsync();
        await Assert.ThrowsAsync<CmsException>(() => rig.SignIn.PasskeySignInAsync(id4, phishing.Get(o4["challenge"]!.ToString()), "test"));
    }

    [Fact]
    public async Task Sso_signs_in_invited_users_only()
    {
        var rig = await Rig.CreateAsync();
        var sso = new SsoSignIn(rig.Auth);
        var url = await sso.StartAsync("corp", "/account");
        Assert.StartsWith("https://idp.test/authorize?", url);
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        rig.Idp.NextClaims = Claims(rig, q["nonce"]!, "sub-1", "admin@demo.local");
        var (session, back) = await sso.CallbackAsync("corp", q["state"], "code", null, "test");
        Assert.Equal("sso:corp", session.Session.Method);
        Assert.Equal("/account", back);
        // State is single-use.
        await Assert.ThrowsAsync<CmsException>(() => sso.CallbackAsync("corp", q["state"], "code", null, "test"));

        // Not invited → refused; wrong nonce → refused.
        var u2 = System.Web.HttpUtility.ParseQueryString(new Uri(await sso.StartAsync("corp", "/")).Query);
        rig.Idp.NextClaims = Claims(rig, u2["nonce"]!, "sub-2", "stranger@demo.local");
        await Assert.ThrowsAsync<CmsException>(() => sso.CallbackAsync("corp", u2["state"], "code", null, "test"));
        var u3 = System.Web.HttpUtility.ParseQueryString(new Uri(await sso.StartAsync("corp", "/")).Query);
        rig.Idp.NextClaims = Claims(rig, "other-nonce", "sub-1", "admin@demo.local");
        await Assert.ThrowsAsync<CmsException>(() => sso.CallbackAsync("corp", u3["state"], "code", null, "test"));
    }

    [Fact]
    public async Task Service_keys_are_site_bound_short_lived_and_cannot_publish_or_admin()
    {
        var rig = await Rig.CreateAsync();
        var keys = new ManageApiKeys(rig.Cms.Ctx);
        await Assert.ThrowsAsync<CmsException>(() => keys.IssueAsync(rig.Cms.Admin, "admin@demo.local", "ci", null, 30, WriteOptions.Default));
        await Assert.ThrowsAsync<CmsException>(() => keys.IssueAsync(rig.Cms.Admin, "admin@demo.local", "ci", "demo", 120, WriteOptions.Default));
        var issued = await keys.IssueAsync(rig.Cms.Admin, "admin@demo.local", "ci", "demo", 90, WriteOptions.Default);
        var ci = await rig.Authenticator.AuthenticateAsync(issued.Data.Token, "ci");
        Assert.True(ci.IsServiceKey);
        Assert.Equal(ErrorCode.Forbidden, (await Assert.ThrowsAsync<CmsException>(() =>
            new ManageGroups(rig.Cms.Ctx).CreateAsync(ci, "demo", "X", ["author"], WriteOptions.Default))).Code);
    }

    [Fact]
    public async Task Personal_keys_are_refused_unless_the_host_allows_them()
    {
        var rig = await Rig.CreateAsync();
        rig.Cms.Ctx.Options.AllowPersonalApiKeys = false;
        await Assert.ThrowsAsync<CmsException>(() => rig.Authenticator.AuthenticateAsync(rig.Cms.AdminToken, "x"));
        await Assert.ThrowsAsync<CmsException>(() => new ManageApiKeys(rig.Cms.Ctx).IssueAsync(rig.Cms.Admin, "admin@demo.local", "me", null, 30, WriteOptions.Default, "personal"));
    }

    [Fact]
    public async Task Strict_site_policy_ignores_roles_from_email_code_sign_ins()
    {
        var rig = await Rig.CreateAsync();
        var (_, cookie, _) = await rig.EnrolTotpAsync("approver@demo.local");
        var session = (await rig.SignIn.GetSessionAsync(cookie))!.Value;
        var tokens = await rig.OAuthTokensAsync(new SessionResult(cookie, session.Session, session.User));
        var before = await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "x");
        Assert.NotEmpty(before.SiteRoles);
        await new ManageSite(rig.Cms.Ctx).UpdateAsync(rig.Cms.Admin, new SiteInput("demo", Settings: TestCms.J("""{"auth":{"require":"passkey_or_sso"}}""")), WriteOptions.Default);
        var after = await rig.Authenticator.AuthenticateAsync(tokens.AccessToken, "x");
        Assert.Empty(after.SiteRoles);
    }

    private static JsonObject Claims(Rig rig, string nonce, string sub, string email) => new()
    {
        ["iss"] = rig.Idp.Issuer, ["aud"] = "litecms", ["sub"] = sub, ["email"] = email, ["email_verified"] = true, ["nonce"] = nonce,
        ["iat"] = rig.Cms.Clock.UtcNow.ToUnixTimeSeconds(), ["exp"] = rig.Cms.Clock.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
    };

    private static Task<string> FirstClientIdAsync(Rig rig) => Task.FromResult(rig.LastClientId);
}

/// <summary>A software WebAuthn authenticator (ES256, attestation "none", user verified).</summary>
public sealed class FakeAuthenticator(string rpId, string origin)
{
    public ECDsa Key { get; init; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public byte[] CredentialId { get; init; } = RandomNumberGenerator.GetBytes(16);
    public uint Counter { get; set; }

    public JsonObject Create(string challenge)
    {
        var clientData = ClientData("webauthn.create", challenge);
        var cose = Cose.EncodeEs256(Key.ExportParameters(false));
        var authData = AuthData(0x45, [.. new byte[16], (byte)(CredentialId.Length >> 8), (byte)CredentialId.Length, .. CredentialId, .. cose]);
        var att = Cbor.EncodeMap(new() { ["fmt"] = "none", ["attStmt"] = new Dictionary<object, object>(), ["authData"] = authData });
        return new JsonObject
        {
            ["id"] = Base64Url.Encode(CredentialId), ["type"] = "public-key",
            ["response"] = new JsonObject { ["clientDataJSON"] = Base64Url.Encode(clientData), ["attestationObject"] = Base64Url.Encode(att) },
        };
    }

    public JsonObject Get(string challenge)
    {
        Counter++;
        var clientData = ClientData("webauthn.get", challenge);
        var authData = AuthData(0x05, []);
        var sig = Key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new JsonObject
        {
            ["id"] = Base64Url.Encode(CredentialId), ["type"] = "public-key",
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = Base64Url.Encode(clientData), ["authenticatorData"] = Base64Url.Encode(authData), ["signature"] = Base64Url.Encode(sig),
            },
        };
    }

    private byte[] ClientData(string type, string challenge) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["type"] = type, ["challenge"] = challenge, ["origin"] = origin, ["crossOrigin"] = false }.ToJsonString());

    private byte[] AuthData(byte flags, byte[] rest) =>
        [.. SHA256.HashData(Encoding.UTF8.GetBytes(rpId)), flags, (byte)(Counter >> 24), (byte)(Counter >> 16), (byte)(Counter >> 8), (byte)Counter, .. rest];
}
