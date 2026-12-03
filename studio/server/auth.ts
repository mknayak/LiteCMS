import { createHash, randomBytes } from "node:crypto";
import { config, serverUrl } from "./config.js";
import { decrypt, encrypt } from "./crypto.js";
import { clients } from "./store.js";

/**
 * Studio as an OAuth 2.1 public client of LiteCMS: dynamic client registration, authorization code + PKCE (S256),
 * refresh-token rotation. Tokens stay on the Studio server (encrypted in memory), never in the browser.
 * Access tokens last 30 minutes and are refreshed on demand; refresh stops 24 hours after sign-in, then the user signs in again.
 */
type Metadata = { issuer: string; authorization_endpoint: string; token_endpoint: string; registration_endpoint: string; revocation_endpoint?: string };
type TokenResponse = { access_token: string; refresh_token: string; expires_in: number };

export class SignInExpired extends Error {
  constructor() { super("Your LiteCMS sign-in has ended. Sign in again."); }
}

let metadata: Promise<Metadata> | undefined;
const issuer = () => new URL(config.mcpUrl).origin;
export const redirectUri = () => `${config.publicUrl}/api/oauth/callback`;
export const stepUpUrl = () => `${issuer()}/step-up`;

async function meta(): Promise<Metadata> {
  metadata ??= fetch(serverUrl(`${issuer()}/.well-known/oauth-authorization-server`)).then(async (r) => {
    if (!r.ok) throw new Error(`LiteCMS at ${issuer()} has no OAuth metadata (HTTP ${r.status}). Is it the sign-on build?`);
    return (await r.json()) as Metadata;
  }).catch((e) => { metadata = undefined; throw e; });
  return metadata;
}

/** Registers Studio once per LiteCMS issuer and redirect URI (RFC 7591); the client id is kept in Studio's store. */
async function clientId(): Promise<string> {
  const key = `${issuer()}|${redirectUri()}`;
  const known = clients.get(key);
  if (known) return known;
  const m = await meta();
  const r = await fetch(serverUrl(m.registration_endpoint), {
    method: "POST", headers: { "content-type": "application/json" },
    body: JSON.stringify({ client_name: "LiteCMS Studio", redirect_uris: [redirectUri()], grant_types: ["authorization_code", "refresh_token"], token_endpoint_auth_method: "none" }),
  });
  if (!r.ok) throw new Error(`LiteCMS refused client registration: ${await r.text()}`);
  const id = ((await r.json()) as { client_id: string }).client_id;
  clients.set(key, id);
  return id;
}

const b64url = (b: Buffer) => b.toString("base64url");

/** Pending sign-ins, keyed by state. Short-lived and bound to the browser that started them. */
const pending = new Map<string, { verifier: string; browser: string; at: number }>();

export async function startSignIn(browser: string): Promise<string> {
  const m = await meta();
  const state = b64url(randomBytes(24));
  const verifier = b64url(randomBytes(48));
  pending.set(state, { verifier, browser, at: Date.now() });
  for (const [k, v] of pending) if (Date.now() - v.at > 10 * 60_000) pending.delete(k);
  const q = new URLSearchParams({
    response_type: "code", client_id: await clientId(), redirect_uri: redirectUri(), scope: "litecms", state,
    code_challenge: b64url(createHash("sha256").update(verifier).digest()), code_challenge_method: "S256", resource: config.mcpUrl,
  });
  return `${m.authorization_endpoint}?${q}`;
}

export async function finishSignIn(browser: string, state: string, code: string): Promise<Credential> {
  const p = pending.get(state);
  pending.delete(state);
  if (!p || p.browser !== browser || Date.now() - p.at > 10 * 60_000) throw new Error("This sign-in expired. Start again.");
  const tokens = await tokenRequest({ grant_type: "authorization_code", code, redirect_uri: redirectUri(), code_verifier: p.verifier, client_id: await clientId() });
  return new Credential(tokens);
}

async function tokenRequest(form: Record<string, string>): Promise<TokenResponse> {
  const r = await fetch(serverUrl((await meta()).token_endpoint), { method: "POST", headers: { "content-type": "application/x-www-form-urlencoded" }, body: new URLSearchParams(form) });
  const body = (await r.json().catch(() => ({}))) as TokenResponse & { error?: string; error_description?: string };
  if (!r.ok) {
    if (body.error === "invalid_grant") throw new SignInExpired();
    throw new Error(body.error_description ?? `Token request failed (HTTP ${r.status}).`);
  }
  return body;
}

export interface TokenSource {
  token(forceRefresh?: boolean): Promise<string>;
}

/** A static API key (development fallback when STUDIO_ALLOW_API_KEY=true). */
export class ApiKeySource implements TokenSource {
  private readonly enc: string;
  constructor(key: string) { this.enc = encrypt(key); }
  async token() { return decrypt(this.enc); }
}

/** OAuth tokens for one signed-in user, refreshed when they are about to expire. One refresh at a time. */
export class Credential implements TokenSource {
  private access: string;
  private refresh: string;
  private expiresAt: number;
  private refreshing?: Promise<void>;
  expired = false;

  constructor(t: TokenResponse) {
    this.access = encrypt(t.access_token);
    this.refresh = encrypt(t.refresh_token);
    this.expiresAt = Date.now() + t.expires_in * 1000;
  }

  async token(forceRefresh = false): Promise<string> {
    if (this.expired) throw new SignInExpired();
    if (forceRefresh || Date.now() > this.expiresAt - 60_000) {
      this.refreshing ??= this.doRefresh().finally(() => { this.refreshing = undefined; });
      await this.refreshing;
    }
    return decrypt(this.access);
  }

  private async doRefresh() {
    try {
      const t = await tokenRequest({ grant_type: "refresh_token", refresh_token: decrypt(this.refresh), client_id: await clientId() });
      this.access = encrypt(t.access_token);
      this.refresh = encrypt(t.refresh_token);
      this.expiresAt = Date.now() + t.expires_in * 1000;
    } catch (e) {
      if (e instanceof SignInExpired) this.expired = true;
      throw e;
    }
  }

  async revoke() {
    const m = await meta().catch(() => undefined);
    if (!m?.revocation_endpoint) return;
    await fetch(serverUrl(m.revocation_endpoint), { method: "POST", headers: { "content-type": "application/x-www-form-urlencoded" },
      body: new URLSearchParams({ token: decrypt(this.refresh) }) }).catch(() => {});
    this.expired = true;
  }
}
