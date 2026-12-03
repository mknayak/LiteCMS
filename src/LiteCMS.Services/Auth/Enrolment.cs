using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;

namespace LiteCMS.Services.Auth;

public sealed record Factors(IReadOnlyList<PasskeyInfo> Passkeys, bool Totp, int RecoveryCodesLeft);
public sealed record PasskeyInfo(string Id, string Name, bool Synced, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);
public sealed record TotpSetup(string Secret, string OtpAuthUri, string QrSvg);
public sealed record EnrolmentDone(SessionResult Session, IReadOnlyList<string> RecoveryCodes);

/// <summary>
/// Enrolment: an Admin invites by email → the user registers a passkey, or scans a TOTP QR code and confirms one code
/// → the user saves 10 recovery codes. The same steps manage factors later from the account page.
/// An enrolment subject is either an invite token (new user) or a signed-in session.
/// </summary>
public sealed class Enrolment(AuthContext ctx, SignIn signIn) : IInviteSender
{
    public async Task SendInviteAsync(string userId, string? invitedBy, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var user = await s.Identity.GetUserAsync(userId, ct) ?? throw CmsException.NotFound("User", userId);
        var token = Secrets.Token();
        var now = ctx.Clock.UtcNow;
        await s.Auth.AddChallengeAsync(new LoginChallenge
        {
            Kind = ChallengeKind.Invite, UserId = user.Id, Email = user.Email, SecretHash = Secrets.Hash(token), CreatedAt = now,
            ExpiresAt = now + ctx.Options.InviteLifetime, Data = new JsonObject { ["invited_by"] = invitedBy }.ToJsonString(),
        }, ct);
        await s.CommitAsync(ct);
        await ctx.Email.SendAsync(user.Email, $"You're invited to {ctx.Options.ProductName}",
            $"{invitedBy ?? "An administrator"} invited you to {ctx.Options.ProductName}.\n\nSet up your sign-in (a passkey, or an authenticator app) here:\n{ctx.Options.Url("/enrol?token=" + token)}\n\n" +
            $"The link works for {ctx.Options.InviteLifetime.TotalDays:0} days. There is no password.", ct);
    }

    /// <summary>The user behind an invite link, if it is still valid.</summary>
    public async Task<(User User, Factors Factors)> OpenInviteAsync(string token, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (_, user) = await InviteAsync(s, token, ct);
        return (user, await FactorsAsync(s, user.Id, ct));
    }

    public async Task<(string ChallengeId, JsonObject Options)> BeginPasskeyAsync(Subject subject, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var user = await ResolveAsync(s, subject, ct);
        var r = await PasskeyRegistration.BeginAsync(ctx, s, user, ct);
        await s.CommitAsync(ct);
        return r;
    }

    public async Task<PasskeyInfo> FinishPasskeyAsync(Subject subject, string challengeId, JsonObject credential, string? name, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var user = await ResolveAsync(s, subject, ct);
        var p = await PasskeyRegistration.FinishAsync(ctx, s, user, challengeId, credential, name, ct);
        await s.CommitAsync(ct);
        return Info(p);
    }

    /// <summary>Starts (or restarts) TOTP enrolment. The secret is stored encrypted and only active after <see cref="ConfirmTotpAsync"/>.</summary>
    public async Task<TotpSetup> BeginTotpAsync(Subject subject, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var user = await ResolveAsync(s, subject, ct);
        var existing = await s.Auth.GetTotpAsync(user.Id, ct);
        if (existing?.ConfirmedAt is not null && subject.SessionCookie is not null) await RequireStepUpAsync(s, subject.SessionCookie, ct);
        var secret = Totp.NewSecret();
        await s.Auth.UpsertTotpAsync(new TotpEnrollment
        {
            UserId = user.Id, SecretProtected = ctx.Protector.Protect(secret), CreatedAt = ctx.Clock.UtcNow, ConfirmedAt = null, LastStep = null,
        }, ct);
        await s.CommitAsync(ct);
        var uri = Totp.Uri(secret, ctx.Options.ProductName, user.Email);
        return new TotpSetup(Base32.Encode(secret), uri, QrCode.Encode(uri).ToSvg());
    }

    public async Task ConfirmTotpAsync(Subject subject, string code, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var user = await ResolveAsync(s, subject, ct);
        var totp = await s.Auth.GetTotpAsync(user.Id, ct) ?? throw CmsException.Invalid("Start authenticator setup first.");
        var step = Totp.Verify(ctx.Protector.Unprotect(totp.SecretProtected), code, ctx.Clock.UtcNow, totp.LastStep);
        if (step is null) throw CmsException.Invalid("That code doesn't match.", "Type the current 6-digit code from your authenticator app.");
        totp.LastStep = step;
        totp.ConfirmedAt = ctx.Clock.UtcNow;
        await s.Auth.UpsertTotpAsync(totp, ct);
        await s.Audit.AddAsync(new AuditEntry { At = ctx.Clock.UtcNow, UserId = user.Id, Agent = "browser", Action = "totp_enrolled", Summary = "Set up an authenticator app." }, ct);
        await s.CommitAsync(ct);
    }

    /// <summary>Ends an invite: needs at least one factor; returns the recovery codes (shown once) and a signed-in session.</summary>
    public async Task<EnrolmentDone> CompleteInviteAsync(string token, string? userAgent, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (invite, user) = await InviteAsync(s, token, ct);
        var factors = await FactorsAsync(s, user.Id, ct);
        if (factors.Passkeys.Count == 0 && !factors.Totp)
            throw CmsException.Invalid("Add a passkey or an authenticator app first.");
        invite.ConsumedAt = ctx.Clock.UtcNow;
        await s.Auth.UpdateChallengeAsync(invite, ct);
        var codes = await NewRecoveryCodesAsync(s, user.Id, ct);
        var session = await Sessions.CreateAsync(ctx, s, user, factors.Passkeys.Count > 0 ? "passkey" : "email+totp", userAgent, stepUp: true, ct);
        await s.CommitAsync(ct);
        return new EnrolmentDone(session, codes);
    }

    public async Task<Factors> ListFactorsAsync(string sessionCookie, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (_, user) = await signIn.RequireSessionAsync(s, sessionCookie, ct);
        return await FactorsAsync(s, user.Id, ct);
    }

    /// <summary>New recovery codes replace the old set; needs a recent step-up.</summary>
    public async Task<IReadOnlyList<string>> RegenerateRecoveryCodesAsync(string sessionCookie, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (_, user) = await RequireStepUpAsync(s, sessionCookie, ct);
        var codes = await NewRecoveryCodesAsync(s, user.Id, ct);
        await s.CommitAsync(ct);
        return codes;
    }

    public async Task RemovePasskeyAsync(string sessionCookie, string passkeyId, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (_, user) = await RequireStepUpAsync(s, sessionCookie, ct);
        var factors = await FactorsAsync(s, user.Id, ct);
        var p = factors.Passkeys.FirstOrDefault(x => x.Id == passkeyId) ?? throw CmsException.NotFound("Passkey", passkeyId);
        if (factors.Passkeys.Count == 1 && !factors.Totp)
            throw CmsException.Conflict("This is your only way to sign in.", "Add another passkey or an authenticator app first.");
        await s.Auth.DeletePasskeyAsync(p.Id, ct);
        await s.Audit.AddAsync(new AuditEntry { At = ctx.Clock.UtcNow, UserId = user.Id, Agent = "browser", Action = "passkey_removed", Summary = $"Removed passkey \"{p.Name}\"." }, ct);
        await s.CommitAsync(ct);
    }

    /// <summary>
    /// Admin reset: removes every factor, ends every session and token, emails a new invite. Always audited and flagged;
    /// the user is told by email.
    /// </summary>
    public async Task ResetAsync(CallerContext admin, string email, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw CmsException.Invalid("A 2FA reset needs a reason.");
        User user;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            user = await s.Identity.GetUserByEmailAsync(email, ct) ?? throw CmsException.NotFound("User", email);
            var sites = await s.Sites.ListAsync(ct);
            if (!admin.HasGlobal(Permission.ManageIdentity) && !sites.Any(x => admin.Has(x.Id, Permission.ManageIdentity)))
                throw CmsException.Forbidden("Resetting sign-in needs the Admin role.");
            if (user.Id == admin.UserId) throw CmsException.Invalid("You can't reset your own sign-in.", "Ask another Admin.");
            foreach (var p in await s.Auth.ListPasskeysAsync(user.Id, ct)) await s.Auth.DeletePasskeyAsync(p.Id, ct);
            await s.Auth.DeleteTotpAsync(user.Id, ct);
            await s.Auth.ReplaceRecoveryCodesAsync(user.Id, [], ct);
            await s.Auth.RevokeUserAsync(user.Id, ctx.Clock.UtcNow, ct);
            await s.Audit.AddAsync(new AuditEntry
            {
                At = ctx.Clock.UtcNow, UserId = admin.UserId, Agent = admin.Agent, Action = "reset_2fa", Flagged = true,
                Summary = $"Reset sign-in for {user.Email}: {reason}",
            }, ct);
            await s.CommitAsync(ct);
        }
        await ctx.Email.SendAsync(user.Email, $"Your {ctx.Options.ProductName} sign-in was reset",
            $"An Admin ({admin.Email}) reset your sign-in methods. Reason: {reason}\nYou'll get a separate email to set up a passkey or authenticator app.\nIf you didn't expect this, contact your administrator.", ct);
        await SendInviteAsync(user.Id, admin.Email, ct);
    }

    // ---------- helpers ----------

    public sealed record Subject(string? InviteToken, string? SessionCookie)
    {
        public static Subject Invite(string token) => new(token, null);
        public static Subject Session(string cookie) => new(null, cookie);
    }

    private async Task<User> ResolveAsync(IStoreSession s, Subject subject, CancellationToken ct)
    {
        if (subject.InviteToken is not null) return (await InviteAsync(s, subject.InviteToken, ct)).User;
        if (subject.SessionCookie is not null) return (await signIn.RequireSessionAsync(s, subject.SessionCookie, ct)).Item2;
        throw new CmsException(ErrorCode.Unauthenticated, "Sign in first.");
    }

    private async Task<(LoginChallenge Invite, User User)> InviteAsync(IStoreSession s, string token, CancellationToken ct)
    {
        var invite = await s.Auth.GetChallengeBySecretAsync(ChallengeKind.Invite, Secrets.Hash(token ?? ""), ct);
        if (invite is null || invite.ConsumedAt is not null || invite.ExpiresAt < ctx.Clock.UtcNow || invite.UserId is null)
            throw new CmsException(ErrorCode.Unauthenticated, "This invite link has expired or was already used.", "Ask an Admin to send a new invite.");
        var user = await s.Identity.GetUserAsync(invite.UserId, ct);
        if (user is not { Active: true }) throw new CmsException(ErrorCode.Unauthenticated, "This account is deactivated.");
        return (invite, user);
    }

    private async Task<(AuthSession, User)> RequireStepUpAsync(IStoreSession s, string cookie, CancellationToken ct)
    {
        var (session, user) = await signIn.RequireSessionAsync(s, cookie, ct);
        if (session.StepUpAt is not { } at || ctx.Clock.UtcNow - at > ctx.Options.StepUpWindow)
            throw new CmsException(ErrorCode.StepUpRequired, "Confirm it's you first.", $"Verify at {ctx.Options.Url("/step-up")}, then try again.");
        return (session, user);
    }

    private async Task<IReadOnlyList<string>> NewRecoveryCodesAsync(IStoreSession s, string userId, CancellationToken ct)
    {
        var codes = Secrets.RecoveryCodes();
        await s.Auth.ReplaceRecoveryCodesAsync(userId, codes.Select(c => new RecoveryCode { UserId = userId, CodeHash = Secrets.Hash(c) }).ToList(), ct);
        return codes;
    }

    private static async Task<Factors> FactorsAsync(IStoreSession s, string userId, CancellationToken ct) =>
        new((await s.Auth.ListPasskeysAsync(userId, ct)).Select(Info).ToList(),
            (await s.Auth.GetTotpAsync(userId, ct))?.ConfirmedAt is not null,
            (await s.Auth.ListRecoveryCodesAsync(userId, ct)).Count(c => c.UsedAt is null));

    private static PasskeyInfo Info(Passkey p) => new(p.Id, p.Name, p.BackupEligible, p.CreatedAt, p.LastUsedAt);
}
