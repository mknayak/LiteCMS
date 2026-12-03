using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Services.Auth;
using static LiteCMS.MCP.Auth.AuthPages;

namespace LiteCMS.MCP.Auth;

/// <summary>
/// HTTP surface for sign-on:
/// OAuth 2.1 metadata, registration, authorize/consent, token, revoke (what MCP clients and Studio use);
/// sign-in pages (passkey, email code + authenticator, SSO), invite enrolment, account and step-up pages.
/// </summary>
public static class AuthEndpoints
{
    public const string SessionCookie = "lc_session";

    public static void MapLiteCmsAuth(this WebApplication app)
    {
        var opts = app.Services.GetRequiredService<AuthOptions>();
        var issuer = opts.Issuer.TrimEnd('/');

        // ---------- discovery (RFC 8414, RFC 9728) ----------
        object ServerMetadata() => new Dictionary<string, object>
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = issuer + "/oauth/authorize",
            ["token_endpoint"] = issuer + "/oauth/token",
            ["registration_endpoint"] = issuer + "/oauth/register",
            ["revocation_endpoint"] = issuer + "/oauth/revoke",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["scopes_supported"] = new[] { OAuthServer.Scope },
        };
        object ResourceMetadata() => new Dictionary<string, object>
        {
            ["resource"] = issuer + "/mcp",
            ["authorization_servers"] = new[] { issuer },
            ["scopes_supported"] = new[] { OAuthServer.Scope },
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = opts.ProductName,
        };
        app.MapGet("/.well-known/oauth-authorization-server", (HttpResponse r) => { Cors(r); return Results.Json(ServerMetadata()); });
        app.MapGet("/.well-known/openid-configuration", (HttpResponse r) => { Cors(r); return Results.Json(ServerMetadata()); });
        app.MapGet("/.well-known/oauth-protected-resource", (HttpResponse r) => { Cors(r); return Results.Json(ResourceMetadata()); });
        app.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpResponse r) => { Cors(r); return Results.Json(ResourceMetadata()); });
        foreach (var path in new[] { "/oauth/register", "/oauth/token", "/oauth/revoke", "/.well-known/oauth-authorization-server", "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp" })
            app.MapMethods(path, ["OPTIONS"], (HttpResponse r) => { Cors(r); r.Headers.AccessControlAllowMethods = "GET, POST"; r.Headers.AccessControlAllowHeaders = "content-type, authorization, mcp-protocol-version"; return Results.NoContent(); });

        // ---------- dynamic client registration (RFC 7591) ----------
        app.MapPost("/oauth/register", async (HttpContext http, OAuthServer oauth) =>
        {
            Cors(http.Response);
            try
            {
                var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? [];
                var uris = (body["redirect_uris"] as JsonArray)?.Select(n => n?.ToString() ?? "").ToList();
                var client = await oauth.RegisterClientAsync(body["client_name"]?.ToString(), uris, http.RequestAborted);
                return Results.Json(new Dictionary<string, object?>
                {
                    ["client_id"] = client.Id, ["client_name"] = client.Name, ["redirect_uris"] = client.RedirectUris,
                    ["client_id_issued_at"] = client.CreatedAt.ToUnixTimeSeconds(), ["token_endpoint_auth_method"] = "none",
                    ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["response_types"] = new[] { "code" },
                }, statusCode: 201);
            }
            catch (OAuthException ex) { return OAuthError(ex); }
            catch (JsonException) { return Results.Json(new { error = "invalid_client_metadata", error_description = "Body must be JSON." }, statusCode: 400); }
        }).RequireRateLimiting("auth");

        // ---------- authorize + consent ----------
        app.MapGet("/oauth/authorize", async (HttpContext http, OAuthServer oauth, SignIn signIn) =>
        {
            var q = http.Request.Query;
            var req = new AuthorizeRequest(q["client_id"].ToString(), q["redirect_uri"].ToString(), q["response_type"].ToString(),
                q["code_challenge"].ToString(), q["code_challenge_method"].ToString(), q["scope"], q["state"], q["resource"]);
            OAuthClientInfo client;
            try { client = new(await oauth.ValidateAuthorizeAsync(req, http.RequestAborted)); }
            catch (OAuthException ex) { return Page("Can't connect", Error("This app's sign-in request isn't valid.", ex.Message), 400); }
            var session = await signIn.GetSessionAsync(http.Request.Cookies[SessionCookie], http.RequestAborted);
            if (session is null) return Results.Redirect("/login?return=" + Uri.EscapeDataString(http.Request.Path + http.Request.QueryString));
            var csrf = Csrf.Ensure(http);
            var host = Uri.TryCreate(req.RedirectUri, UriKind.Absolute, out var ru) ? ru.Host : req.RedirectUri;
            return Page("Allow access", $"""
                <h1>Allow {E(client.Client.Name)}?</h1>
                <p class="sub">It will use {E(opts.ProductName)} as <strong>{E(session.Value.User.Email)}</strong>, with your roles and nothing more.
                Access lasts until you sign out or 24 hours after you signed in.</p>
                <p class="mut">Returns to <code>{E(host)}</code>. Only allow apps you started yourself.</p>
                <form method="post" action="/oauth/authorize">
                  {Hidden("csrf", csrf)}{Hidden("client_id", req.ClientId)}{Hidden("redirect_uri", req.RedirectUri)}{Hidden("response_type", req.ResponseType)}
                  {Hidden("code_challenge", req.CodeChallenge)}{Hidden("code_challenge_method", req.CodeChallengeMethod)}{Hidden("scope", req.Scope)}
                  {Hidden("state", req.State)}{Hidden("resource", req.Resource)}
                  <button class="primary" name="decision" value="allow">Allow</button>
                  <button name="decision" value="deny">Deny</button>
                </form>
                """);
        });

        app.MapPost("/oauth/authorize", async (HttpContext http, OAuthServer oauth, SignIn signIn) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            if (!Csrf.Valid(http, f["csrf"])) return Page("Expired", Error("This page expired.", "Go back to your app and connect again."), 400);
            var req = new AuthorizeRequest(f["client_id"].ToString(), f["redirect_uri"].ToString(), f["response_type"].ToString(),
                f["code_challenge"].ToString(), f["code_challenge_method"].ToString(), Blank(f["scope"]), Blank(f["state"]), Blank(f["resource"]));
            try
            {
                var client = await oauth.ValidateAuthorizeAsync(req, http.RequestAborted);
                var session = await signIn.GetSessionAsync(http.Request.Cookies[SessionCookie], http.RequestAborted);
                if (session is null) return Results.Redirect("/login");
                var sep = req.RedirectUri.Contains('?') ? "&" : "?";
                var state = req.State is null ? "" : "&state=" + Uri.EscapeDataString(req.State);
                if (f["decision"] != "allow")
                    return Results.Redirect($"{req.RedirectUri}{sep}error=access_denied{state}");
                var code = await oauth.IssueCodeAsync(session.Value.Session, client, req, http.RequestAborted);
                return Results.Redirect($"{req.RedirectUri}{sep}code={Uri.EscapeDataString(code)}{state}&iss={Uri.EscapeDataString(issuer)}");
            }
            catch (OAuthException ex) { return Page("Can't connect", Error("This app's sign-in request isn't valid.", ex.Message), 400); }
        });

        // ---------- token + revoke ----------
        app.MapPost("/oauth/token", async (HttpContext http, OAuthServer oauth) =>
        {
            Cors(http.Response);
            http.Response.Headers.CacheControl = "no-store";
            if (!http.Request.HasFormContentType) return OAuthError(new OAuthException("invalid_request", "Send application/x-www-form-urlencoded."));
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            try
            {
                var tokens = f["grant_type"].ToString() switch
                {
                    "authorization_code" => await oauth.ExchangeCodeAsync(f["client_id"], f["code"], f["redirect_uri"], f["code_verifier"], http.RequestAborted),
                    "refresh_token" => await oauth.RefreshAsync(f["client_id"], f["refresh_token"], http.RequestAborted),
                    _ => throw new OAuthException("unsupported_grant_type", "Use authorization_code or refresh_token."),
                };
                return Results.Json(tokens);
            }
            catch (OAuthException ex) { return OAuthError(ex); }
        }).RequireRateLimiting("auth");

        app.MapPost("/oauth/revoke", async (HttpContext http, OAuthServer oauth) =>
        {
            Cors(http.Response);
            if (http.Request.HasFormContentType) await oauth.RevokeAsync((await http.Request.ReadFormAsync(http.RequestAborted))["token"], http.RequestAborted);
            return Results.Ok();
        });

        // ---------- sign-in page ----------
        app.MapGet("/login", (HttpContext http, string? @return, string? error) =>
            LoginPage(http, opts, SafeReturn(@return), error is null ? null : new CmsException(ErrorCode.Unauthenticated, error)));

        app.MapPost("/login/email", async (HttpContext http, SignIn signIn) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var ret = SafeReturn(f["return"]);
            if (!Csrf.Valid(http, f["csrf"])) return LoginPage(http, opts, ret, Expired());
            var email = f["email"].ToString().Trim();
            if (!email.Contains('@')) return LoginPage(http, opts, ret, CmsException.Invalid("Enter your work email address."));
            var challenge = await signIn.StartEmailAsync(email, http.RequestAborted);
            return CodePage(http, "Check your email", $"If {email} has an account, we sent a 6-digit code. It expires in 10 minutes.",
                "/login/email/verify", challenge, ret, "Email code", null);
        }).RequireRateLimiting("auth");

        app.MapPost("/login/email/verify", async (HttpContext http, SignIn signIn) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var ret = SafeReturn(f["return"]);
            if (!Csrf.Valid(http, f["csrf"])) return LoginPage(http, opts, ret, Expired());
            try
            {
                var second = await signIn.VerifyEmailCodeAsync(f["challenge"].ToString(), f["code"].ToString(), http.RequestAborted);
                return CodePage(http, "Authenticator code", "Open your authenticator app and enter the current code. Lost it? Enter a recovery code instead.",
                    "/login/second-factor", second, ret, "Code", null);
            }
            catch (CmsException ex)
            {
                return CodePage(http, "Check your email", "Enter the 6-digit code from the email.", "/login/email/verify", f["challenge"].ToString(), ret, "Email code", ex);
            }
        }).RequireRateLimiting("auth");

        app.MapPost("/login/second-factor", async (HttpContext http, SignIn signIn) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var ret = SafeReturn(f["return"]);
            if (!Csrf.Valid(http, f["csrf"])) return LoginPage(http, opts, ret, Expired());
            try
            {
                var result = await signIn.VerifySecondFactorAsync(f["challenge"].ToString(), f["code"].ToString(), UserAgent(http), http.RequestAborted);
                SetSession(http, result);
                if (result.Notice is not null)
                    return Page("Signed in", $"<h1>Signed in</h1>{Notice(result.Notice)}<a class=\"btn\" href=\"/account\">Manage recovery codes</a><a class=\"btn\" href=\"{E(ret)}\">Continue</a>");
                return Results.Redirect(ret);
            }
            catch (CmsException ex)
            {
                return CodePage(http, "Authenticator code", "Enter the current code from your authenticator app, or a recovery code.",
                    "/login/second-factor", f["challenge"].ToString(), ret, "Code", ex);
            }
        }).RequireRateLimiting("auth");

        app.MapPost("/login/passkey/options", async (HttpContext http, SignIn signIn) =>
        {
            if (!CsrfHeader(http)) return JsonError(Expired());
            var (id, options) = await signIn.PasskeyOptionsAsync(null, http.RequestAborted);
            return Results.Json(new { challengeId = id, options });
        }).RequireRateLimiting("auth");

        app.MapPost("/login/passkey", async (HttpContext http, SignIn signIn) =>
        {
            if (!CsrfHeader(http)) return JsonError(Expired());
            var body = await Body(http);
            try
            {
                var result = await signIn.PasskeySignInAsync(body["challengeId"]?.ToString() ?? "", body["credential"] as JsonObject ?? [], UserAgent(http), http.RequestAborted);
                SetSession(http, result);
                return Results.Json(new { redirect = SafeReturn(body["return"]?.ToString()) });
            }
            catch (CmsException ex) { return JsonError(ex); }
        }).RequireRateLimiting("auth");

        app.MapGet("/login/sso/{key}", async (string key, string? @return, SsoSignIn sso, CancellationToken ct) =>
        {
            try { return Results.Redirect(await sso.StartAsync(key, SafeReturn(@return), ct)); }
            catch (CmsException ex) { return Page("Single sign-on", Error(ex.Message, ex.Fix), 404); }
        });

        app.MapGet("/login/sso/{key}/callback", async (HttpContext http, string key, SsoSignIn sso) =>
        {
            var q = http.Request.Query;
            try
            {
                var (result, ret) = await sso.CallbackAsync(key, q["state"], q["code"], q["error"], UserAgent(http), http.RequestAborted);
                SetSession(http, result);
                return Results.Redirect(SafeReturn(ret));
            }
            catch (CmsException ex) { return LoginPage(http, opts, "/account", ex); }
            catch (HttpRequestException) { return LoginPage(http, opts, "/account", new CmsException(ErrorCode.Unauthenticated, "Couldn't reach the identity provider.", "Try again shortly.")); }
        });

        app.MapPost("/logout", async (HttpContext http, SignIn signIn) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            if (Csrf.Valid(http, f["csrf"])) await signIn.SignOutAsync(http.Request.Cookies[SessionCookie], http.RequestAborted);
            http.Response.Cookies.Delete(SessionCookie);
            return Results.Redirect("/login");
        });

        // ---------- step-up ----------
        app.MapGet("/step-up", async (HttpContext http, string? @return, SignIn signIn, Enrolment enrol) =>
        {
            var cookie = http.Request.Cookies[SessionCookie];
            var session = await signIn.GetSessionAsync(cookie, http.RequestAborted);
            if (session is null) return Results.Redirect("/login?return=" + Uri.EscapeDataString("/step-up"));
            var factors = await enrol.ListFactorsAsync(cookie!, http.RequestAborted);
            return StepUpPage(http, factors, SafeReturn(@return ?? "/account"), null, session.Value.User.Email);
        });

        app.MapPost("/step-up/totp", async (HttpContext http, SignIn signIn, Enrolment enrol) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var cookie = http.Request.Cookies[SessionCookie] ?? "";
            var ret = SafeReturn(f["return"]);
            try
            {
                if (!Csrf.Valid(http, f["csrf"])) throw Expired();
                await signIn.StepUpWithTotpAsync(cookie, f["code"].ToString(), http.RequestAborted);
                return StepUpDone(ret);
            }
            catch (CmsException ex)
            {
                var factors = await enrol.ListFactorsAsync(cookie, http.RequestAborted);
                return StepUpPage(http, factors, ret, ex, null);
            }
        }).RequireRateLimiting("auth");

        app.MapPost("/step-up/passkey/options", async (HttpContext http, SignIn signIn) =>
        {
            if (!CsrfHeader(http)) return JsonError(Expired());
            var session = await signIn.GetSessionAsync(http.Request.Cookies[SessionCookie], http.RequestAborted);
            if (session is null) return JsonError(new CmsException(ErrorCode.Unauthenticated, "Sign in again."));
            var (id, options) = await signIn.PasskeyOptionsAsync(session.Value.User.Id, http.RequestAborted);
            return Results.Json(new { challengeId = id, options });
        });

        app.MapPost("/step-up/passkey", async (HttpContext http, SignIn signIn) =>
        {
            if (!CsrfHeader(http)) return JsonError(Expired());
            var body = await Body(http);
            try
            {
                await signIn.StepUpWithPasskeyAsync(http.Request.Cookies[SessionCookie] ?? "", body["challengeId"]?.ToString() ?? "", body["credential"] as JsonObject ?? [], http.RequestAborted);
                return Results.Json(new { redirect = "/step-up/done?return=" + Uri.EscapeDataString(SafeReturn(body["return"]?.ToString())) });
            }
            catch (CmsException ex) { return JsonError(ex); }
        }).RequireRateLimiting("auth");

        app.MapGet("/step-up/done", (string? @return) => StepUpDone(SafeReturn(@return)));

        // ---------- enrolment (invite link) ----------
        app.MapGet("/enrol", async (HttpContext http, string token, Enrolment enrol) =>
        {
            try
            {
                var (user, factors) = await enrol.OpenInviteAsync(token, http.RequestAborted);
                return EnrolPage(http, token, user.Email, factors, null);
            }
            catch (CmsException ex) { return Page("Invite", Error(ex.Message, ex.Fix), 400); }
        });

        app.MapPost("/enrol/passkey/options", async (HttpContext http, Enrolment enrol) =>
        {
            if (!CsrfHeader(http)) return JsonError(Expired());
            var body = await Body(http);
            try
            {
                var (id, options) = await enrol.BeginPasskeyAsync(Subject(http, body["token"]?.ToString()), http.RequestAborted);
                return Results.Json(new { challengeId = id, options });
            }
            catch (CmsException ex) { return JsonError(ex); }
        });

        app.MapPost("/enrol/passkey", async (HttpContext http, Enrolment enrol) =>
        {
            if (!CsrfHeader(http)) return JsonError(Expired());
            var body = await Body(http);
            var token = body["token"]?.ToString();
            try
            {
                await enrol.FinishPasskeyAsync(Subject(http, token), body["challengeId"]?.ToString() ?? "", body["credential"] as JsonObject ?? [], body["name"]?.ToString(), http.RequestAborted);
                return Results.Json(new { redirect = token is null ? "/account" : "/enrol?token=" + Uri.EscapeDataString(token) });
            }
            catch (CmsException ex) { return JsonError(ex); }
        });

        app.MapPost("/enrol/totp", async (HttpContext http, Enrolment enrol) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var token = Blank(f["token"]);
            try
            {
                if (!Csrf.Valid(http, f["csrf"])) throw Expired();
                var setup = await enrol.BeginTotpAsync(Subject(http, token), http.RequestAborted);
                return TotpPage(http, token, setup, null);
            }
            catch (CmsException ex) { return Page("Authenticator app", Error(ex.Message, ex.Fix) + Back(token), 400); }
        });

        app.MapPost("/enrol/totp/confirm", async (HttpContext http, Enrolment enrol) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var token = Blank(f["token"]);
            try
            {
                if (!Csrf.Valid(http, f["csrf"])) throw Expired();
                await enrol.ConfirmTotpAsync(Subject(http, token), f["code"].ToString(), http.RequestAborted);
                return Results.Redirect(token is null ? "/account" : "/enrol?token=" + Uri.EscapeDataString(token));
            }
            catch (CmsException ex)
            {
                return TotpPage(http, token, new TotpSetup(f["secret"].ToString(), "", ""), ex);
            }
        }).RequireRateLimiting("auth");

        app.MapPost("/enrol/complete", async (HttpContext http, Enrolment enrol) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            var token = f["token"].ToString();
            try
            {
                if (!Csrf.Valid(http, f["csrf"])) throw Expired();
                var done = await enrol.CompleteInviteAsync(token, UserAgent(http), http.RequestAborted);
                SetSession(http, done.Session);
                return RecoveryCodesPage(done.RecoveryCodes, "You're all set");
            }
            catch (CmsException ex) { return Page("Invite", Error(ex.Message, ex.Fix) + Back(token), 400); }
        });

        // ---------- account ----------
        app.MapGet("/account", async (HttpContext http, SignIn signIn, Enrolment enrol, string? done) =>
        {
            var cookie = http.Request.Cookies[SessionCookie];
            var session = await signIn.GetSessionAsync(cookie, http.RequestAborted);
            if (session is null) return Results.Redirect("/login?return=/account");
            var f = await enrol.ListFactorsAsync(cookie!, http.RequestAborted);
            var csrf = Csrf.Ensure(http);
            var passkeys = string.Join("", f.Passkeys.Select(p => $"""
                <li><span>{E(p.Name)}<br><span class="mut">{(p.Synced ? "synced" : "device-bound")} · added {p.CreatedAt:yyyy-MM-dd}{(p.LastUsedAt is { } u ? $" · used {u:yyyy-MM-dd}" : "")}</span></span>
                <form method="post" action="/account/passkeys/remove">{Hidden("csrf", csrf)}{Hidden("id", p.Id)}<button>Remove</button></form></li>
                """));
            return Page("Your account", $"""
                <h1>{E(session.Value.User.Name)}</h1>
                <p class="sub">{E(session.Value.User.Email)} · signed in with {E(session.Value.Session.Method)} until {session.Value.Session.ExpiresAt:HH:mm} UTC</p>
                {Notice(done)}
                <div id="jserr" class="err" hidden></div>
                <h2 style="font-size:16px">Passkeys</h2>
                <ul class="list">{(passkeys.Length == 0 ? "<li class=\"mut\">None yet.</li>" : passkeys)}</ul>
                <input type="text" id="pkname" placeholder="Name, e.g. Work laptop" aria-label="Passkey name">
                <button class="primary" data-pk="create" data-options="/enrol/passkey/options" data-finish="/enrol/passkey">Add a passkey</button>
                <h2 style="font-size:16px;margin-top:24px">Authenticator app</h2>
                <p class="mut">{(f.Totp ? "Set up. Replacing it needs a recent confirmation." : "Not set up.")}</p>
                <form method="post" action="/enrol/totp">{Hidden("csrf", csrf)}<button>{(f.Totp ? "Replace authenticator" : "Set up authenticator")}</button></form>
                <h2 style="font-size:16px;margin-top:24px">Recovery codes</h2>
                <p class="mut">{f.RecoveryCodesLeft} of 10 left.</p>
                <form method="post" action="/account/recovery-codes">{Hidden("csrf", csrf)}<button>Generate new codes</button></form>
                <form method="post" action="/logout" style="margin-top:24px">{Hidden("csrf", csrf)}<button>Sign out</button></form>
                """);
        });

        app.MapPost("/account/recovery-codes", async (HttpContext http, Enrolment enrol) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            try
            {
                if (!Csrf.Valid(http, f["csrf"])) throw Expired();
                return RecoveryCodesPage(await enrol.RegenerateRecoveryCodesAsync(http.Request.Cookies[SessionCookie] ?? "", http.RequestAborted), "New recovery codes");
            }
            catch (CmsException ex) when (ex.Code == ErrorCode.StepUpRequired) { return Results.Redirect("/step-up?return=/account"); }
            catch (CmsException ex) { return Page("Recovery codes", Error(ex.Message, ex.Fix) + "<a class=\"btn\" href=\"/account\">Back</a>", 400); }
        });

        app.MapPost("/account/passkeys/remove", async (HttpContext http, Enrolment enrol) =>
        {
            var f = await http.Request.ReadFormAsync(http.RequestAborted);
            try
            {
                if (!Csrf.Valid(http, f["csrf"])) throw Expired();
                await enrol.RemovePasskeyAsync(http.Request.Cookies[SessionCookie] ?? "", f["id"].ToString(), http.RequestAborted);
                return Results.Redirect("/account?done=" + Uri.EscapeDataString("Passkey removed."));
            }
            catch (CmsException ex) when (ex.Code == ErrorCode.StepUpRequired) { return Results.Redirect("/step-up?return=/account"); }
            catch (CmsException ex) { return Page("Passkeys", Error(ex.Message, ex.Fix) + "<a class=\"btn\" href=\"/account\">Back</a>", 400); }
        });
    }

    // ---------- pages ----------

    private static IResult LoginPage(HttpContext http, AuthOptions opts, string ret, CmsException? error)
    {
        var csrf = Csrf.Ensure(http);
        var sso = string.Join("", opts.Sso.Select(p => $"""<a class="btn" href="/login/sso/{E(p.Key)}?return={Uri.EscapeDataString(ret)}">Continue with {E(p.Name)}</a>"""));
        return Page("Sign in", $"""
            <h1>Sign in to {E(opts.ProductName)}</h1>
            <p class="sub">No passwords: use a passkey, your organisation's sign-in, or an emailed code plus your authenticator app.</p>
            {Error(error?.Message, error?.Fix)}<div id="jserr" class="err" hidden></div>
            <button class="primary" data-pk="get" data-options="/login/passkey/options" data-finish="/login/passkey" data-return="{E(ret)}">Sign in with a passkey</button>
            {sso}
            <div class="or">or</div>
            <form method="post" action="/login/email">{Hidden("csrf", csrf)}{Hidden("return", ret)}
              <label for="email">Work email</label><input type="email" id="email" name="email" autocomplete="username webauthn" required>
              <button>Email me a code</button></form>
            """, error is null ? 200 : 400);
    }

    private static IResult CodePage(HttpContext http, string title, string text, string action, string challenge, string ret, string label, CmsException? error) =>
        Page(title, $"""
            <h1>{E(title)}</h1><p class="sub">{E(text)}</p>{Error(error?.Message, error?.Fix)}
            <form method="post" action="{action}">{Hidden("csrf", Csrf.Ensure(http))}{Hidden("challenge", challenge)}{Hidden("return", ret)}
              <label for="code">{E(label)}</label><input type="text" class="code" id="code" name="code" inputmode="text" autocomplete="one-time-code" maxlength="9" required autofocus>
              <button class="primary">Continue</button></form>
            <a class="btn" href="/login?return={Uri.EscapeDataString(ret)}">Start again</a>
            """, error is null ? 200 : 400);

    private static IResult StepUpPage(HttpContext http, Factors factors, string ret, CmsException? error, string? email)
    {
        var csrf = Csrf.Ensure(http);
        return Page("Confirm it's you", $"""
            <h1>Confirm it's you</h1>
            <p class="sub">Publishing, rollback, emergency actions and admin changes need a fresh check. It lasts 15 minutes.{(email is null ? "" : $" Signed in as {E(email)}.")}</p>
            {Error(error?.Message, error?.Fix)}<div id="jserr" class="err" hidden></div>
            {(factors.Passkeys.Count > 0 ? $"""<button class="primary" data-pk="get" data-options="/step-up/passkey/options" data-finish="/step-up/passkey" data-return="{E(ret)}">Use my passkey</button>""" : "")}
            {(factors.Totp ? $"""
              {(factors.Passkeys.Count > 0 ? "<div class=\"or\">or</div>" : "")}
              <form method="post" action="/step-up/totp">{Hidden("csrf", csrf)}{Hidden("return", ret)}
                <label for="code">Authenticator code</label><input type="text" class="code" id="code" name="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" required>
                <button{(factors.Passkeys.Count > 0 ? "" : " class=\"primary\"")}>Confirm</button></form>
              """ : "")}
            {(factors.Passkeys.Count == 0 && !factors.Totp ? "<p>You signed in with single sign-on. Sign in again to confirm.</p><a class=\"btn\" href=\"/login?return=/step-up\">Sign in again</a>" : "")}
            """, error is null ? 200 : 400);
    }

    private static IResult StepUpDone(string ret) => ret == "/account" || ret.StartsWith("/step-up", StringComparison.Ordinal)
        ? Page("Confirmed", "<h1>Confirmed</h1><p class=\"sub\">You can go back to your assistant and try again. This lasts 15 minutes.</p><a class=\"btn\" href=\"/account\">Your account</a>")
        : Results.Redirect(ret);

    private static IResult EnrolPage(HttpContext http, string token, string email, Factors f, CmsException? error)
    {
        var csrf = Csrf.Ensure(http);
        var ready = f.Passkeys.Count > 0 || f.Totp;
        return Page("Set up sign-in", $"""
            <h1>Welcome</h1>
            <p class="sub">Set up how <strong>{E(email)}</strong> signs in. There is no password. A passkey is easiest; an authenticator app works too.</p>
            {Error(error?.Message, error?.Fix)}<div id="jserr" class="err" hidden></div>
            {(f.Passkeys.Count > 0 ? Notice($"Passkey added ({f.Passkeys.Count}).") : "")}
            {(f.Totp ? Notice("Authenticator app set up.") : "")}
            <input type="text" id="pkname" placeholder="Name, e.g. Work laptop" aria-label="Passkey name">
            <button class="{(ready ? "" : "primary")}" data-pk="create" data-options="/enrol/passkey/options" data-finish="/enrol/passkey" data-token="{E(token)}">{(f.Passkeys.Count > 0 ? "Add another passkey" : "Create a passkey")}</button>
            <form method="post" action="/enrol/totp">{Hidden("csrf", csrf)}{Hidden("token", token)}<button>{(f.Totp ? "Replace authenticator app" : "Use an authenticator app")}</button></form>
            {(ready ? $"""<form method="post" action="/enrol/complete">{Hidden("csrf", csrf)}{Hidden("token", token)}<button class="primary">Finish and get recovery codes</button></form>""" : "")}
            """);
    }

    private static IResult TotpPage(HttpContext http, string? token, TotpSetup setup, CmsException? error) => Page("Authenticator app", $"""
        <h1>Scan with your authenticator app</h1>
        <p class="sub">Microsoft Authenticator, Google Authenticator, 1Password and others work. Then enter the 6-digit code it shows.</p>
        {Error(error?.Message, error?.Fix)}
        {(setup.QrSvg.Length > 0 ? $"<div class=\"qr\">{setup.QrSvg}</div><p class=\"mut\" style=\"text-align:center\">Can't scan? Key: <code>{E(setup.Secret)}</code></p>" : "<p class=\"mut\">Use the code from the app you just set up.</p>")}
        <form method="post" action="/enrol/totp/confirm">{Hidden("csrf", Csrf.Ensure(http))}{Hidden("token", token)}{Hidden("secret", setup.Secret)}
          <label for="code">Code</label><input type="text" class="code" id="code" name="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" required autofocus>
          <button class="primary">Confirm</button></form>
        {Back(token)}
        """, error is null ? 200 : 400);

    private static IResult RecoveryCodesPage(IReadOnlyList<string> codes, string title) => Page(title, $"""
        <h1>{E(title)}</h1>
        <p class="sub">Save these recovery codes somewhere safe (a password manager). Each works once if you lose your passkey or phone. They won't be shown again.</p>
        <div class="codes">{string.Join("<br>", codes.Select(E))}</div>
        <a class="btn" href="/account">Continue</a>
        """);

    private static string Back(string? token) =>
        $"""<a class="btn" href="{(token is null ? "/account" : "/enrol?token=" + Uri.EscapeDataString(token))}">Back</a>""";

    // ---------- helpers ----------

    private sealed record OAuthClientInfo(LiteCMS.Core.OAuthClient Client);

    private static void SetSession(HttpContext http, SessionResult r) =>
        http.Response.Cookies.Append(SessionCookie, r.CookieValue, new CookieOptions
        {
            HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Lax, Path = "/", Expires = r.Session.ExpiresAt,
        });

    private static Enrolment.Subject Subject(HttpContext http, string? token) =>
        !string.IsNullOrEmpty(token) ? Enrolment.Subject.Invite(token) : Enrolment.Subject.Session(http.Request.Cookies[SessionCookie] ?? "");

    /// <summary>Only same-site relative paths, so the login page can't be used as an open redirect.</summary>
    public static string SafeReturn(string? ret) =>
        !string.IsNullOrEmpty(ret) && ret.StartsWith('/') && !ret.StartsWith("//", StringComparison.Ordinal) && !ret.StartsWith("/\\", StringComparison.Ordinal) && !ret.Contains("://")
            ? ret : "/account";

    private static string? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;
    private static string? UserAgent(HttpContext http) => http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua[..Math.Min(ua.Length, 200)] : null;
    private static bool CsrfHeader(HttpContext http) => Csrf.Valid(http, http.Request.Headers[Csrf.Header]);
    private static CmsException Expired() => new(ErrorCode.Unauthenticated, "This page expired.", "Reload it and try again.");

    private static async Task<JsonObject> Body(HttpContext http)
    {
        try { return await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    private static IResult JsonError(CmsException ex) =>
        Results.Json(new { error = ex.Message, fix = ex.Fix }, statusCode: ex.Code is ErrorCode.Unauthenticated or ErrorCode.StepUpRequired ? 401 : 400);

    private static IResult OAuthError(OAuthException ex) =>
        Results.Json(new { error = ex.Error, error_description = ex.Message }, statusCode: ex.Status);

    private static void Cors(HttpResponse r) => r.Headers.AccessControlAllowOrigin = "*";
}
