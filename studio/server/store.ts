import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { config } from "./config.js";
import { decrypt, encrypt, mask } from "./crypto.js";

/**
 * Studio's own small store (never the CMS database): the application's Anthropic key (encrypted, set by a global Admin),
 * token usage and monthly allowances per user, and each user's last chat per page (so switching pages starts fresh
 * without losing the old conversation; nothing saved is sent to the model unless the user continues it).
 * Older per-site and per-user keys are still read as a fallback when no application key is set.
 */
type KeyRecord = { enc: string; hint: string; setBy: string; at: string };
export type Usage = { input: number; output: number; cacheWrite: number; cacheRead: number; tokens: number };
export type ChatLine = { kind: "user" | "assistant" | "tool" | "info"; text: string; ok?: boolean };
export type SavedChat = { site: string; item: string | null; title: string; updatedAt: string; lines: ChatLine[] };
type Data = {
  appKey?: KeyRecord;
  siteKeys: Record<string, KeyRecord>;
  userKeys: Record<string, { enc: string; hint: string; at: string }>;
  /** OAuth client ids Studio registered with LiteCMS, by "issuer|redirect_uri". Public clients: no secret. */
  oauthClients: Record<string, string>;
  defaultAllowance?: { tokens: number; setBy: string; at: string };
  allowances: Record<string, { tokens: number; setBy: string; at: string }>;
  /** userId → "YYYY-MM" → usage. */
  usage: Record<string, Record<string, Usage>>;
  people: Record<string, { email: string; name: string; lastSeen: string }>;
  /** "userId|site|itemId or general" → the last chat. */
  chats: Record<string, SavedChat>;
};

const file = join(config.dataDir, "studio.json");
let data: Data = { siteKeys: {}, userKeys: {}, oauthClients: {}, allowances: {}, usage: {}, people: {}, chats: {} };
if (existsSync(file)) data = { ...data, ...JSON.parse(readFileSync(file, "utf8")) };

function save() {
  mkdirSync(config.dataDir, { recursive: true });
  const tmp = `${file}.tmp`;
  writeFileSync(tmp, JSON.stringify(data, null, 2), { mode: 0o600 });
  renameSync(tmp, file);
}

export const keys = {
  setSite(site: string, apiKey: string, setBy: string) {
    data.siteKeys[site] = { enc: encrypt(apiKey), hint: mask(apiKey), setBy, at: new Date().toISOString() };
    save();
  },
  clearSite(site: string) {
    delete data.siteKeys[site];
    save();
  },
  setUser(userId: string, apiKey: string) {
    data.userKeys[userId] = { enc: encrypt(apiKey), hint: mask(apiKey), at: new Date().toISOString() };
    save();
  },
  clearUser(userId: string) {
    delete data.userKeys[userId];
    save();
  },
  setApp(apiKey: string, setBy: string) {
    data.appKey = { enc: encrypt(apiKey), hint: mask(apiKey), setBy, at: new Date().toISOString() };
    save();
  },
  clearApp() {
    delete data.appKey;
    save();
  },
  appStatus() {
    if (data.appKey) return { set: true, source: "studio" as const, hint: data.appKey.hint, setBy: data.appKey.setBy, at: data.appKey.at };
    if (config.appKey) return { set: true, source: "env" as const, hint: mask(config.appKey) };
    return { set: false as const };
  },
  /**
   * The key a task runs on: the application key (set in Studio's Admin settings, or STUDIO_ANTHROPIC_API_KEY).
   * Older site and user keys are used only when no application key exists. Never sent to the browser.
   */
  resolve(userId: string, site: string): { key: string; source: "app" | "user" | "site" } | null {
    if (data.appKey) return { key: decrypt(data.appKey.enc), source: "app" };
    if (config.appKey) return { key: config.appKey, source: "app" };
    const u = data.userKeys[userId];
    if (u) return { key: decrypt(u.enc), source: "user" };
    const s = data.siteKeys[site];
    if (s) return { key: decrypt(s.enc), source: "site" };
    return null;
  },
  status(userId: string, site?: string) {
    return {
      user: data.userKeys[userId] ? { set: true, hint: data.userKeys[userId].hint } : { set: false },
      site: site && data.siteKeys[site] ? { set: true, hint: data.siteKeys[site].hint, setBy: data.siteKeys[site].setBy } : { set: false },
    };
  },
};

export const clients = {
  get: (key: string): string | undefined => data.oauthClients[key],
  set(key: string, id: string) {
    data.oauthClients[key] = id;
    save();
  },
};

/** Monthly token allowances. Tokens are billing-weighted: input + output + cache writes, plus cache reads at a tenth. */
export const usage = {
  month(d = new Date()): string { return d.toISOString().slice(0, 7); },
  resetsOn(d = new Date()): string { return new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth() + 1, 1)).toISOString().slice(0, 10); },
  defaultAllowance(): number { return data.defaultAllowance?.tokens ?? config.monthlyTokens; },
  allowanceFor(userId: string): number { return data.allowances[userId]?.tokens ?? usage.defaultAllowance(); },
  used(userId: string): Usage { return data.usage[userId]?.[usage.month()] ?? { input: 0, output: 0, cacheWrite: 0, cacheRead: 0, tokens: 0 }; },
  status(userId: string) {
    const used = usage.used(userId).tokens;
    const allowance = usage.allowanceFor(userId);
    return { month: usage.month(), used, allowance, remaining: Math.max(0, allowance - used), percent: allowance ? Math.round((used / allowance) * 100) : 100,
      blocked: used >= allowance, warn: used >= allowance * 0.8, resetsOn: usage.resetsOn(), custom: !!data.allowances[userId] };
  },
  canSpend(userId: string): boolean { return usage.used(userId).tokens < usage.allowanceFor(userId); },
  add(userId: string, u: { input_tokens?: number; output_tokens?: number; cache_creation_input_tokens?: number; cache_read_input_tokens?: number }) {
    const m = usage.month();
    const row = (data.usage[userId] ??= {})[m] ??= { input: 0, output: 0, cacheWrite: 0, cacheRead: 0, tokens: 0 };
    row.input += u.input_tokens ?? 0;
    row.output += u.output_tokens ?? 0;
    row.cacheWrite += u.cache_creation_input_tokens ?? 0;
    row.cacheRead += u.cache_read_input_tokens ?? 0;
    row.tokens = row.input + row.output + row.cacheWrite + Math.round(row.cacheRead / 10);
    save();
    return usage.status(userId);
  },
  setAllowance(userId: string, tokens: number | null, setBy: string) {
    if (tokens === null) delete data.allowances[userId];
    else data.allowances[userId] = { tokens, setBy, at: new Date().toISOString() };
    save();
  },
  setDefault(tokens: number, setBy: string) {
    data.defaultAllowance = { tokens, setBy, at: new Date().toISOString() };
    save();
  },
  seen(userId: string, email: string, name: string) {
    const prev = data.people[userId];
    if (prev && prev.email === email && Date.now() - Date.parse(prev.lastSeen) < 3600_000) return;
    data.people[userId] = { email, name, lastSeen: new Date().toISOString() };
    save();
  },
  /** Everyone who has used Studio, with this month's usage and allowance. */
  report() {
    return Object.entries(data.people).map(([id, p]) => ({ userId: id, email: p.email, name: p.name, lastSeen: p.lastSeen, ...usage.status(id) }))
      .sort((a, b) => b.used - a.used);
  },
};

const MAX_LINES = 150;
const MAX_CHATS_PER_USER = 200;

/** One saved chat per user, site and page ("general" for a chat not tied to a page yet). */
export const chats = {
  key: (userId: string, site: string, item: string | null) => `${userId}|${site}|${item ?? "general"}`,
  get(userId: string, site: string, item: string | null): SavedChat | null { return data.chats[chats.key(userId, site, item)] ?? null; },
  save(userId: string, chat: SavedChat) {
    if (chat.lines.length === 0) return;
    data.chats[chats.key(userId, chat.site, chat.item)] = { ...chat, lines: chat.lines.slice(-MAX_LINES) };
    const mine = Object.entries(data.chats).filter(([k]) => k.startsWith(`${userId}|`)).sort((a, b) => a[1].updatedAt.localeCompare(b[1].updatedAt));
    for (const [k] of mine.slice(0, Math.max(0, mine.length - MAX_CHATS_PER_USER))) delete data.chats[k];
    save();
  },
  /** A general chat that led to a page becomes that page's chat. */
  move(userId: string, site: string, from: string | null, to: string) {
    const c = data.chats[chats.key(userId, site, from)];
    if (!c) return;
    delete data.chats[chats.key(userId, site, from)];
    data.chats[chats.key(userId, site, to)] = { ...c, item: to };
    save();
  },
  clear(userId: string, site: string, item: string | null) {
    delete data.chats[chats.key(userId, site, item)];
    save();
  },
};
