import { timingSafeEqual } from "node:crypto";
import { existsSync } from "node:fs";
import { join } from "node:path";
import { Readable } from "node:stream";
import cookieParser from "cookie-parser";
import express, { type NextFunction, type Request, type Response } from "express";
import { Task } from "./agent.js";
import { config, serverUrl } from "./config.js";
import { newId, sign, unsign } from "./crypto.js";
import { ApiKeySource, Credential, finishSignIn, SignInExpired, startSignIn, stepUpUrl, type TokenSource } from "./auth.js";
import { LiteCms, LiteCmsError, STUDIO_AGENT, type WhoAmI } from "./litecms.js";
import { chats, keys, usage, type ChatLine } from "./store.js";

/**
 * LiteCMS Studio backend. Signs users in through LiteCMS (OAuth 2.1 + PKCE: passkey, email code + authenticator, or SSO),
 * runs one agent session per task (one task per page) on the application's Anthropic key with a monthly token allowance per user,
 * and streams events to the browser over SSE. Tokens and keys stay on the server. Each user's last chat per page is saved so
 * switching pages can start fresh; a saved chat reaches the model again only as a short summary when the user continues it.
 * The agent reaches LiteCMS through a per-task proxy here, which adds the user's current access token.
 */
type Session = { id: string; auth: TokenSource; who: WhoAmI; lastSeen: number; tasks: Set<string> };

const sessions = new Map<string, Session>();
const tasks = new Map<string, Task>();
const app = express();
app.disable("x-powered-by");

// ---------- MCP proxy for task agents (before body parsing: bodies pass through untouched) ----------
// Bound to one task by a random bearer secret; forwards to LiteCMS with the user's fresh access token.
app.all("/mcp-proxy/:id", express.raw({ type: "*/*", limit: "4mb" }), async (req, res) => {
  const t = tasks.get(String(req.params.id));
  const supplied = Buffer.from(String(req.headers.authorization ?? "").replace(/^Bearer /, ""));
  const expected = Buffer.from(t?.proxySecret ?? "");
  if (!t || t.closed || supplied.length !== expected.length || !timingSafeEqual(supplied, expected)) return res.status(401).end();
  const forward = async (force: boolean) => {
    const headers: Record<string, string> = { Authorization: `Bearer ${await t.auth.token(force)}`, "X-LiteCMS-Agent": STUDIO_AGENT };
    for (const h of ["content-type", "accept", "mcp-session-id", "mcp-protocol-version", "last-event-id"])
      if (typeof req.headers[h] === "string") headers[h] = req.headers[h] as string;
    const hasBody = req.method !== "GET" && req.method !== "DELETE" && Buffer.isBuffer(req.body) && req.body.length > 0;
    return fetch(serverUrl(config.mcpUrl), { method: req.method, headers, body: hasBody ? new Uint8Array(req.body) : undefined });
  };
  try {
    let r = await forward(false);
    if (r.status === 401) r = await forward(true);
    res.status(r.status);
    for (const h of ["content-type", "mcp-session-id", "cache-control"]) { const v = r.headers.get(h); if (v) res.setHeader(h, v); }
    if (!r.body) return res.end();
    const body = Readable.fromWeb(r.body as any);
    req.on("close", () => body.destroy());
    body.pipe(res);
  } catch (e) {
    if (e instanceof SignInExpired) return res.status(401).json({ error: e.message });
    res.status(502).json({ error: e instanceof Error ? e.message : String(e) });
  }
});

app.use(express.json({ limit: "256kb" }));
app.use(cookieParser());

const COOKIE = "litecms_studio";
const BROWSER = "litecms_studio_signin";

function session(req: Request): Session | null {
  const id = unsign(req.cookies?.[COOKIE]);
  const s = id ? sessions.get(id) : undefined;
  if (!s) return null;
  if (Date.now() - s.lastSeen > config.sessionIdleMs || (s.auth instanceof Credential && s.auth.expired)) { endSession(s); return null; }
  s.lastSeen = Date.now();
  return s;
}

function need(req: Request, res: Response, next: NextFunction) {
  const s = session(req);
  if (!s) return res.status(401).json({ error: "Not signed in.", signIn: "/api/oauth/start" });
  res.locals.session = s;
  next();
}

const S = (res: Response) => res.locals.session as Session;
const lc = (s: Session) => new LiteCms(s.auth);
const rolesOn = (s: Session, site: string) =>
  [...new Set([...(s.who.me.globalRoles ?? []), ...(s.who.me.sites.find((x) => x.site === site)?.roles ?? [])])];

function endSession(s: Session) {
  for (const t of s.tasks) { tasks.get(t)?.close(); tasks.delete(t); }
  sessions.delete(s.id);
}

const wrap = (fn: (req: Request, res: Response) => Promise<unknown>) => (req: Request, res: Response) =>
  fn(req, res).catch((e) => {
    if (e instanceof SignInExpired) return res.status(401).json({ error: e.message, signIn: "/api/oauth/start" });
    res.status(e instanceof LiteCmsError ? 400 : 500).json({ error: e instanceof Error ? e.message : String(e) });
  });

async function createSession(req: Request, res: Response, auth: TokenSource) {
  const client = new LiteCms(auth);
  const who = await client.call<WhoAmI>("whoami");
  await client.close();
  const s: Session = { id: newId("ses"), auth, who, lastSeen: Date.now(), tasks: new Set() };
  sessions.set(s.id, s);
  usage.seen(who.me.userId, who.me.email, who.me.name);
  res.cookie(COOKIE, sign(s.id), { httpOnly: true, sameSite: "lax", secure: req.secure, maxAge: config.sessionIdleMs });
  return s;
}

// ---------- Sign-in: OAuth through LiteCMS ----------
app.get("/api/oauth/start", wrap(async (req, res) => {
  const browser = newId("brw");
  res.cookie(BROWSER, sign(browser), { httpOnly: true, sameSite: "lax", secure: req.secure, maxAge: 10 * 60_000 });
  res.redirect(await startSignIn(browser));
}));

app.get("/api/oauth/callback", async (req, res) => {
  try {
    if (req.query.error) throw new Error(req.query.error === "access_denied" ? "Access was not allowed." : String(req.query.error));
    const browser = unsign(req.cookies?.[BROWSER]);
    if (!browser) throw new Error("This sign-in expired. Start again.");
    const cred = await finishSignIn(browser, String(req.query.state ?? ""), String(req.query.code ?? ""));
    await createSession(req, res, cred);
    res.clearCookie(BROWSER).redirect("/");
  } catch (e) {
    res.clearCookie(BROWSER).redirect(`/?signin_error=${encodeURIComponent(e instanceof Error ? e.message : String(e))}`);
  }
});

app.get("/api/auth-config", (_req, res) => res.json({ apiKeyLogin: config.allowApiKey, stepUpUrl: stepUpUrl() }));

// Development fallback only: paste a personal API key.
app.post("/api/login", wrap(async (req, res) => {
  if (!config.allowApiKey) return res.status(404).json({ error: "Sign in with LiteCMS instead." });
  const apiKey = String(req.body?.apiKey ?? "").trim();
  if (!apiKey.startsWith("lcms_")) return res.status(400).json({ error: "Paste your LiteCMS API key (it starts with lcms_)." });
  res.json(publicMe(await createSession(req, res, new ApiKeySource(apiKey))));
}));

app.post("/api/logout", wrap(async (req, res) => {
  const s = session(req);
  if (s) {
    endSession(s);
    if (s.auth instanceof Credential) await s.auth.revoke();
  }
  res.clearCookie(COOKIE).json({ ok: true });
}));

app.get("/api/me", need, (_req, res) => res.json(publicMe(S(res))));

function publicMe(s: Session) {
  return {
    user: { id: s.who.me.userId, email: s.who.me.email, name: s.who.me.name }, globalRoles: s.who.me.globalRoles, sites: s.who.me.sites,
    usage: usage.status(s.who.me.userId), aiReady: keys.appStatus().set || !!keys.resolve(s.who.me.userId, ""),
  };
}

const isStudioAdmin = (s: Session) => (s.who.me.globalRoles ?? []).includes("admin");

// ---------- Settings: the application key, usage and allowances ----------
app.get("/api/settings", need, (req, res) => {
  const site = String(req.query.site ?? "");
  const s = S(res);
  res.json({ appKey: keys.appStatus(), usage: usage.status(s.who.me.userId), model: config.model, maxTurns: config.maxTurns,
    taskBudgetUsd: config.taskBudgetUsd, isStudioAdmin: isStudioAdmin(s), isSiteAdmin: rolesOn(s, site).includes("admin"),
    note: "Studio runs on one Anthropic key for the whole application. It is encrypted on the Studio server and never sent to the browser." });
});

/** Admin: the application key, the default monthly allowance and per-user allowances with this month's usage. */
app.get("/api/admin", need, (_req, res) => {
  const s = S(res);
  if (!isStudioAdmin(s)) return res.status(403).json({ error: "Only a global Admin can manage Studio's key and allowances." });
  res.json({ appKey: keys.appStatus(), defaultAllowance: usage.defaultAllowance(), month: usage.month(), resetsOn: usage.resetsOn(), users: usage.report(), model: config.model });
});

app.put("/api/admin/app-key", need, (req, res) => {
  const s = S(res);
  if (!isStudioAdmin(s)) return res.status(403).json({ error: "Only a global Admin can set the application key." });
  const key = String(req.body?.apiKey ?? "").trim();
  if (!key) { keys.clearApp(); return res.json({ ok: true, cleared: true }); }
  if (!key.startsWith("sk-ant-")) return res.status(400).json({ error: "That doesn't look like an Anthropic API key (sk-ant-…)." });
  keys.setApp(key, s.who.me.email);
  res.json({ ok: true });
});

app.put("/api/admin/allowance", need, (req, res) => {
  const s = S(res);
  if (!isStudioAdmin(s)) return res.status(403).json({ error: "Only a global Admin can change allowances." });
  const raw = req.body?.tokens;
  const tokens = raw === null || raw === "" || raw === undefined ? null : Math.round(Number(raw));
  if (tokens !== null && (!Number.isFinite(tokens) || tokens < 0 || tokens > 1_000_000_000)) return res.status(400).json({ error: "Tokens must be a number between 0 and 1,000,000,000." });
  if (req.body?.default === true) {
    if (tokens === null) return res.status(400).json({ error: "Give the default allowance in tokens." });
    usage.setDefault(tokens, s.who.me.email);
  } else {
    const userId = String(req.body?.userId ?? "");
    if (!userId) return res.status(400).json({ error: "Which user?" });
    usage.setAllowance(userId, tokens, s.who.me.email);
  }
  res.json({ ok: true, users: usage.report(), defaultAllowance: usage.defaultAllowance() });
});

/** Admin: agent review settings for a site (dimensions, thresholds, manual-approval list, spot checks, brand guide, sources). */
app.get("/api/admin/review", need, wrap(async (req, res) => {
  res.json(await once(S(res), "get_review_policy", { site: String(req.query.site ?? "") }));
}));

app.put("/api/admin/review", need, wrap(async (req, res) => {
  const s = S(res);
  const site = String(req.body?.site ?? "");
  if (!rolesOn(s, site).includes("admin")) return res.status(403).json({ error: "Only an Admin of this site can change its review settings." });
  try {
    res.json(await once(s, "set_review_policy", { site, patch: req.body?.patch ?? {}, idempotency_key: newId("rp") }));
  } catch (e) {
    if (e instanceof LiteCmsError && /StepUpRequired/.test(e.message)) return res.status(428).json({ error: e.message, stepUp: stepUpUrl() });
    throw e;
  }
}));

// ---------- Admin console: reviews, rules, standards, insights (per site) ----------
// Reads and writes go straight to LiteCMS tools; LiteCMS enforces who may do what (two-Admin activation, step-up).
const REVIEW_READS: Record<string, "admin" | "approver"> = {
  review_list: "admin", review_insights: "admin", review_configs: "admin", review_record: "approver", get_review_policy: "admin", export_review_config: "admin",
};
const REVIEW_WRITES: Record<string, "admin" | "approver"> = {
  propose_review_config: "admin", dry_run_review_config: "admin", approve_review_config: "admin", reject_review_config: "admin",
  rollback_review_config: "admin", dismiss_review_alert: "admin", explain_review_check: "approver", spot_check: "approver",
};
const mayReview = (s: Session, site: string, need: "admin" | "approver") => {
  const roles = [...rolesOn(s, site), ...(s.who.me.globalRoles ?? [])];
  return roles.includes("admin") || (need === "approver" && roles.includes("approver"));
};

app.get("/api/review-admin/:tool", need, wrap(async (req, res) => {
  const tool = String(req.params.tool);
  const site = String(req.query.site ?? "");
  const level = REVIEW_READS[tool];
  if (!level) return res.status(404).json({ error: `Unknown review tool "${tool}".` });
  if (!mayReview(S(res), site, level)) return res.status(403).json({ error: level === "admin" ? "Only an Admin of this site can open the review console." : "Only an Approver or Admin can read review records." });
  const args: Record<string, unknown> = {};
  for (const [k, v] of Object.entries(req.query)) if (typeof v === "string" && v !== "") args[k] = /^\d+$/.test(v) && k !== "site" ? Number(v) : v;
  if (tool === "review_record") delete args.site;
  res.json(await once(S(res), tool, args));
}));

app.post("/api/review-admin/:tool", need, wrap(async (req, res) => {
  const tool = String(req.params.tool);
  const site = String(req.body?.site ?? "");
  const level = REVIEW_WRITES[tool];
  if (!level) return res.status(404).json({ error: `Unknown review tool "${tool}".` });
  if (!mayReview(S(res), site, level)) return res.status(403).json({ error: "You don't have permission for that on this site." });
  const args: Record<string, unknown> = { ...(req.body?.args ?? {}), idempotency_key: newId("rv") };
  if (["propose_review_config", "rollback_review_config", "dismiss_review_alert"].includes(tool)) args.site = site;
  try {
    res.json(await once(S(res), tool, args));
  } catch (e) {
    if (e instanceof LiteCmsError && /StepUpRequired/.test(e.message)) return res.status(428).json({ error: e.message, stepUp: stepUpUrl() });
    throw e;
  }
}));

// ---------- Saved chats: one per page ----------
app.get("/api/chats", need, (req, res) => {
  const s = S(res);
  const item = req.query.item ? String(req.query.item) : null;
  res.json(chats.get(s.who.me.userId, String(req.query.site ?? ""), item));
});

app.delete("/api/chats", need, (req, res) => {
  const s = S(res);
  chats.clear(s.who.me.userId, String(req.query.site ?? ""), req.query.item ? String(req.query.item) : null);
  res.json({ ok: true });
});

app.put("/api/settings/site-key", need, (req, res) => {
  const s = S(res);
  const site = String(req.body?.site ?? "");
  if (!rolesOn(s, site).includes("admin")) return res.status(403).json({ error: "Only an Admin of this site can set its key." });
  const key = String(req.body?.apiKey ?? "").trim();
  if (!key) { keys.clearSite(site); return res.json({ ok: true, cleared: true }); }
  if (!key.startsWith("sk-ant-")) return res.status(400).json({ error: "That doesn't look like an Anthropic API key (sk-ant-…)." });
  keys.setSite(site, key, s.who.me.email);
  res.json({ ok: true });
});

app.put("/api/settings/my-key", need, (req, res) => {
  const s = S(res);
  const key = String(req.body?.apiKey ?? "").trim();
  if (!key) { keys.clearUser(s.who.me.userId); return res.json({ ok: true, cleared: true }); }
  if (!key.startsWith("sk-ant-")) return res.status(400).json({ error: "That doesn't look like an Anthropic API key (sk-ant-…)." });
  keys.setUser(s.who.me.userId, key);
  res.json({ ok: true });
});

// ---------- Direct LiteCMS data (no model involved) ----------
app.get("/api/work", need, wrap(async (req, res) => {
  const s = S(res);
  const site = String(req.query.site ?? "");
  const c = lc(s);
  const roles = rolesOn(s, site);
  const approver = roles.includes("approver") || roles.includes("admin");
  const [work, queue, spots] = await Promise.all([
    roles.includes("author") ? c.call("my_work", { site }) : Promise.resolve(null),
    approver ? c.call("approval_queue", { site }) : Promise.resolve(null),
    approver ? c.call("spot_checks", { site }).catch(() => null) : Promise.resolve(null),
  ]);
  await c.close();
  res.json({ work, queue, spots });
}));

app.get("/api/prompts", need, wrap(async (req, res) => {
  const c = lc(S(res));
  const prompts = await c.call("list_prompt_templates", { site: String(req.query.site ?? "") });
  await c.close();
  res.json(prompts);
}));

// ---------- Navigator and canvas (direct, read-only MCP calls) ----------
/** Runs one LiteCMS call as the signed-in user and closes the connection. */
async function once<T = any>(s: Session, tool: string, args: Record<string, unknown>): Promise<T> {
  const c = lc(s);
  try { return await c.call<T>(tool, args); } finally { await c.close(); }
}

app.get("/api/tree", need, wrap(async (req, res) => {
  const site = String(req.query.site ?? "");
  const path = String(req.query.path ?? "/web");
  const depth = Math.min(Math.max(Number(req.query.depth) || 1, 0), 4);
  res.json(await once(S(res), "browse_hierarchy", { site, path, depth, take: 200 }));
}));

app.get("/api/search", need, wrap(async (req, res) => {
  const q = String(req.query.q ?? "").trim();
  if (!q) return res.json([]);
  res.json(await once(S(res), "search_content", { query: q, site: String(req.query.site ?? ""), take: 20 }));
}));

/** Everything the canvas needs for one item: fields, versions, a pickable preview link and the checks. */
app.get("/api/item", need, wrap(async (req, res) => {
  const site = String(req.query.site ?? "");
  const item = String(req.query.item ?? "");
  const c = lc(S(res));
  try {
    const detail = await c.call<any>("get_item", { item, site, include_fields: true });
    const id = detail.item?.id ?? item;
    const [preview, checks, review] = await Promise.all([
      c.call("get_preview", { item: id, site }).catch(() => null),
      c.call("check_draft", { item: id, site }).catch(() => null),
      c.call("get_review", { item: id, site }).catch(() => null),
    ]);
    res.json({ ...detail, preview, checks, review });
  } finally { await c.close(); }
}));

app.get("/api/diff", need, wrap(async (req, res) => {
  res.json(await once(S(res), "diff_versions", { from_version: String(req.query.from ?? ""), to_version: String(req.query.to ?? "") }));
}));

app.get("/api/review", need, wrap(async (req, res) => {
  res.json(await once(S(res), "review_submission", { item: String(req.query.item ?? ""), site: String(req.query.site ?? "") }));
}));

/**
 * Canvas buttons: deterministic actions that skip the model (no tokens). Each maps to exactly one LiteCMS tool, so permissions, checks
 * and audit are the same as when the AI calls it. The browser has already asked the person to confirm.
 */
const ACTIONS: Record<string, (b: any, site: string) => [string, Record<string, unknown>]> = {
  submit: (b, site) => ["submit_for_approval", { item: b.item, site, note: b.note || undefined }],
  withdraw: (b, site) => ["withdraw_submission", { item: b.item, site }],
  rerun_review: (b, site) => ["rerun_review", { item: b.item, site }],
  rollback: (b, site) => ["rollback", { item: b.item, site, to_version: b.toVersion || undefined }],
  unpublish: (b, site) => ["unpublish", { item: b.item, site, reason: b.reason || undefined }],
  approve: (b) => ["approve", { version_id: b.version, comment: b.comment || undefined, publish_now: b.publishNow !== false }],
  reject: (b) => ["reject", { version_id: b.version, reason: String(b.reason ?? "").trim() || "Changes requested." }],
  comment: (b) => ["comment", { version_id: b.version, body: String(b.body ?? ""), field_path: b.fieldPath || undefined }],
  spot_check: (b) => ["spot_check", { review_id: b.review, verdict: b.verdict === "disagree" ? "disagree" : "agree", note: b.note || undefined }],
};

app.post("/api/actions", need, wrap(async (req, res) => {
  const action = String(req.body?.action ?? "");
  const make = ACTIONS[action];
  if (!make) return res.status(400).json({ error: `Unknown action "${action}".` });
  const site = String(req.body?.site ?? "");
  const [tool, args] = make(req.body ?? {}, site);
  try {
    const result = await once(S(res), tool, { ...args, idempotency_key: newId("act") });
    res.json({ tool, result });
  } catch (e) {
    if (e instanceof LiteCmsError && /StepUpRequired/.test(e.message)) return res.status(428).json({ error: e.message, stepUp: stepUpUrl(), tool });
    throw e;
  }
}));

// ---------- Tasks: one chat per task ----------
app.post("/api/tasks", need, wrap(async (req, res) => {
  const s = S(res);
  const site = String(req.body?.site ?? "");
  if (!s.who.me.sites.some((x) => x.site === site) && (s.who.me.globalRoles ?? []).length === 0)
    return res.status(403).json({ error: `You have no role on site "${site}".` });
  const anthropic = keys.resolve(s.who.me.userId, site);
  if (!anthropic) return res.status(400).json({ error: "Studio has no AI key yet. A global Admin sets it in Settings → Admin." });
  const userId = s.who.me.userId;
  if (!usage.canSpend(userId)) {
    const st = usage.status(userId);
    return res.status(402).json({ error: `You've used this month's AI allowance (${st.used.toLocaleString("en")} of ${st.allowance.toLocaleString("en")} tokens). It resets on ${st.resetsOn}, or an Admin can raise it.`, usage: st });
  }
  const item = typeof req.body?.item === "string" && req.body.item ? String(req.body.item) : null;

  const client = lc(s);
  let text = String(req.body?.text ?? "").trim();
  if (req.body?.promptId) {
    const used = await client.call<{ text: string }>("use_prompt_template", { id: req.body.promptId, args: { site, ...(req.body.args ?? {}) } });
    text = used.text + (text ? `\n\n${text}` : "");
  }
  if (req.body?.resumeItem) text = (await brief(client, site, String(req.body.resumeItem))) + (text ? `\n\n${text}` : "");
  // Continuing a saved chat sends a short summary of it, never the whole transcript.
  if (req.body?.continue === true) {
    const saved = chats.get(userId, site, item);
    if (saved) text = `${summariseChat(saved.lines)}\n\n${text}`;
  }
  if (!text) return res.status(400).json({ error: "Say what you want to do, or pick a starter." });

  const task = new Task({
    userId, userName: s.who.me.name || s.who.me.email, site, roles: rolesOn(s, site),
    anthropicKey: anthropic.key, liteCms: client, auth: s.auth, item,
    onUsage: (u) => usage.add(userId, u),
    canSpend: () => usage.canSpend(userId),
    onSave: (it, title, lines) => chats.save(userId, { site, item: it, title, updatedAt: new Date().toISOString(), lines }),
    onBind: (from, to) => chats.move(userId, site, from, to),
  });
  tasks.set(task.id, task);
  s.tasks.add(task.id);
  await task.start(text);
  res.json({ id: task.id, keySource: anthropic.source, item, usage: usage.status(userId) });
}));

function ownTask(req: Request, res: Response): Task | null {
  const t = tasks.get(String(req.params.id));
  if (!t || !S(res).tasks.has(t.id)) { res.status(404).json({ error: "Task not found (it may have ended)." }); return null; }
  return t;
}

app.get("/api/tasks/:id/events", need, (req, res) => {
  const t = ownTask(req, res);
  if (!t) return;
  res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache, no-transform", Connection: "keep-alive" });
  const off = t.subscribe((e) => res.write(`data: ${JSON.stringify(e)}\n\n`));
  const ping = setInterval(() => res.write(": ping\n\n"), 20000);
  req.on("close", () => { off(); clearInterval(ping); });
});

app.post("/api/tasks/:id/messages", need, (req, res) => {
  const t = ownTask(req, res);
  if (!t) return;
  const text = String(req.body?.text ?? "").trim();
  if (!text) return res.status(400).json({ error: "Empty message." });
  try { t.send(text); } catch (e) { return res.status(402).json({ error: e instanceof Error ? e.message : String(e), usage: usage.status(t.userId) }); }
  res.json({ ok: true });
});

app.post("/api/tasks/:id/confirm", need, (req, res) => {
  const t = ownTask(req, res);
  if (!t) return;
  const ok = t.resolveConfirm(String(req.body?.id ?? ""), req.body?.allow === true, req.body?.note);
  res.status(ok ? 200 : 404).json({ ok });
});

app.post("/api/tasks/:id/interrupt", need, wrap(async (req, res) => {
  const t = ownTask(req, res);
  if (!t) return;
  await t.interrupt();
  res.json({ ok: true });
}));

app.delete("/api/tasks/:id", need, (req, res) => {
  const t = ownTask(req, res);
  if (!t) return;
  t.close();
  tasks.delete(t.id);
  S(res).tasks.delete(t.id);
  res.json({ ok: true });
});

// ---------- Screenshots (optional: needs `npx playwright install chromium`) ----------
let browserPromise: Promise<any> | null = null;
app.get("/api/screenshot", need, wrap(async (req, res) => {
  const url = String(req.query.url ?? "");
  const width = Math.min(Math.max(Number(req.query.width) || 1280, 320), 1920);
  const allowed = new URL(config.mcpUrl).origin;
  if (!url.startsWith(`${allowed}/preview/`)) return res.status(400).json({ error: "Only LiteCMS preview links can be captured." });
  try {
    browserPromise ??= import("playwright").then((p) => p.chromium.launch());
    const browser = await browserPromise;
    const page = await browser.newPage({ viewport: { width, height: 900 } });
    await page.goto(serverUrl(url), { waitUntil: "networkidle", timeout: 15000 });
    const png = await page.screenshot({ fullPage: true, type: "png" });
    await page.close();
    res.type("png").send(png);
  } catch (e) {
    browserPromise = null;
    res.status(501).json({ error: "Screenshots need Playwright: run `npx playwright install chromium` in the studio folder.", detail: String(e) });
  }
}));

/** At most ~3,000 characters: the last exchanges of a saved chat, for continuing it without resending it. */
function summariseChat(lines: ChatLine[]): string {
  const out: string[] = [];
  let size = 0;
  for (const l of [...lines].reverse()) {
    const t = l.kind === "user" ? `Me: ${l.text}` : l.kind === "assistant" ? `You: ${l.text}` : l.kind === "tool" ? `• ${l.text}` : "";
    if (!t) continue;
    const clipped = t.length > 400 ? `${t.slice(0, 397)}…` : t;
    if (size + clipped.length > 3000 || out.length >= 14) break;
    out.unshift(clipped);
    size += clipped.length;
  }
  return ["[Earlier chat]", "Summary of the last part of our earlier chat about this page (the content may have changed since; check before relying on it):", ...out, "[/Earlier chat]"].join("\n");
}

/** Resuming never replays old chat: build a short brief from CMS state and start fresh. */
async function brief(client: LiteCms, site: string, item: string): Promise<string> {
  const detail = await client.call<any>("get_item", { item, site });
  const work = await client.call<any>("my_work", { site }).catch(() => null);
  const mine = [...(work?.drafts ?? []), ...(work?.pending ?? []), ...(work?.rejected ?? [])].find((w: any) => w.item?.id === detail.item?.id);
  const lines = [
    `Resume work on ${detail.item?.url ?? detail.item?.path} ("${detail.item?.name}", ${detail.item?.kind}, schema ${detail.item?.schema}).`,
    `Latest version: v${detail.latest?.versionNo} (${detail.latest?.state})${detail.live ? `; live: v${detail.live.versionNo}` : "; not live yet"}.`,
  ];
  if (mine?.comments?.length) lines.push(`Approver comments to address: ${mine.comments.join(" | ")}`);
  lines.push("Load the item with get_item (include_fields) if you need its content, then ask me what to do next.");
  return lines.join("\n");
}

// ---------- Housekeeping & static web app ----------
setInterval(() => {
  for (const s of sessions.values()) if (Date.now() - s.lastSeen > config.sessionIdleMs) endSession(s);
  for (const t of tasks.values()) if (Date.now() - t.lastActivity > 2 * 60 * 60 * 1000) { t.close(); tasks.delete(t.id); }
}, 60_000).unref();

if (existsSync(config.webDist)) {
  app.use(express.static(config.webDist));
  app.get(/^(?!\/api\/).*/, (_req, res) => res.sendFile(join(config.webDist, "index.html")));
}

app.listen(config.port, () => {
  console.log(`LiteCMS Studio on http://localhost:${config.port} → LiteCMS at ${config.mcpUrl}`);
});
