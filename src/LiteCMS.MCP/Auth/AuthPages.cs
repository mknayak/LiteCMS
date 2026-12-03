using System.Net;
using System.Text;

namespace LiteCMS.MCP.Auth;

/// <summary>Server-rendered sign-in pages. Small, dependency-free, no external scripts or fonts.</summary>
public static class AuthPages
{
    public static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    public static IResult Page(string title, string body, int status = 200) =>
        Results.Content(Layout(title, body), "text/html; charset=utf-8", Encoding.UTF8, status);

    public static string Error(string? message, string? fix = null) => message is null ? "" :
        $"""<div class="err" role="alert"><strong>{E(message)}</strong>{(fix is null ? "" : $"<br>{E(fix)}")}</div>""";

    public static string Notice(string? message) => message is null ? "" : $"""<div class="ok" role="status">{E(message)}</div>""";

    public static string Hidden(string name, string? value) => $"""<input type="hidden" name="{name}" value="{E(value)}">""";

    public static string Layout(string title, string body) => $$$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="robots" content="noindex"><title>{{{E(title)}}} · LiteCMS</title>
        <style>
          :root{color-scheme:light dark;--fg:#1b1f24;--mut:#5b6470;--bg:#f6f7f9;--card:#fff;--line:#d9dde3;--acc:#2f5bea;--err:#b42318;--ok:#067647}
          @media (prefers-color-scheme:dark){:root{--fg:#e7e9ec;--mut:#9aa3ae;--bg:#111317;--card:#1a1d22;--line:#2c3138;--acc:#7c9cff;--err:#ff8a80;--ok:#6fd39a}}
          *{box-sizing:border-box}body{margin:0;font:15px/1.5 system-ui,-apple-system,"Segoe UI",sans-serif;background:var(--bg);color:var(--fg)}
          main{max-width:420px;margin:8vh auto;padding:0 16px}.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:28px}
          h1{font-size:20px;margin:0 0 4px}p.sub{color:var(--mut);margin:0 0 20px}label{display:block;font-weight:600;margin:14px 0 6px}
          input[type=email],input[type=text]{width:100%;padding:10px 12px;border:1px solid var(--line);border-radius:8px;background:transparent;color:inherit;font:inherit}
          input.code{letter-spacing:.3em;font-size:20px;text-align:center}
          button,.btn{display:block;width:100%;margin-top:14px;padding:10px 14px;border-radius:8px;border:1px solid var(--line);background:transparent;color:inherit;font:inherit;font-weight:600;cursor:pointer;text-align:center;text-decoration:none}
          button.primary{background:var(--acc);border-color:var(--acc);color:#fff}.or{display:flex;align-items:center;gap:10px;color:var(--mut);margin:18px 0 4px;font-size:13px}
          .or:before,.or:after{content:"";flex:1;border-top:1px solid var(--line)}.err{color:var(--err);border:1px solid var(--err);border-radius:8px;padding:10px 12px;margin-bottom:14px}
          .ok{color:var(--ok);border:1px solid var(--ok);border-radius:8px;padding:10px 12px;margin-bottom:14px}.mut{color:var(--mut);font-size:13px}
          .codes{font:16px/1.9 ui-monospace,Menlo,monospace;columns:2;background:var(--bg);border-radius:8px;padding:12px 16px}
          .qr{background:#fff;padding:12px;border-radius:8px;width:220px;margin:12px auto}.qr svg{width:100%;height:auto;display:block}
          ul.list{padding:0;list-style:none}ul.list li{display:flex;justify-content:space-between;gap:8px;border-bottom:1px solid var(--line);padding:8px 0}
          ul.list form{margin:0}ul.list button{margin:0;width:auto;padding:4px 10px;font-size:13px}code{font-size:13px}
        </style></head>
        <body><main><div class="card">{{{body}}}</div><p class="mut" style="text-align:center">LiteCMS · passwordless sign-in</p></main>
        <script>{{{Script}}}</script></body></html>
        """;

    /// <summary>WebAuthn helpers: JSON options from the server ⇄ browser credential API. CSRF header on every POST.</summary>
    private const string Script = """
        const b64u = { dec: s => Uint8Array.from(atob(s.replace(/-/g,'+').replace(/_/g,'/') + '==='.slice((s.length+3)%4)), c => c.charCodeAt(0)).buffer,
                       enc: b => btoa(String.fromCharCode(...new Uint8Array(b))).replace(/\+/g,'-').replace(/\//g,'_').replace(/=+$/,'') };
        const csrf = () => (document.cookie.split('; ').find(c => c.startsWith('lc_csrf=')) || '').slice(8);
        async function post(url, body) {
          const r = await fetch(url, { method:'POST', headers:{'content-type':'application/json','X-LiteCMS-CSRF':csrf()}, body: JSON.stringify(body), credentials:'same-origin' });
          const j = await r.json().catch(() => ({ error: 'Unexpected response' }));
          if (!r.ok) throw new Error(j.error + (j.fix ? ' ' + j.fix : ''));
          return j;
        }
        function showError(m) { let el = document.getElementById('jserr'); if (el) { el.textContent = m; el.hidden = false; } }
        async function passkeyCreate(optionsUrl, finishUrl, extra) {
          try {
            if (!window.PublicKeyCredential) throw new Error('This browser does not support passkeys. Use an authenticator app instead.');
            const { challengeId, options: o } = await post(optionsUrl, extra);
            o.challenge = b64u.dec(o.challenge); o.user.id = b64u.dec(o.user.id);
            o.excludeCredentials = (o.excludeCredentials || []).map(c => ({ ...c, id: b64u.dec(c.id) }));
            const c = await navigator.credentials.create({ publicKey: o });
            const name = (document.getElementById('pkname') || {}).value;
            const res = await post(finishUrl, { ...extra, challengeId, name, credential: { id: c.id, type: c.type,
              response: { clientDataJSON: b64u.enc(c.response.clientDataJSON), attestationObject: b64u.enc(c.response.attestationObject) } } });
            location.href = res.redirect || location.href;
          } catch (e) { showError(e.name === 'NotAllowedError' ? 'The passkey prompt was cancelled.' : e.message); }
        }
        async function passkeyGet(optionsUrl, finishUrl, extra) {
          try {
            if (!window.PublicKeyCredential) throw new Error('This browser does not support passkeys.');
            const { challengeId, options: o } = await post(optionsUrl, extra);
            o.challenge = b64u.dec(o.challenge);
            o.allowCredentials = (o.allowCredentials || []).map(c => ({ ...c, id: b64u.dec(c.id) }));
            const c = await navigator.credentials.get({ publicKey: o });
            const res = await post(finishUrl, { ...extra, challengeId, credential: { id: c.id, type: c.type, response: {
              clientDataJSON: b64u.enc(c.response.clientDataJSON), authenticatorData: b64u.enc(c.response.authenticatorData), signature: b64u.enc(c.response.signature) } } });
            location.href = res.redirect;
          } catch (e) { showError(e.name === 'NotAllowedError' ? 'The passkey prompt was cancelled.' : e.message); }
        }
        document.querySelectorAll('[data-pk]').forEach(b => b.addEventListener('click', () => {
          const extra = {}; if (b.dataset.return) extra.return = b.dataset.return; if (b.dataset.token) extra.token = b.dataset.token;
          (b.dataset.pk === 'create' ? passkeyCreate : passkeyGet)(b.dataset.options, b.dataset.finish, extra);
        }));
        document.querySelectorAll('form[method=post]').forEach(f => { if (!f.querySelector('[name=csrf]')) { const i = document.createElement('input'); i.type='hidden'; i.name='csrf'; i.value=csrf(); f.appendChild(i); } });
        """;
}
