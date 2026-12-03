import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { config } from "./config.js";
import { decrypt, encrypt, mask } from "./crypto.js";

/**
 * Studio's own small store (never the CMS database): encrypted Anthropic keys per site (set by a site Admin)
 * and optional per-user keys. No chat history is stored anywhere.
 */
type Data = {
  siteKeys: Record<string, { enc: string; hint: string; setBy: string; at: string }>;
  userKeys: Record<string, { enc: string; hint: string; at: string }>;
  /** OAuth client ids Studio registered with LiteCMS, by "issuer|redirect_uri". Public clients: no secret. */
  oauthClients: Record<string, string>;
};

const file = join(config.dataDir, "studio.json");
let data: Data = { siteKeys: {}, userKeys: {}, oauthClients: {} };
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
  /** The key a task runs on: the user's own key first, then the site's. Never sent to the browser. */
  resolve(userId: string, site: string): { key: string; source: "user" | "site" } | null {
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
