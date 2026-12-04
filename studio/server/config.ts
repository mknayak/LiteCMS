import { existsSync, readFileSync } from "node:fs";
import { resolve } from "node:path";

// Minimal .env loader (no dependency): KEY=VALUE lines, # comments.
const envFile = resolve(process.cwd(), ".env");
if (existsSync(envFile)) {
  for (const line of readFileSync(envFile, "utf8").split(/\r?\n/)) {
    const m = line.match(/^\s*([A-Z0-9_]+)\s*=\s*(.*)\s*$/);
    if (m && process.env[m[1]] === undefined) process.env[m[1]] = m[2].replace(/^["']|["']$/g, "");
  }
}

function num(name: string, fallback: number): number {
  const v = Number(process.env[name]);
  return Number.isFinite(v) && v > 0 ? v : fallback;
}

export const config = {
  /** LiteCMS as browsers reach it: sign-in, step-up and preview links, and the token audience. */
  mcpUrl: process.env.LITECMS_MCP_URL ?? "http://localhost:5080/mcp",
  /**
   * Optional: where Studio's own server reaches LiteCMS when that differs from the browser address,
   * e.g. http://mcp:5080 inside Docker Compose. Only the origin is used; paths stay the same.
   */
  internalUrl: (process.env.LITECMS_INTERNAL_URL ?? "").replace(/\/$/, ""),
  secret: process.env.STUDIO_SECRET ?? "",
  port: num("PORT", 5090),
  model: process.env.STUDIO_MODEL ?? "claude-sonnet-5-5",
  maxTurns: num("STUDIO_MAX_TURNS", 40),
  taskBudgetUsd: num("STUDIO_TASK_BUDGET_USD", 2),
  /** The application's Anthropic key; an Admin can also set (and override) it in Studio's Admin settings. */
  appKey: (process.env.STUDIO_ANTHROPIC_API_KEY ?? "").trim(),
  /** Default monthly allowance per user, in billing-weighted tokens. Admins can change it and set per-user allowances. */
  monthlyTokens: num("STUDIO_MONTHLY_TOKENS", 1_000_000),
  dataDir: resolve(process.cwd(), process.env.STUDIO_DATA ?? "data"),
  webDist: resolve(process.cwd(), "dist/web"),
  /** Where browsers reach Studio (the OAuth redirect goes to <publicUrl>/api/oauth/callback). In dev with Vite: http://localhost:5173. */
  publicUrl: (process.env.STUDIO_PUBLIC_URL ?? `http://localhost:${num("PORT", 5090)}`).replace(/\/$/, ""),
  /** Development fallback: sign in by pasting a personal API key (LiteCMS must allow personal keys too). */
  allowApiKey: /^(1|true|yes)$/i.test(process.env.STUDIO_ALLOW_API_KEY ?? ""),
  /** Sessions end after this much inactivity (and always when the LiteCMS sign-in ends, 24 hours after login). */
  sessionIdleMs: 12 * 60 * 60 * 1000,
};

/** Rewrites a LiteCMS URL (from config or OAuth metadata) to the address Studio's server should call. */
export function serverUrl(url: string | URL): string {
  const u = String(url);
  if (!config.internalUrl) return u;
  const pub = new URL(config.mcpUrl).origin;
  return u.startsWith(pub) ? new URL(config.internalUrl).origin + u.slice(pub.length) : u;
}

if (config.internalUrl && !/^https?:\/\/[^/]+/.test(config.internalUrl)) {
  console.error("LITECMS_INTERNAL_URL must be an http(s) origin, e.g. http://mcp:5080.");
  process.exit(1);
}

if (config.secret.length < 24) {
  console.error("STUDIO_SECRET must be set to a long random string (24+ characters). See .env.example.");
  process.exit(1);
}
