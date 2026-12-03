using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;

namespace LiteCMS.Services.Auth;

/// <summary>
/// Passwordless sign-in. Three methods, as in the design:
/// passkey (default; device + biometric/PIN), email code + TOTP (required second factor), or SSO (see <see cref="SsoSignIn"/>).
/// Responses never reveal whether an email address has an account.
/// </summary>
public sealed class SignIn(AuthContext ctx)
{
    // ---------- email code, then TOTP or a recovery code ----------

    public async Task<string> StartEmailAsync(string email, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var now = ctx.Clock.UtcNow;
        var user = await s.Identity.GetUserByEmailAsync(email.Trim(), ct);
        var code = Secrets.EmailCode();
        var challenge = new LoginChallenge
        {
            Kind = ChallengeKind.EmailCode, Email = email.Trim(), CreatedAt = now, ExpiresAt = now + ctx.Options.EmailCodeLifetime,
            UserId = user is { Active: true } ? user.Id : null, SecretHash = Secrets.Hash(code),
        };
        await s.Auth.AddChallengeAsync(challenge, ct);
        var totp = user is { Active: true } ? await s.Auth.GetTotpAsync(user.Id, ct) : null;
        await s.CommitAsync(ct);

        if (user is { Active: true })
        {
            if (totp?.ConfirmedAt is not null)
                await ctx.Email.SendAsync(user.Email, $"{ctx.Options.ProductName} sign-in code: {code}",
                    $"Your sign-in code is {code}. It expires in {ctx.Options.EmailCodeLifetime.TotalMinutes:0} minutes.\nYou'll also need your authenticator app.\nIf you didn't ask for this, ignore this email.", ct);
            else
                await ctx.Email.SendAsync(user.Email, $"Signing in to {ctx.Options.ProductName}",
                    "Your account signs in with a passkey (or your organisation's single sign-on), not an email code.\n" +
                    $"Use \"Sign in with a passkey\" on {ctx.Options.Url("/login")}. Lost your device? Ask an Admin to reset your sign-in.", ct);
        }
        return challenge.Id;
    }

    /// <returns>The id of the second-factor step (TOTP or recovery code).</returns>
    public async Task<string> VerifyEmailCodeAsync(string challengeId, string code, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var c = await s.Auth.GetChallengeAsync(challengeId, ct);
        var now = ctx.Clock.UtcNow;
        if (c is null || c.Kind != ChallengeKind.EmailCode || c.ConsumedAt is not null || c.ExpiresAt < now)
            throw AuthErrors.SignInFailed("The code has expired. Ask for a new one.");
        var user = c.UserId is null ? null : await s.Identity.GetUserAsync(c.UserId, ct);
        if (user is not null) Sessions.EnsureNotLocked(ctx, user);
        var ok = user is not null && c.SecretHash is not null && Secrets.Matches(code.Trim(), c.SecretHash);
        if (!ok)
        {
            c.Attempts++;
            if (c.Attempts >= ctx.Options.MaxFailedAttempts) c.ConsumedAt = now;
            await s.Auth.UpdateChallengeAsync(c, ct);
            if (user is not null) await Sessions.FailAsync(ctx, s, user, ct);
            await s.CommitAsync(ct);
            throw AuthErrors.SignInFailed();
        }
        c.ConsumedAt = now;
        await s.Auth.UpdateChallengeAsync(c, ct);
        var next = new LoginChallenge { Kind = ChallengeKind.SecondFactor, UserId = user!.Id, CreatedAt = now, ExpiresAt = now + ctx.Options.EmailCodeLifetime };
        await s.Auth.AddChallengeAsync(next, ct);
        await s.CommitAsync(ct);
        return next.Id;
    }

    /// <summary>Completes email sign-in with a TOTP code (or a recovery code, which is then used up).</summary>
    public async Task<SessionResult> VerifySecondFactorAsync(string challengeId, string code, string? userAgent, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var now = ctx.Clock.UtcNow;
        var c = await s.Auth.GetChallengeAsync(challengeId, ct);
        if (c is null || c.Kind != ChallengeKind.SecondFactor || c.ConsumedAt is not null || c.ExpiresAt < now || c.UserId is null)
            throw AuthErrors.SignInFailed("This step has expired. Start again.");
        var user = await s.Identity.GetUserAsync(c.UserId, ct) ?? throw AuthErrors.SignInFailed();
        Sessions.EnsureNotLocked(ctx, user);
        string? method = null;
        string? notice = null;
        if (await VerifyTotpAsync(s, user.Id, code, ct)) method = "email+totp";
        else if (await UseRecoveryCodeAsync(s, user.Id, code, ct) is { } left)
        {
            method = "email+recovery";
            notice = $"You signed in with a recovery code; {left} left." + (left <= 3 ? " Generate new ones in your account." : "");
        }
        if (method is null)
        {
            c.Attempts++;
            if (c.Attempts >= ctx.Options.MaxFailedAttempts) c.ConsumedAt = now;
            await s.Auth.UpdateChallengeAsync(c, ct);
            await Sessions.FailAsync(ctx, s, user, ct);
            await s.CommitAsync(ct);
            throw AuthErrors.SignInFailed("Check the 6-digit code in your authenticator app.");
        }
        c.ConsumedAt = now;
        await s.Auth.UpdateChallengeAsync(c, ct);
        var result = await Sessions.CreateAsync(ctx, s, user, method, userAgent, stepUp: true, ct);
        await s.CommitAsync(ct);
        return result with { Notice = notice };
    }

    // ---------- passkeys ----------

    /// <summary>WebAuthn request options for signing in with a discoverable passkey (no username needed).</summary>
    public async Task<(string ChallengeId, JsonObject Options)> PasskeyOptionsAsync(string? userIdForStepUp = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var challenge = Secrets.Token();
        var now = ctx.Clock.UtcNow;
        var c = new LoginChallenge
        {
            Kind = ChallengeKind.WebAuthnLogin, UserId = userIdForStepUp, CreatedAt = now, ExpiresAt = now.AddMinutes(5),
            Data = new JsonObject { ["challenge"] = challenge }.ToJsonString(),
        };
        await s.Auth.AddChallengeAsync(c, ct);
        var allow = new JsonArray();
        if (userIdForStepUp is not null)
            foreach (var p in await s.Auth.ListPasskeysAsync(userIdForStepUp, ct))
                allow.Add(new JsonObject { ["type"] = "public-key", ["id"] = p.CredentialId });
        await s.CommitAsync(ct);
        return (c.Id, new JsonObject
        {
            ["challenge"] = challenge, ["rpId"] = ctx.Options.RpId, ["timeout"] = 300000, ["userVerification"] = "required", ["allowCredentials"] = allow,
        });
    }

    public async Task<SessionResult> PasskeySignInAsync(string challengeId, JsonObject credential, string? userAgent, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (user, _) = await VerifyAssertionAsync(s, challengeId, credential, null, ct);
        var result = await Sessions.CreateAsync(ctx, s, user, "passkey", userAgent, stepUp: true, ct);
        await s.CommitAsync(ct);
        return result;
    }

    // ---------- step-up on an existing session ----------

    public async Task StepUpWithPasskeyAsync(string sessionCookie, string challengeId, JsonObject credential, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (session, user) = await RequireSessionAsync(s, sessionCookie, ct);
        await VerifyAssertionAsync(s, challengeId, credential, user.Id, ct);
        await MarkSteppedUpAsync(s, session, user, "passkey", ct);
        await s.CommitAsync(ct);
    }

    public async Task StepUpWithTotpAsync(string sessionCookie, string code, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (session, user) = await RequireSessionAsync(s, sessionCookie, ct);
        Sessions.EnsureNotLocked(ctx, user);
        if (!await VerifyTotpAsync(s, user.Id, code, ct))
        {
            await Sessions.FailAsync(ctx, s, user, ct);
            await s.CommitAsync(ct);
            throw AuthErrors.SignInFailed("Check the 6-digit code in your authenticator app.");
        }
        await MarkSteppedUpAsync(s, session, user, "totp", ct);
        await s.CommitAsync(ct);
    }

    private async Task MarkSteppedUpAsync(IStoreSession s, AuthSession session, User user, string method, CancellationToken ct)
    {
        session.StepUpAt = ctx.Clock.UtcNow;
        await s.Auth.UpdateSessionAsync(session, ct);
        await s.Audit.AddAsync(new AuditEntry { At = ctx.Clock.UtcNow, UserId = user.Id, Agent = "browser", Action = "step_up", Summary = $"Confirmed identity with {method}." }, ct);
    }

    // ---------- sessions ----------

    public async Task<(AuthSession Session, User User)?> GetSessionAsync(string? cookie, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(cookie)) return null;
        await using var s = await ctx.Store.OpenAsync(ct);
        var session = await s.Auth.GetSessionBySecretAsync(Secrets.Hash(cookie), ct);
        if (session is null || session.RevokedAt is not null || session.ExpiresAt < ctx.Clock.UtcNow) return null;
        var user = await s.Identity.GetUserAsync(session.UserId, ct);
        return user is { Active: true } ? (session, user) : null;
    }

    public async Task SignOutAsync(string? cookie, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(cookie)) return;
        await using var s = await ctx.Store.OpenAsync(ct);
        var session = await s.Auth.GetSessionBySecretAsync(Secrets.Hash(cookie), ct);
        if (session is null) return;
        session.RevokedAt = ctx.Clock.UtcNow;
        await s.Auth.UpdateSessionAsync(session, ct);
        await s.Auth.RevokeSessionTokensAsync(session.Id, ctx.Clock.UtcNow, ct);
        await s.CommitAsync(ct);
    }

    public async Task<(AuthSession, User)> RequireSessionAsync(IStoreSession s, string cookie, CancellationToken ct)
    {
        var session = await s.Auth.GetSessionBySecretAsync(Secrets.Hash(cookie ?? ""), ct);
        if (session is null || session.RevokedAt is not null || session.ExpiresAt < ctx.Clock.UtcNow)
            throw new CmsException(ErrorCode.Unauthenticated, "You're signed out.", "Sign in again.");
        var user = await s.Identity.GetUserAsync(session.UserId, ct);
        if (user is not { Active: true }) throw new CmsException(ErrorCode.Unauthenticated, "This account is deactivated.");
        return (session, user);
    }

    // ---------- shared checks ----------


    internal async Task<bool> VerifyTotpAsync(IStoreSession s, string userId, string code, CancellationToken ct)
    {
        var totp = await s.Auth.GetTotpAsync(userId, ct);
        if (totp?.ConfirmedAt is null) return false;
        var step = Totp.Verify(ctx.Protector.Unprotect(totp.SecretProtected), code, ctx.Clock.UtcNow, totp.LastStep);
        if (step is null) return false;
        totp.LastStep = step; // replay protection
        await s.Auth.UpsertTotpAsync(totp, ct);
        return true;
    }

    /// <returns>Codes left after use, or null if the code is not valid.</returns>
    private async Task<int?> UseRecoveryCodeAsync(IStoreSession s, string userId, string code, CancellationToken ct)
    {
        var codes = await s.Auth.ListRecoveryCodesAsync(userId, ct);
        var match = codes.FirstOrDefault(c => c.UsedAt is null && Secrets.Matches(Secrets.NormalizeRecoveryCode(code), c.CodeHash));
        if (match is null) return null;
        match.UsedAt = ctx.Clock.UtcNow;
        await s.Auth.UpdateRecoveryCodeAsync(match, ct);
        return codes.Count(c => c.UsedAt is null) - 1;
    }

    private async Task<(User User, Passkey Passkey)> VerifyAssertionAsync(IStoreSession s, string challengeId, JsonObject credential, string? expectedUserId, CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var c = await s.Auth.GetChallengeAsync(challengeId, ct);
        if (c is null || c.Kind != ChallengeKind.WebAuthnLogin || c.ConsumedAt is not null || c.ExpiresAt < now)
            throw AuthErrors.SignInFailed("The passkey request expired. Try again.");
        c.ConsumedAt = now;
        await s.Auth.UpdateChallengeAsync(c, ct);
        var expected = Json.ParseObject(c.Data)["challenge"]!.ToString();
        var credId = credential["id"]?.ToString() ?? throw AuthErrors.SignInFailed();
        var passkey = await s.Auth.GetPasskeyByCredentialIdAsync(credId, ct)
                      ?? throw AuthErrors.SignInFailed("This passkey isn't registered with LiteCMS. Use another sign-in method.");
        if (expectedUserId is not null && passkey.UserId != expectedUserId) throw AuthErrors.SignInFailed("That passkey belongs to another account.");
        var user = await s.Identity.GetUserAsync(passkey.UserId, ct);
        if (user is not { Active: true }) throw AuthErrors.SignInFailed();
        Sessions.EnsureNotLocked(ctx, user);
        var r = credential["response"] as JsonObject ?? throw AuthErrors.SignInFailed();
        try
        {
            var count = WebAuthn.VerifyAssertion(new PasskeyCredential(Base64Url.Decode(passkey.CredentialId), passkey.PublicKeyCose, (uint)passkey.SignCount, passkey.Aaguid, passkey.BackupEligible),
                r["clientDataJSON"]!.ToString(), r["authenticatorData"]!.ToString(), r["signature"]!.ToString(),
                expected, ctx.Options.Origins, ctx.Options.RpId);
            passkey.SignCount = count;
            passkey.LastUsedAt = now;
            await s.Auth.UpdatePasskeyAsync(passkey, ct);
        }
        catch (WebAuthnException ex)
        {
            await Sessions.FailAsync(ctx, s, user, ct);
            await s.CommitAsync(ct);
            throw AuthErrors.SignInFailed(ex.Message);
        }
        return (user, passkey);
    }
}

/// <summary>Builds WebAuthn creation options and stores registered passkeys.</summary>
internal static class PasskeyRegistration
{
    public static async Task<(string ChallengeId, JsonObject Options)> BeginAsync(AuthContext ctx, IStoreSession s, User user, CancellationToken ct)
    {
        var challenge = Secrets.Token();
        var now = ctx.Clock.UtcNow;
        var c = new LoginChallenge
        {
            Kind = ChallengeKind.WebAuthnRegister, UserId = user.Id, CreatedAt = now, ExpiresAt = now.AddMinutes(5),
            Data = new JsonObject { ["challenge"] = challenge }.ToJsonString(),
        };
        await s.Auth.AddChallengeAsync(c, ct);
        var exclude = new JsonArray();
        foreach (var p in await s.Auth.ListPasskeysAsync(user.Id, ct)) exclude.Add(new JsonObject { ["type"] = "public-key", ["id"] = p.CredentialId });
        return (c.Id, new JsonObject
        {
            ["challenge"] = challenge,
            ["rp"] = new JsonObject { ["id"] = ctx.Options.RpId, ["name"] = ctx.Options.ProductName },
            ["user"] = new JsonObject { ["id"] = Base64Url.Encode(Encoding.UTF8.GetBytes(user.Id)), ["name"] = user.Email, ["displayName"] = string.IsNullOrWhiteSpace(user.Name) ? user.Email : user.Name },
            ["pubKeyCredParams"] = new JsonArray(new JsonObject { ["type"] = "public-key", ["alg"] = WebAuthn.Es256 }, new JsonObject { ["type"] = "public-key", ["alg"] = WebAuthn.Rs256 }),
            ["authenticatorSelection"] = new JsonObject { ["residentKey"] = "required", ["userVerification"] = "required" },
            ["attestation"] = "none",
            ["timeout"] = 300000,
            ["excludeCredentials"] = exclude,
        });
    }

    public static async Task<Passkey> FinishAsync(AuthContext ctx, IStoreSession s, User user, string challengeId, JsonObject credential, string? name, CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        var c = await s.Auth.GetChallengeAsync(challengeId, ct);
        if (c is null || c.Kind != ChallengeKind.WebAuthnRegister || c.UserId != user.Id || c.ConsumedAt is not null || c.ExpiresAt < now)
            throw CmsException.Invalid("The passkey request expired.", "Try adding the passkey again.");
        c.ConsumedAt = now;
        await s.Auth.UpdateChallengeAsync(c, ct);
        var r = credential["response"] as JsonObject ?? throw CmsException.Invalid("Missing WebAuthn response.");
        PasskeyCredential cred;
        try
        {
            cred = WebAuthn.VerifyRegistration(r["clientDataJSON"]!.ToString(), r["attestationObject"]!.ToString(),
                Json.ParseObject(c.Data)["challenge"]!.ToString(), ctx.Options.Origins, ctx.Options.RpId);
        }
        catch (WebAuthnException ex) { throw CmsException.Invalid("The passkey could not be verified.", ex.Message); }
        var id = Base64Url.Encode(cred.CredentialId);
        if (await s.Auth.GetPasskeyByCredentialIdAsync(id, ct) is not null) throw CmsException.Conflict("This passkey is already registered.");
        var passkey = new Passkey
        {
            UserId = user.Id, CredentialId = id, PublicKeyCose = cred.PublicKeyCose, SignCount = cred.SignCount, Aaguid = cred.Aaguid,
            BackupEligible = cred.BackupEligible, Name = string.IsNullOrWhiteSpace(name) ? (cred.BackupEligible ? "Synced passkey" : "Security key") : name.Trim(),
            CreatedAt = now,
        };
        await s.Auth.AddPasskeyAsync(passkey, ct);
        await s.Audit.AddAsync(new AuditEntry { At = now, UserId = user.Id, Agent = "browser", Action = "passkey_added", Summary = $"Added passkey \"{passkey.Name}\"." }, ct);
        return passkey;
    }
}
