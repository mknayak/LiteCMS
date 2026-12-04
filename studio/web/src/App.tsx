import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  api, type Checks, type DiffEntry, type DimensionView, type ReviewStatus, type ReviewView, type ItemDetail, type ItemSummary, type Me, type Pointer, type Prompt, type TaskEvent, type TreeNode,
} from "./api";
import { AdminConsole } from "./AdminConsole";

export function App() {
  const [me, setMe] = useState<Me | null | undefined>(undefined);
  useEffect(() => { api<Me>("/api/me").then(setMe).catch(() => setMe(null)); }, []);
  if (me === undefined) return <div className="center muted">Loading…</div>;
  if (me === null) return <Login onSignedIn={setMe} />;
  return <Studio me={me} onSignOut={() => api("/api/logout", { method: "POST" }).finally(() => setMe(null))} />;
}

function Login({ onSignedIn }: { onSignedIn: (me: Me) => void }) {
  const [key, setKey] = useState("");
  const [error, setError] = useState(() => new URLSearchParams(location.search).get("signin_error") ?? "");
  const [busy, setBusy] = useState(false);
  const [apiKeyLogin, setApiKeyLogin] = useState(false);
  useEffect(() => {
    if (location.search) history.replaceState(null, "", location.pathname);
    api<{ apiKeyLogin: boolean }>("/api/auth-config").then((c) => setApiKeyLogin(c.apiKeyLogin)).catch(() => {});
  }, []);
  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError("");
    try { onSignedIn(await api<Me>("/api/login", { body: { apiKey: key } })); }
    catch (err) { setError((err as Error).message); }
    finally { setBusy(false); }
  };
  return (
    <div className="center">
      <div className="card login">
        <h1 className="brand">LiteCMS <b>Studio</b></h1>
        <p className="muted">Sign in with your LiteCMS account: a passkey, your organisation's sign-in, or an email code with your authenticator app.</p>
        {error && <div className="error">{error}</div>}
        <a className="btn pri" href="/api/oauth/start">Sign in with LiteCMS</a>
        {apiKeyLogin && (
          <form onSubmit={submit}>
            <p className="muted">Development: or paste a personal API key.</p>
            <input type="password" placeholder="lcms_…" value={key} onChange={(e) => setKey(e.target.value)} />
            <button className="btn" disabled={busy || !key}>{busy ? "Signing in…" : "Use API key"}</button>
          </form>
        )}
      </div>
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// Studio shell: navigator (see), chat (do), canvas (prove). Approvers get a review screen instead.
// ------------------------------------------------------------------------------------------------------------------

type ChatItem =
  | { kind: "user"; text: string }
  | { kind: "assistant"; text: string }
  | { kind: "tool"; id: string; name: string; summary: string; status: "running" | "ok" | "error"; result?: string }
  | { kind: "confirm"; id: string; tool: string; summary: string; args: Record<string, unknown>; state: "open" | "allowed" | "declined" }
  | { kind: "info"; text: string; tone?: "error" }
  | { kind: "step_up"; url: string; action: string };

type Notice = { text: string; tone?: "error" | "ok"; stepUp?: string };
type Pane = "nav" | "chat" | "canvas";

function Studio({ me, onSignOut }: { me: Me; onSignOut: () => void }) {
  const sites = me.sites;
  const [site, setSite] = useState(() => readStore("studio.site") ?? sites[0]?.site ?? "");
  const roles = useMemo(() => [...new Set([...me.globalRoles, ...(sites.find((s) => s.site === site)?.roles ?? [])])], [me, site, sites]);
  const canApprove = roles.includes("approver") || roles.includes("admin");
  const isSiteAdmin = roles.includes("admin");
  const [mode, setMode] = useState<"author" | "approver" | "admin">("author");
  const [pane, setPane] = useState<Pane>("chat");
  const [prompts, setPrompts] = useState<Prompt[]>([]);
  const [work, setWork] = useState<any>(null);
  const [taskId, setTaskId] = useState<string | null>(null);
  const [chat, setChat] = useState<ChatItem[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [showSettings, setShowSettings] = useState(false);
  const [placeholderPrompt, setPlaceholderPrompt] = useState<Prompt | null>(null);
  const [openItem, setOpenItem] = useState<string | null>(null);
  const [detail, setDetail] = useState<ItemDetail | null>(null);
  const [detailError, setDetailError] = useState("");
  const [taskChanges, setTaskChanges] = useState<{ summary?: string; diff: DiffEntry[] } | null>(null);
  const [pointers, setPointers] = useState<Pointer[]>([]);
  const [treeTick, setTreeTick] = useState(0);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [navCollapsed, setNavCollapsed] = useState(() => readStore("studio.navCollapsed") === "1");
  // One chat per page: the item the current chat is about (null = a general question until it leads to a page).
  const [chatItem, setChatItemState] = useState<string | null>(null);
  const chatItemRef = useRef<string | null>(null);
  const setChatItem = (v: string | null) => { chatItemRef.current = v; setChatItemState(v); };
  const [saved, setSaved] = useState<SavedChat | null>(null);
  const [usageSt, setUsageSt] = useState<UsageStatus | null>(me.usage ?? null);
  useEffect(() => { writeStore("studio.navCollapsed", navCollapsed ? "1" : "0"); }, [navCollapsed]);
  const source = useRef<EventSource | null>(null);
  const openRef = useRef<string | null>(null);
  openRef.current = openItem;

  useEffect(() => { writeStore("studio.site", site); }, [site]);
  useEffect(() => { if (!canApprove || (mode === "admin" && !isSiteAdmin)) setMode("author"); }, [canApprove, isSiteAdmin, mode]);
  useEffect(() => { if (!notice || notice.stepUp) return; const t = setTimeout(() => setNotice(null), 4000); return () => clearTimeout(t); }, [notice]);

  const refreshWork = useCallback(() => {
    if (!site) return;
    api("/api/work?site=" + encodeURIComponent(site)).then(setWork).catch(() => setWork(null));
  }, [site]);

  const loadItem = useCallback(async (item: string) => {
    setDetailError("");
    try { setDetail(await api<ItemDetail>(`/api/item?site=${encodeURIComponent(site)}&item=${encodeURIComponent(item)}`)); }
    catch (e) { setDetailError((e as Error).message); }
  }, [site]);

  /** Moving to another page ends the current chat (it's saved for that page, not resent) and shows this page's last chat, if any. */
  const switchChat = useCallback(async (item: string | null) => {
    source.current?.close();
    source.current = null;
    const old = taskRef.current;
    if (old) await api(`/api/tasks/${old}`, { method: "DELETE" }).catch(() => {});
    setTaskId(null);
    setBusy(false);
    setChat([]);
    setSaved(null);
    setChatItem(item);
    if (item) api<SavedChat | null>(`/api/chats?site=${encodeURIComponent(site)}&item=${encodeURIComponent(item)}`).then((c) => { if (chatItemRef.current === item) setSaved(c); }).catch(() => {});
  }, [site]);

  const open = useCallback((item: string, opts?: { point?: boolean; label?: string }) => {
    setOpenItem(item);
    setTaskChanges(null);
    void loadItem(item);
    if (item !== chatItemRef.current) void switchChat(item);
    if (opts?.point !== false) setPointers((p) => [...p.filter((x) => !x.key.startsWith("item:")), itemPointer(item, opts?.label ?? item)]);
    setPane("canvas");
  }, [loadItem, switchChat]);

  // When the item loads, give the item pointer its real name and URL.
  useEffect(() => {
    if (!detail) return;
    setPointers((p) => p.map((x) => (x.key.startsWith("item:") ? itemPointer(detail.item.id, label(detail.item), detail) : x)));
  }, [detail]);

  useEffect(() => {
    if (!site) return;
    api<Prompt[]>("/api/prompts?site=" + encodeURIComponent(site)).then(setPrompts).catch(() => setPrompts([]));
    refreshWork();
  }, [site, refreshWork]);

  const afterChange = useCallback(() => {
    refreshWork();
    setTreeTick((t) => t + 1);
    if (openRef.current) void loadItem(openRef.current);
  }, [refreshWork, loadItem]);

  const onEvent = useCallback((e: TaskEvent) => {
    switch (e.type) {
      case "user": setChat((c) => [...c, { kind: "user", text: stripContext(e.text) }]); break;
      case "delta":
        setChat((c) => {
          const last = c[c.length - 1];
          if (last?.kind === "assistant") return [...c.slice(0, -1), { ...last, text: last.text + e.text }];
          return [...c, { kind: "assistant", text: e.text }];
        });
        break;
      case "tool": setChat((c) => [...c, { kind: "tool", id: e.id, name: e.name, summary: e.summary, status: "running" }]); break;
      case "tool_result":
        setChat((c) => c.map((i) => (i.kind === "tool" && i.id === e.id ? { ...i, status: e.ok ? "ok" : "error", result: e.summary } : i)));
        break;
      case "confirm": setChat((c) => [...c, { kind: "confirm", id: e.id, tool: e.tool, summary: e.summary, args: e.args, state: "open" }]); break;
      case "confirm_resolved":
        setChat((c) => c.map((i) => (i.kind === "confirm" && i.id === e.id ? { ...i, state: e.allowed ? "allowed" : "declined" } : i)));
        break;
      case "bound": setChatItem(e.item); break;
      case "usage": setUsageSt(e); if (e.warn && !e.blocked) setNotice({ text: `You've used ${e.percent}% of this month's AI allowance.` }); break;
      case "panel":
        if (e.kind === "focus") {
          const item = String(e.data?.item ?? "");
          if (!item) break;
          // This chat is about one page; other items it touched only refresh the navigator.
          if (chatItemRef.current && item !== chatItemRef.current) { setTreeTick((t) => t + 1); refreshWork(); break; }
          if (item !== openRef.current) { setOpenItem(item); setTaskChanges(null); }
          void loadItem(item);
          if (e.data?.write) { setTreeTick((t) => t + 1); refreshWork(); }
        } else if (e.kind === "changes") setTaskChanges(e.data);
        break;
      case "done":
        setBusy(false);
        afterChange();
        if (e.subtype !== "success") setChat((c) => [...c, { kind: "info", tone: "error", text: doneMessage(e.subtype) }]);
        else if (e.costUsd !== undefined) setChat((c) => [...c, { kind: "info", text: `Done · ${e.turns ?? 0} turns · $${e.costUsd!.toFixed(3)}` }]);
        break;
      case "error": setBusy(false); setChat((c) => [...c, { kind: "info", tone: "error", text: e.message }]); break;
      case "step_up": setChat((c) => [...c, { kind: "step_up", url: e.url, action: e.action }]); break;
      case "closed": setBusy(false); break;
    }
  }, [afterChange, loadItem, refreshWork]);

  const listen = (id: string) => {
    source.current?.close();
    const es = new EventSource(`/api/tasks/${id}/events`);
    es.onmessage = (m) => onEvent(JSON.parse(m.data));
    source.current = es;
  };

  const taskRef = useRef<string | null>(null);
  taskRef.current = taskId;

  const closeTask = async () => {
    source.current?.close();
    source.current = null;
    if (taskId) await api(`/api/tasks/${taskId}`, { method: "DELETE" }).catch(() => {});
    setTaskId(null);
    setBusy(false);
  };

  const startTask = async (body: Record<string, unknown>) => {
    setError("");
    if (taskId) await closeTask();
    // Continuing a saved chat keeps it on screen; the AI gets only a short summary of it.
    const cont = !!saved && body.continue !== false;
    setChat(cont && saved ? [...savedItems(saved), { kind: "info", text: "Continuing: the AI got a short summary of the chat above, not all of it." }] : []);
    setSaved(null);
    body = { ...body, item: chatItemRef.current, continue: cont };
    setBusy(true);
    setMode("author");
    setPane("chat");
    try {
      const { id, usage: u } = await api<{ id: string; usage?: UsageStatus }>("/api/tasks", { body: { site, ...body } });
      if (u) setUsageSt(u);
      setTaskId(id);
      listen(id);
    } catch (e) {
      setBusy(false);
      setError((e as Error).message);
    }
  };

  /** Pointers travel with the message as a short context block; the chat shows only what the person typed. */
  const send = async (text: string) => {
    const full = withContext(text, pointers);
    setPointers((p) => p.filter((x) => x.key.startsWith("item:")));
    if (!taskId) return startTask({ text: full });
    setBusy(true);
    await api(`/api/tasks/${taskId}/messages`, { body: { text: full } }).catch((e) => { setBusy(false); setError((e as Error).message); });
    setError("");
  };

  const confirm = (id: string, allow: boolean) => taskId && api(`/api/tasks/${taskId}/confirm`, { body: { id, allow } });

  const usePrompt = (p: Prompt) => {
    const extra = p.placeholders.filter((x) => x !== "site");
    if (extra.length > 0) setPlaceholderPrompt(p);
    else void startTask({ promptId: p.id, text: contextOnly(pointers) });
  };

  /** Canvas and review buttons: one LiteCMS tool each, no model. */
  const act = async (action: string, body: Record<string, unknown>, done: string) => {
    try {
      await api("/api/actions", { body: { site, action, ...body } });
      setNotice({ text: done, tone: "ok" });
      afterChange();
      return true;
    } catch (e) {
      const msg = (e as Error).message;
      if (/StepUpRequired/.test(msg)) {
        const cfg = await api<{ stepUpUrl: string }>("/api/auth-config").catch(() => null);
        setNotice({ text: "Confirm it's you in LiteCMS, then press the button again.", stepUp: cfg?.stepUpUrl });
      } else setNotice({ text: msg, tone: "error" });
      return false;
    }
  };

  const point = (p: Pointer) => { setPointers((list) => [...list.filter((x) => x.key !== p.key && !x.key.startsWith("block:")), p]); setPane("chat"); };
  const newChat = () => { void closeTask(); setChat([]); setSaved(null); setPointers((p) => p.filter((x) => x.key.startsWith("item:"))); };
  const startFresh = () => {
    const item = chatItemRef.current;
    setSaved(null);
    void api(`/api/chats?site=${encodeURIComponent(site)}${item ? `&item=${encodeURIComponent(item)}` : ""}`, { method: "DELETE" }).catch(() => {});
  };
  const chatAbout = chatItem && detail?.item.id === chatItem ? `“${detail.item.name}”` : chatItem ? "this page" : null;

  return (
    <div className={`studio ${mode}`}>
      <header className="top">
        <span className="brand">LiteCMS <b>Studio</b></span>
        <select aria-label="Site" value={site} onChange={(e) => { setSite(e.target.value); void closeTask(); setChat([]); setSaved(null); setChatItem(null); setDetail(null); setOpenItem(null); setPointers([]); }}>
          {sites.map((s) => <option key={s.site} value={s.site}>{s.name}</option>)}
        </select>
        <span className="sp" />
        {canApprove && (
          <div className="seg" role="group" aria-label="View">
            <button className={mode === "author" ? "on" : ""} onClick={() => setMode("author")}>Author</button>
            <button className={mode === "approver" ? "on" : ""} onClick={() => setMode("approver")}>
              Approver{work?.queue?.length ? ` (${work.queue.length})` : ""}
            </button>
            {isSiteAdmin && <button className={mode === "admin" ? "on" : ""} onClick={() => setMode("admin")}>Admin</button>}
          </div>
        )}
        <button className="btn ghost hide-sm" onClick={() => setShowSettings(true)}>Settings</button>
        <button className="av" title={`${me.user.email} · Settings`} aria-label="Account and settings" onClick={() => setShowSettings(true)}>{(me.user.name || me.user.email || "?").slice(0, 1).toUpperCase()}</button>
        <button className="btn ghost hide-sm" onClick={onSignOut}>Sign out</button>
      </header>

      {mode === "author" ? (
        <>
          <nav className="mtabs">
            {(["nav", "chat", "canvas"] as Pane[]).map((p) => (
              <button key={p} className={pane === p ? "on" : ""} onClick={() => setPane(p)}>{{ nav: "Navigator", chat: "Chat", canvas: "Canvas" }[p]}</button>
            ))}
          </nav>
          <div className={`panes ${navCollapsed ? "nav-collapsed" : ""}`}>
            <Navigator site={site} work={work} tick={treeTick} openItem={openItem} openPath={detail?.item.path ?? null} visible={pane === "nav"}
              collapsed={navCollapsed} onCollapse={setNavCollapsed} onOpen={(id, name) => open(id, { label: name })} />
            <section className={`pane chat-pane ${pane === "chat" ? "show" : ""}`}>
              <div className="ph">
                <div className="grow"><h2>Chat</h2><div className="meta">{chatAbout ? `About ${chatAbout} · opening another page starts a new chat` : "General · it follows the first page it opens"}</div></div>
                {usageSt && <button className={`chip usage-chip ${usageSt.blocked ? "blocked" : usageSt.warn ? "warn" : ""}`} title={`${usageSt.used.toLocaleString()} of ${usageSt.allowance.toLocaleString()} tokens this month`}
                  onClick={() => setShowSettings(true)}>{fmtTokens(usageSt.used)} / {fmtTokens(usageSt.allowance)}</button>}
                {busy && taskId && <button className="chip" onClick={() => api(`/api/tasks/${taskId}/interrupt`, { method: "POST" })}>Stop</button>}
                {(taskId || chat.length > 0) && <button className="chip" onClick={newChat}>New chat</button>}
              </div>
              {usageSt?.blocked && <div className="error banner">You've used this month's AI allowance. It resets on {usageSt.resetsOn}, or an Admin can raise it in Settings.</div>}
              {me.aiReady === false && <div className="error banner">Studio has no AI key yet. A global Admin adds it in Settings → AI key and allowances.</div>}
              {chat.length === 0 && saved
                ? <SavedChatView chat={saved} onContinue={() => setChat([...savedItems(saved), { kind: "info", text: "Continue below: the AI gets a short summary of this chat, not all of it." }])} onFresh={startFresh} />
                : chat.length === 0
                ? <Start prompts={prompts} siteName={sites.find((s) => s.site === site)?.name ?? site} onPrompt={usePrompt} onSend={send} />
                : <Chat items={chat} busy={busy} onConfirm={confirm} onSend={send} />}
              {error && <div className="error banner">{error}</div>}
              <Composer busy={busy} hasTask={!!taskId} pointers={pointers} onSend={send}
                onDrop={(key) => setPointers((p) => p.filter((x) => x.key !== key))} />
            </section>
            <Canvas visible={pane === "canvas"} detail={detail} error={detailError} openItem={openItem} roles={roles} taskChanges={taskChanges}
              pointers={pointers} onPoint={point} onAct={act} onReload={() => openItem && loadItem(openItem)}
              onAsk={(text) => { setPane("chat"); void send(text); }} onSettled={afterChange} />
          </div>
        </>
      ) : mode === "admin" ? (
        <AdminConsole site={site} meId={me.user.id} onOpenPage={(id, name) => { setMode("author"); open(id, { label: name }); }} />
      ) : (
        <Approver site={site} queue={work?.queue ?? []} spots={work?.spots ?? null} onAct={act}
          onAskAi={(item) => startTask({ text: `Review the submission for ${item}: summarise what changed, the check results and which live pages are affected. Don't approve until I say so.` })} />
      )}

      {notice && (
        <div className={`toast ${notice.tone ?? ""}`} role="status">
          {notice.text}
          {notice.stepUp && <> <a href={`${notice.stepUp}?return=/step-up/done`} target="_blank" rel="noopener">Confirm in LiteCMS</a></>}
          <button className="x" aria-label="Dismiss" onClick={() => setNotice(null)}>×</button>
        </div>
      )}
      {showSettings && <Settings site={site} email={me.user.email} onSignOut={onSignOut} onClose={() => setShowSettings(false)} />}
      {placeholderPrompt && (
        <PlaceholderForm prompt={placeholderPrompt} onCancel={() => setPlaceholderPrompt(null)}
          onSubmit={(args) => { setPlaceholderPrompt(null); void startTask({ promptId: placeholderPrompt.id, args, text: contextOnly(pointers) }); }} />
      )}
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// Navigator: read-only. Three views (pages, content, my work), one line per item, a status dot instead of a badge.
// Clicking opens the item in the canvas and points at it in chat.
// ------------------------------------------------------------------------------------------------------------------

type NavView = "pages" | "content" | "mine";

function Navigator({ site, work, tick, openItem, openPath, visible, collapsed, onCollapse, onOpen }: {
  site: string; work: any; tick: number; openItem: string | null; openPath: string | null; visible: boolean;
  collapsed: boolean; onCollapse: (c: boolean) => void; onOpen: (id: string, name: string) => void;
}) {
  const [view, setView] = useState<NavView>(() => (readStore("studio.nav") as NavView) || "pages");
  const [q, setQ] = useState("");
  const [hits, setHits] = useState<any[] | null>(null);
  const [roots, setRoots] = useState<Record<string, TreeNode | null>>({});
  const [rootError, setRootError] = useState("");

  useEffect(() => { writeStore("studio.nav", view); }, [view]);
  useEffect(() => {
    if (!site) return;
    setRootError("");
    Promise.all(["/web", "/data"].map((p) => api<TreeNode>(`/api/tree?site=${encodeURIComponent(site)}&path=${p}&depth=2`).catch(() => null)))
      .then(([web, data]) => { setRoots({ web, data }); if (!web && !data) setRootError("Couldn't load the content tree."); });
  }, [site, tick]);
  useEffect(() => {
    if (!q.trim()) { setHits(null); return; }
    const t = setTimeout(() => {
      api<any[]>(`/api/search?site=${encodeURIComponent(site)}&q=${encodeURIComponent(q)}`).then(setHits).catch(() => setHits([]));
    }, 250);
    return () => clearTimeout(t);
  }, [q, site]);
  // Opening something from chat or search switches to the tab it lives in.
  useEffect(() => {
    if (!openPath || view === "mine") return;
    if (openPath.startsWith("/data") && view !== "content") setView("content");
    else if (openPath.startsWith("/web") && view !== "pages") setView("pages");
  }, [openPath]); // eslint-disable-line react-hooks/exhaustive-deps

  const mine: Array<[string, string, any[]]> = [
    ["Returned", "returned", [...(work?.work?.returnedByAgent ?? []), ...(work?.work?.rejected ?? [])]],
    ["In AI review", "review", work?.work?.inReview ?? []],
    ["Awaiting approval", "review", work?.work?.pending ?? []],
    ["Drafts", "draft", work?.work?.drafts ?? []],
  ];
  const mineCount = mine.reduce((n, [, , l]) => n + l.length, 0);
  const returned = mine[0][2].length;

  if (collapsed) return (
    <section className={`pane nav-pane rail ${visible ? "show" : ""}`}>
      <button className="rail-btn" aria-label="Show navigator" title="Show navigator" onClick={() => onCollapse(false)}>»</button>
      {mineCount > 0 && <button className="rail-btn" title={`My work: ${mineCount}`} onClick={() => { setView("mine"); onCollapse(false); }}>
        <span className={`cnt ${returned ? "err" : ""}`}>{mineCount}</span></button>}
    </section>
  );

  return (
    <section className={`pane nav-pane ${visible ? "show" : ""}`}>
      <div className="nav-head">
        <div className="tabs3" role="tablist" aria-label="Navigator view">
          {(["pages", "content", "mine"] as NavView[]).map((v) => (
            <button key={v} role="tab" aria-selected={view === v} className={view === v ? "on" : ""} onClick={() => { setView(v); setQ(""); }}>
              {{ pages: "Pages", content: "Content", mine: "Mine" }[v]}
              {v === "mine" && mineCount > 0 && <em className={`cnt ${returned ? "err" : ""}`}>{mineCount}</em>}
            </button>
          ))}
        </div>
        <button className="icon-btn hide-sm" aria-label="Hide navigator" title="Hide navigator" onClick={() => onCollapse(true)}>«</button>
      </div>
      <div className="search">
        <input type="search" placeholder={view === "content" ? "Search content" : view === "mine" ? "Search everything" : "Search pages"} aria-label="Search"
          value={q} onChange={(e) => setQ(e.target.value)} />
      </div>
      <div className="scrolly tree">
        {hits ? (
          <>
            {hits.length === 0 && <p className="note">No matches.</p>}
            {hits.map((h) => (
              <Row key={h.itemId + h.jsonPath} name={h.title} sub={h.url ?? h.path} state={h.state} title={h.snippet}
                on={openItem === h.itemId} onClick={() => onOpen(h.itemId, h.title)} />
            ))}
          </>
        ) : view === "mine" ? (
          <>
            {mineCount === 0 && <p className="note">Nothing in progress. Drafts, submissions and anything sent back to you show up here.</p>}
            {mine.map(([g, cls, list]) => list.length > 0 && (
              <div key={g}>
                <div className={`grp g-${cls}`}>{g} <span className="muted">{list.length}</span></div>
                {list.map((w: any) => (
                  <Row key={w.version.id} name={w.item.name} sub={w.item.url ?? w.item.path} stateClass={cls}
                    note={w.version?.state === "returned" ? "by AI Agent" : w.comments?.length ? `${w.comments.length} comment${w.comments.length > 1 ? "s" : ""}` : undefined}
                    on={openItem === w.item.id} onClick={() => onOpen(w.item.id, w.item.name)} />
                ))}
              </div>
            ))}
          </>
        ) : (
          <>
            {rootError && <p className="note error">{rootError}</p>}
            {view === "pages" && roots.web && <Branch site={site} node={roots.web} depth={-1} openItem={openItem} openPath={openPath} onOpen={onOpen} />}
            {view === "content" && roots.data && <Branch site={site} node={roots.data} depth={-1} openItem={openItem} openPath={openPath} onOpen={onOpen} />}
            {view === "pages" && roots.web?.childCount === 0 && <p className="note">No pages yet. Ask in chat to create one.</p>}
          </>
        )}
      </div>
      <div className="legend" aria-hidden="true">
        <span><i className="sdot s-live" />Live</span><span><i className="sdot s-livedraft" />Live, edited</span>
        <span><i className="sdot s-draft" />Draft</span><span><i className="sdot s-review" />Review</span><span><i className="sdot s-returned" />Returned</span>
      </div>
    </section>
  );
}

/** The tree. depth -1 is the invisible root; nodes open by default down to the item that's open in the canvas. */
function Branch({ site, node, depth, openItem, openPath, onOpen }: {
  site: string; node: TreeNode; depth: number; openItem: string | null; openPath: string | null; onOpen: (id: string, name: string) => void;
}) {
  const [kids, setKids] = useState<TreeNode[] | null>(node.children ?? null);
  const onPath = !!openPath && openPath.startsWith(node.item.path + "/");
  // Small sections start open one level deep; big ones stay closed until clicked.
  const [expanded, setExpanded] = useState(depth < 0 || onPath || (depth === 0 && node.childCount > 0 && node.childCount <= 8));
  useEffect(() => { setKids(node.children ?? null); }, [node]);
  useEffect(() => { if (onPath) setExpanded(true); }, [onPath]);
  useEffect(() => {
    if (expanded && !kids && node.childCount > 0)
      api<TreeNode>(`/api/tree?site=${encodeURIComponent(site)}&path=${encodeURIComponent(node.item.path)}&depth=1`)
        .then((t) => setKids(t?.children ?? [])).catch(() => setKids([]));
  }, [expanded, kids, node, site]);

  const children = expanded && kids ? kids.filter((k) => !k.item.archived).map((k) => (
    <Branch key={k.item.id} site={site} node={k} depth={depth + 1} openItem={openItem} openPath={openPath} onOpen={onOpen} />
  )) : null;
  if (depth < 0) return <>{children}</>;

  const isFolder = node.item.kind === "section" || node.item.kind === "folder";
  return (
    <>
      <Row depth={depth} name={node.item.name} sub={node.item.url ?? node.item.path}
        state={isFolder ? undefined : node.item.latestState} live={!!node.item.liveVersionId} folder={isFolder}
        count={isFolder ? node.childCount : undefined}
        caret={node.childCount > 0 ? (expanded ? "open" : "closed") : undefined} onCaret={() => setExpanded(!expanded)}
        on={openItem === node.item.id} onClick={() => (isFolder ? setExpanded(!expanded) : onOpen(node.item.id, node.item.name))} />
      {children}
    </>
  );
}

/** One line: caret, status dot, name. The URL and status are in the tooltip; the canvas header shows them in full. */
function Row({ name, sub, state, live, stateClass, note, title, folder, count, depth = 0, caret, onCaret, on, onClick }: {
  name: string; sub?: string | null; state?: string | null; live?: boolean; stateClass?: string; note?: string; title?: string;
  folder?: boolean; count?: number; depth?: number; caret?: "open" | "closed"; onCaret?: () => void; on: boolean; onClick: () => void;
}) {
  const st = stateClass ? { cls: stateClass, text: "" } : state !== undefined ? statusOf(state, live) : null;
  const tip = [name, sub, st?.text, note, title].filter(Boolean).join(" · ");
  return (
    <div className={`trow ${on ? "on" : ""} ${folder ? "folder" : ""}`} style={{ paddingLeft: 6 + depth * 16 }}>
      {caret
        ? <button className="caret" aria-label={caret === "open" ? `Collapse ${name}` : `Expand ${name}`} aria-expanded={caret === "open"} onClick={onCaret}>
            <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true"><path d={caret === "open" ? "M1 3l4 4 4-4" : "M3 1l4 4-4 4"} fill="none" stroke="currentColor" strokeWidth="1.6" /></svg>
          </button>
        : <span className="caret" />}
      <button className="tname" title={tip} onClick={onClick} aria-current={on ? "page" : undefined}>
        {st && <i className={`sdot s-${st.cls}`} aria-label={st.text || undefined} />}
        <span className="nm">{name}</span>
        {note && <span className="nt">{note}</span>}
        {count !== undefined && <span className="nt">{count}</span>}
      </button>
    </div>
  );
}

function statusOf(state?: string | null, live?: boolean): { cls: string; text: string } {
  switch (state) {
    case "published": return { cls: "live", text: "Live" };
    case "pending_approval": return { cls: "review", text: "Awaiting approval" };
    case "in_review": return { cls: "review", text: "In AI review" };
    case "returned": return { cls: "returned", text: "Returned (by AI Agent)" };
    case "approved": return { cls: "review", text: "Approved" };
    case "rejected": return { cls: "returned", text: "Returned" };
    case "draft": return live ? { cls: "livedraft", text: "Live, with unpublished edits" } : { cls: "draft", text: "Draft, not live" };
    default: return { cls: "draft", text: (state ?? "").replace(/_/g, " ") };
  }
}

function Badge({ state, live }: { state?: string | null; live?: boolean }) {
  const { cls, text } = statusOf(state, live);
  return <span className={`badge b-${cls}`}>{cls === "livedraft" ? "Live · draft" : text.split(",")[0]}</span>;
}

// ------------------------------------------------------------------------------------------------------------------
// Chat
// ------------------------------------------------------------------------------------------------------------------

function Start({ prompts, siteName, onPrompt, onSend }: { prompts: Prompt[]; siteName: string; onPrompt: (p: Prompt) => void; onSend: (t: string) => void }) {
  const starters = prompts.filter((p) => p.starter);
  const others = prompts.filter((p) => !p.starter).slice(0, 8);
  return (
    <div className="scrolly start">
      <h3>What do you want to work on?</h3>
      <p className="muted">Describe it in your own words. LiteCMS works out where it lives.</p>
      <div className="cards">
        {starters.map((p) => (
          <button key={p.id} className="card-btn" onClick={() => onPrompt(p)}><b>{p.title}</b><span>{firstLine(p.body.replace(/\{site\}/g, siteName).replace(/\{[a-z_]+\}/g, "…"))}</span></button>
        ))}
        {starters.length === 0 && <button className="card-btn" onClick={() => onSend("Create a new page")}><b>Create a page</b><span>New URL, title and description</span></button>}
      </div>
      {others.length > 0 && (
        <>
          <div className="grp flush">Common prompts</div>
          <div className="qr">{others.map((p) => <button key={p.id} className="chip" onClick={() => onPrompt(p)}>{p.title}</button>)}</div>
        </>
      )}
    </div>
  );
}

type SavedChat = { site: string; item: string | null; title: string; updatedAt: string; lines: Array<{ kind: "user" | "assistant" | "tool" | "info"; text: string; ok?: boolean }> };
type UsageStatus = { used: number; allowance: number; percent: number; warn: boolean; blocked: boolean; resetsOn: string };

function savedItems(c: SavedChat): ChatItem[] {
  return c.lines.map((l, i): ChatItem => l.kind === "tool"
    ? { kind: "tool", id: `saved-${i}`, name: "", summary: l.text, status: l.ok === false ? "error" : "ok" }
    : l.kind === "info" ? { kind: "info", text: l.text, tone: "error" } : { kind: l.kind, text: l.text });
}

function SavedChatView({ chat, onContinue, onFresh }: { chat: SavedChat; onContinue: () => void; onFresh: () => void }) {
  return (
    <div className="scrolly saved">
      <div className="saved-head">
        <div><b>Your last chat about this page</b><small className="muted"> · {new Date(chat.updatedAt).toLocaleString()}</small></div>
        <p className="small muted">Saved, not sent to the AI. Continue it (the AI gets a short summary) or start fresh.</p>
        <div className="actions flat"><button className="btn pri" onClick={onContinue}>Continue</button><button className="btn ghost" onClick={onFresh}>Start fresh</button></div>
      </div>
      <Chat items={savedItems(chat)} busy={false} onConfirm={() => {}} onSend={() => {}} />
    </div>
  );
}

function Chat({ items, busy, onConfirm, onSend }: { items: ChatItem[]; busy: boolean; onConfirm: (id: string, allow: boolean) => void; onSend: (text: string) => void }) {
  const end = useRef<HTMLDivElement>(null);
  // Braces matter: scrollIntoView returns a Promise in current browsers, and an effect's return value is its cleanup.
  useEffect(() => { void end.current?.scrollIntoView({ behavior: "smooth" }); }, [items]);
  return (
    <div className="scrolly msgs">
      {items.map((i, n) => {
        switch (i.kind) {
          case "user": return <div key={n} className="m me">{i.text}</div>;
          case "assistant": return <div key={n} className="m ai">{i.text}</div>;
          case "info": return <div key={n} className={`info ${i.tone ?? ""}`}>{i.text}</div>;
          case "step_up": return (
            <div key={n} className="confirm">
              <div><strong>Confirm it's you</strong> to {i.action.replace(/_/g, " ")}: publishing and admin changes need a passkey or authenticator check from the last 15 minutes.</div>
              <div className="actions">
                <a className="btn pri" href={`${i.url}?return=/step-up/done`} target="_blank" rel="noopener">Confirm in LiteCMS</a>
                <button className="btn ghost" onClick={() => onSend("Done, I confirmed it's me. Please try again.")}>I've confirmed, retry</button>
              </div>
            </div>
          );
          case "tool":
            return (
              <div key={n} className={`tool ${i.status}`} title={i.result}>
                <span className="dot" /> <span>{i.summary}{i.result && i.status !== "running" ? <span className="muted"> — {i.result}</span> : null}</span>
              </div>
            );
          case "confirm":
            return (
              <div key={n} className={`confirm ${i.state}`}>
                <div><strong>Confirm:</strong> {i.summary}</div>
                <details><summary className="small muted">Details</summary><pre>{JSON.stringify(i.args, null, 2)}</pre></details>
                {i.state === "open" ? (
                  <div className="actions">
                    <button className="btn pri" onClick={() => onConfirm(i.id, true)}>{i.tool.startsWith("approve") || i.tool === "publish" ? "Yes, do it" : "Confirm"}</button>
                    <button className="btn ghost" onClick={() => onConfirm(i.id, false)}>Decline</button>
                  </div>
                ) : <div className="small muted">{i.state === "allowed" ? "Confirmed" : "Declined"}</div>}
              </div>
            );
        }
      })}
      {busy && <div className="typing muted">Working…</div>}
      <div ref={end} />
    </div>
  );
}

function Composer({ busy, hasTask, pointers, onSend, onDrop }: {
  busy: boolean; hasTask: boolean; pointers: Pointer[]; onSend: (t: string) => void; onDrop: (key: string) => void;
}) {
  const [text, setText] = useState("");
  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    if (!text.trim() || busy) return;
    onSend(text.trim());
    setText("");
  };
  return (
    <div className="comp">
      {pointers.length > 0 && (
        <div className="ctx">
          {pointers.map((p) => <button key={p.key} className="chip ctx-chip" title="Remove from context" onClick={() => onDrop(p.key)}>{p.label} ×</button>)}
        </div>
      )}
      <form className="row" onSubmit={submit}>
        <textarea value={text} aria-label="Message"
          placeholder={pointers.some((p) => p.key.startsWith("block:")) ? "What should change in this block?" : hasTask ? "Reply…" : "Ask LiteCMS to create or change something…"}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={(e) => { if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); submit(e); } }} rows={2} />
        <button className="btn pri" disabled={!text.trim() || busy}>Send</button>
      </form>
      <div className="hint">Click a block in the preview to point at it. Enter to send, Shift+Enter for a new line.</div>
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// Canvas: proof. Preview (pickable), blocks, changes, checks, JSON, history, and one-click actions.
// ------------------------------------------------------------------------------------------------------------------

type CanvasTab = "preview" | "review" | "brief" | "blocks" | "changes" | "checks" | "json" | "history";

function Canvas({ visible, detail, error, openItem, roles, taskChanges, pointers, onPoint, onAct, onReload, onAsk, onSettled }: {
  visible: boolean; detail: ItemDetail | null; error: string; openItem: string | null; roles: string[];
  taskChanges: { summary?: string; diff: DiffEntry[] } | null; pointers: Pointer[];
  onPoint: (p: Pointer) => void; onAct: (action: string, body: Record<string, unknown>, done: string) => Promise<boolean>; onReload: () => void;
  onAsk: (text: string) => void; onSettled: () => void;
}) {
  const [tab, setTab] = useState<CanvasTab>("preview");
  const [diff, setDiff] = useState<DiffEntry[] | null>(null);
  const item = detail?.item;
  const latest = detail?.latest;
  const live = detail?.live;
  const checks = detail?.checks;
  const review = detail?.review ?? null;
  const reviewing = latest?.state === "in_review";

  // While agents review, refresh every 3 s; when they finish, show the result and refresh the navigator.
  const wasReviewing = useRef(false);
  useEffect(() => {
    if (reviewing) { wasReviewing.current = true; const t = setInterval(onReload, 3000); return () => clearInterval(t); }
    if (wasReviewing.current) { wasReviewing.current = false; setTab("review"); onSettled(); }
  }, [reviewing]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => { setDiff(null); }, [latest?.id, live?.id]);
  useEffect(() => {
    if (tab !== "changes" || diff || !latest || !live || latest.id === live.id) return;
    api<any>(`/api/diff?from=${live.id}&to=${latest.id}`).then((d) => setDiff(d?.diff ?? d?.changes ?? (Array.isArray(d) ? d : []))).catch(() => setDiff([]));
  }, [tab, diff, latest, live]);

  const pointBlock = useCallback((blockId: string | null, include: string | null, text: string) => {
    if (!detail) return;
    const found = blockId ? findBlock(detail.fields, blockId) : null;
    if (found) onPoint(blockPointer(detail, found.zone, found.index, found.block, text));
    else if (include) onPoint({ key: `block:${include}`, label: `Shared item ${include}`, brief: `The shared item ${include}, included on ${detail.item.url ?? detail.item.path}. Changing it changes every page that uses it; ask before editing it in place.` });
  }, [detail, onPoint]);

  if (!openItem) return (
    <section className={`pane canvas ${visible ? "show" : ""}`}>
      <div className="ph"><div><h2>Nothing open</h2><div className="meta">Pick something in the navigator, or ask in chat</div></div></div>
      <div className="empty">The canvas shows proof: a live preview of the draft, its zones and blocks, what changed, the checks and the history.</div>
    </section>
  );

  const changes = taskChanges?.diff?.length ? taskChanges.diff : diff;
  const isAuthor = roles.includes("author") || roles.includes("admin");
  const isApprover = roles.includes("approver") || roles.includes("admin");
  const state = latest?.state ?? "";
  const selectedBlock = pointers.find((p) => p.key.startsWith("block:"))?.key.slice(6);

  return (
    <section className={`pane canvas ${visible ? "show" : ""}`}>
      <div className="ph">
        <div className="grow">
          <h2>{item ? item.name : "Loading…"}</h2>
          {item && <div className="meta">{item.url ?? item.path}{latest ? ` · v${latest.versionNo}` : ""}{live && latest && live.id !== latest.id ? ` (live v${live.versionNo})` : ""}{item.schema ? ` · ${item.schema}` : ""}</div>}
        </div>
        {item && <Badge state={state} live={!!live} />}
      </div>
      <nav className="ctabs" role="tablist">
        {(["preview", "review", "brief", "blocks", "changes", "checks", "json", "history"] as CanvasTab[]).map((t) => (
          <button key={t} role="tab" aria-selected={tab === t} className={tab === t ? "on" : ""} onClick={() => setTab(t)}>
            {{ preview: "Preview", review: "AI review", brief: "Brief", blocks: "Zones and blocks", changes: "Changes", checks: "Checks", json: "JSON", history: "History" }[t]}
            {t === "review" && reviewDot(review, latest?.id)}
            {t === "brief" && review?.briefMissing?.length ? <em className="cnt warn">!</em> : null}
            {t === "checks" && checks ? <em className={checks.errors ? "cnt err" : checks.warnings ? "cnt warn" : "cnt"}>{checks.errors || checks.warnings || "✓"}</em> : null}
            {t === "changes" && changes?.length ? <em className="cnt">{changes.length}</em> : null}
          </button>
        ))}
      </nav>
      <div className="scrolly canvas-body">
        {error && <p className="pad error">{error} <button className="btn ghost" onClick={onReload}>Retry</button></p>}
        {!detail && !error && <p className="pad muted">Loading…</p>}
        {detail && tab === "preview" && <PickablePreview detail={detail} selected={selectedBlock} onPick={pointBlock} onReload={onReload} />}
        {detail && tab === "blocks" && <Blocks detail={detail} selected={selectedBlock} onPick={(z, i, b) => onPoint(blockPointer(detail, z, i, b, ""))} />}
        {detail && tab === "changes" && (
          !live ? <p className="pad muted">Not live yet, so everything is new. The JSON tab shows the full draft.</p>
          : latest?.id === live.id && !taskChanges ? <p className="pad muted">The latest version is the live one. Nothing pending.</p>
          : <Changes data={changes ? { summary: taskChanges?.summary ?? `v${live.versionNo} (live) → v${latest?.versionNo}`, diff: changes } : null} />
        )}
        {detail && tab === "review" && <ReviewPanel status={review} latestNo={latest?.versionNo} />}
        {detail && tab === "brief" && <BriefView status={review} />}
        {detail && tab === "checks" && <ChecksView data={checks ?? null} />}
        {detail && tab === "json" && <CopyBlock text={JSON.stringify({ fields: detail.fields, meta: detail.meta }, null, 2)} />}
        {detail && tab === "history" && (
          <ul className="hist">
            {detail.versions.map((v) => {
              const isLive = v.id === live?.id;
              const canRestore = isApprover && !isLive && (v.state === "archived" || v.state === "published");
              return (
                <li key={v.id}>
                  <span className="grow">v{v.versionNo} {isLive && <span className="badge b-live">Live</span>} {v.id === latest?.id && !isLive && <Badge state={v.state} />}
                    <small>{v.state.replace(/_/g, " ")} · {v.createdBy} · {new Date(v.updatedAt).toLocaleString()}{v.submitNote ? ` · “${v.submitNote}”` : ""}</small>
                  </span>
                  {canRestore && <ConfirmButton label="Make live again" confirm={`Make v${v.versionNo} live again?`}
                    onYes={() => onAct("rollback", { item: item!.id, toVersion: v.id }, `Rolled back to v${v.versionNo}.`)} />}
                </li>
              );
            })}
          </ul>
        )}
      </div>
      {item && (
        <div className="acts">
          {isAuthor && (state === "draft" || state === "rejected") && review?.briefMissing?.length ? (
            <button className="btn pri" onClick={() => onAsk(`Help me write the brief for ${item.url ?? item.name}: ask me only what you can't tell from the page, then save it with set_brief.`)}>
              Write the brief
            </button>
          ) : isAuthor && (state === "draft" || state === "rejected") && (
            <ConfirmButton primary label="Submit for AI review" confirm={`Submit v${latest?.versionNo}? AI agents check it first.`}
              onYes={async () => { const ok = await onAct("submit", { item: item.id }, "Submitted. AI agents are reviewing it now."); if (ok) setTab("review"); return ok; }} />
          )}
          {isAuthor && state === "returned" && (
            <button className="btn pri" onClick={() => onAsk(`The AI Agent returned ${item.url ?? item.name} v${latest?.versionNo}. Read get_review, fix every failed check (ask me if a fix needs my input, e.g. a missing source), then submit it again.`)}>
              Fix with AI
            </button>
          )}
          {isAuthor && (state === "pending_approval" || state === "in_review") && (
            <ConfirmButton label="Withdraw" confirm="Pull it back to draft?" onYes={() => onAct("withdraw", { item: item.id }, "Withdrawn to draft.")} />
          )}
          {state === "in_review" && <span className="meta"><span className="spin" /> AI agents reviewing v{latest?.versionNo}…</span>}
          {state === "pending_approval" && (isAuthor || isApprover) && detail?.review?.latest?.dimensions?.some((d) => d.error) && (
            <ConfirmButton label="Run AI review again" confirm="Send this version back through AI review? Use it once the review key or provider problem is fixed."
              onYes={async () => { const ok = await onAct("rerun_review", { item: item.id }, "Sent back to AI review."); if (ok) setTab("review"); return ok; }} />
          )}
          {state === "pending_approval" && <span className="meta">Waiting for an Approver</span>}
          {isApprover && !!live && (
            <ConfirmButton danger label="Unpublish" confirm={`Take ${item.url ?? item.name} down?`} onYes={() => onAct("unpublish", { item: item.id }, "Unpublished.")} />
          )}
          {detail?.preview?.url && <a className="btn ghost" href={detail.preview.url} target="_blank" rel="noreferrer">Open preview ↗</a>}
          <span className="sp" />
          <span className="meta hide-sm">Buttons call LiteCMS directly · no tokens</span>
        </div>
      )}
    </section>
  );
}

function PickablePreview({ detail, selected, onPick, onReload }: {
  detail: ItemDetail; selected?: string; onPick: (block: string | null, include: string | null, text: string) => void; onReload: () => void;
}) {
  const [device, setDevice] = useState<"desktop" | "mobile">("desktop");
  const frame = useRef<HTMLIFrameElement>(null);
  const box = useRef<HTMLDivElement>(null);
  const [scale, setScale] = useState(0.5);
  const preview = detail.preview;
  const expired = preview?.expiresAt ? new Date(preview.expiresAt).getTime() < Date.now() : false;

  useEffect(() => {
    const onMsg = (e: MessageEvent) => {
      if (e.source !== frame.current?.contentWindow || e.data?.source !== "litecms-preview" || e.data?.kind !== "block") return;
      onPick(typeof e.data.block === "string" ? e.data.block : null, typeof e.data.include === "string" ? e.data.include : null, String(e.data.text ?? ""));
    };
    addEventListener("message", onMsg);
    return () => removeEventListener("message", onMsg);
  }, [onPick]);

  useEffect(() => {
    const el = box.current;
    if (!el) return;
    const ro = new ResizeObserver(() => setScale(Math.min(1, (el.clientWidth - 28) / (device === "mobile" ? 390 : 1280))));
    ro.observe(el);
    return () => ro.disconnect();
  }, [device]);

  if (!preview?.url) return <p className="pad muted">No preview for this item (content items render inside the pages that use them).</p>;
  const w = device === "mobile" ? 390 : 1280;
  const src = preview.url + (preview.url.includes("?") ? "&" : "?") + "pick=1";
  return (
    <div className="preview">
      <div className="toolbar">
        <div className="seg sm">
          <button className={device === "desktop" ? "on" : ""} onClick={() => setDevice("desktop")}>Desktop</button>
          <button className={device === "mobile" ? "on" : ""} onClick={() => setDevice("mobile")}>Mobile</button>
        </div>
        <button className="btn ghost" onClick={onReload}>Refresh</button>
        {selected && <span className="meta">Pointing at block {selected}</span>}
        {expired && <span className="meta error">Link expired, refresh</span>}
      </div>
      <div className="stage" ref={box}>
        <div className="frame" style={{ width: w * scale, height: 900 * scale }}>
          {/* Scripts on (the picker), but an opaque origin: the preview can't reach Studio's cookies or DOM. */}
          <iframe ref={frame} title="Preview" src={src} sandbox="allow-scripts allow-popups"
            style={{ width: w, height: 900, transform: `scale(${scale})` }} />
        </div>
      </div>
    </div>
  );
}

function Blocks({ detail, selected, onPick }: { detail: ItemDetail; selected?: string; onPick: (zone: string, index: number, block: any) => void }) {
  const zones = Object.entries((detail.fields?.zones ?? {}) as Record<string, any[]>);
  if (zones.length === 0) return <p className="pad muted">This item has no zones. Its fields are in the JSON tab.</p>;
  return (
    <div className="pad">
      {zones.map(([z, blocks]) => (
        <div key={z} className="zone">
          <h4>Zone: {z}</h4>
          {(blocks ?? []).length === 0 && <p className="note">Empty</p>}
          {(blocks ?? []).map((b, i) => (
            <button key={b.id ?? i} className={selected === b.id ? "on" : ""} onClick={() => onPick(z, i, b)}>
              <span><b>{b.type}</b> <span className="muted">{blockText(b)}</span></span>
              <span className="meta">{b.ref ? "shared" : "inline"}</span>
            </button>
          ))}
        </div>
      ))}
      <p className="meta">Click a block to point at it in chat.</p>
    </div>
  );
}

function Changes({ data }: { data: { summary?: string; diff: DiffEntry[] } | null }) {
  if (!data) return <p className="pad muted">Loading changes…</p>;
  if (!data.diff.length) return <p className="pad muted">No field changes.</p>;
  return (
    <div className="pad">
      {data.summary && <p><strong>{data.summary}</strong></p>}
      <ul className="diff">
        {data.diff.map((d, i) => (
          <li key={i} className={d.op}>
            <code>{d.path}</code> <span className="op">{d.op}</span>
            {d.before !== undefined && d.before !== null && <div className="before">{short(d.before)}</div>}
            {d.after !== undefined && d.after !== null && <div className="after">{short(d.after)}</div>}
          </li>
        ))}
      </ul>
    </div>
  );
}

function ChecksView({ data }: { data: Checks | null }) {
  if (!data) return <p className="pad muted">Check results (schema, links, SEO, accessibility, policy) appear here.</p>;
  if (!data.findings?.length) return <p className="pad ok">All checks pass.</p>;
  return (
    <ul className="checks pad">
      {data.findings.map((f, i) => (
        <li key={i} className={f.severity}>
          <span className="sev">{f.severity}</span> <strong>{f.check}</strong> {f.message}
          {f.path && <div className="small muted"><code>{f.path}</code></div>}
        </li>
      ))}
    </ul>
  );
}

function CopyBlock({ text }: { text: string }) {
  const [done, setDone] = useState(false);
  return (
    <div className="pad">
      <button className="btn ghost" onClick={() => navigator.clipboard.writeText(text).then(() => { setDone(true); setTimeout(() => setDone(false), 1500); }, () => {})}>
        {done ? "Copied" : "Copy"}
      </button>
      <pre className="json">{text}</pre>
    </div>
  );
}

/** Two-step button: the confirmation lives in the button, so there's no model round-trip and no modal. */
function ConfirmButton({ label, confirm, onYes, primary, danger }: { label: string; confirm: string; onYes: () => Promise<boolean>; primary?: boolean; danger?: boolean }) {
  const [asking, setAsking] = useState(false);
  const [busy, setBusy] = useState(false);
  if (!asking) return <button className={`btn ${primary ? "pri" : danger ? "danger" : "ghost"}`} onClick={() => setAsking(true)}>{label}</button>;
  return (
    <span className="ask">
      <span>{confirm}</span>
      <button className={`btn ${danger ? "danger" : "pri"}`} disabled={busy} onClick={async () => { setBusy(true); await onYes(); setBusy(false); setAsking(false); }}>
        {busy ? "Working…" : "Yes"}
      </button>
      <button className="btn ghost" disabled={busy} onClick={() => setAsking(false)}>Cancel</button>
    </span>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// Approver: a review screen, not a conversation.
// ------------------------------------------------------------------------------------------------------------------

function Approver({ site, queue, spots, onAct, onAskAi }: {
  site: string; queue: any[]; spots: any | null; onAct: (action: string, body: Record<string, unknown>, done: string) => Promise<boolean>; onAskAi: (item: string) => void;
}) {
  const [sel, setSel] = useState<string | null>(null);
  const [review, setReview] = useState<any>(null);
  const [err, setErr] = useState("");
  const [note, setNote] = useState("");
  const current = queue.find((q) => q.item.id === sel) ?? queue[0];

  useEffect(() => {
    setReview(null);
    setErr("");
    setNote("");
    if (!current) return;
    api(`/api/review?site=${encodeURIComponent(site)}&item=${encodeURIComponent(current.version.id)}`).then(setReview).catch((e) => setErr((e as Error).message));
  }, [current?.version.id, site]); // eslint-disable-line react-hooks/exhaustive-deps

  const byCheck = useMemo(() => {
    const groups = new Map<string, { errors: number; warnings: number; info: number }>();
    for (const f of (review?.findings ?? []) as Array<{ check: string; severity: string }>) {
      const g = groups.get(f.check) ?? { errors: 0, warnings: 0, info: 0 };
      if (f.severity === "error") g.errors++; else if (f.severity === "warning") g.warnings++; else g.info++;
      groups.set(f.check, g);
    }
    return [...groups.entries()];
  }, [review]);

  return (
    <div className="appr">
      <section className="pane">
        <div className="ph"><h2>Review queue</h2><span className="sp" /><span className="badge b-review">{queue.length} waiting</span></div>
        <div className="scrolly">
          {queue.length === 0 && <p className="note">Nothing waiting. AI agents approve routine changes; only what needs a person lands here.</p>}
          {queue.map((q) => (
            <button key={q.version.id} className={`node ${current?.version.id === q.version.id ? "on" : ""}`} onClick={() => setSel(q.item.id)}>
              <span>{q.item.name}<span className="r">{q.item.url ?? q.item.path} · v{q.version.versionNo} · {Math.round(q.ageHours)}h</span>
                {q.whyHere && <span className="r why-r">{shortWhy(q.whyHere)}</span>}</span>
              <span className={`badge risk-${q.risk}`}>{q.risk}</span>
            </button>
          ))}
          {spots && <SpotCheckList spots={spots} onAct={onAct} />}
        </div>
      </section>
      <section className="pane">
        <div className="scrolly">
          {!current ? <div className="empty">All caught up.</div> : (
            <div className="rev">
              <h3>{current.item.name}</h3>
              <div className="meta">{current.item.url ?? current.item.path} · v{current.version.versionNo} · submitted by {current.submittedBy}
                {current.usedOnLivePages ? ` · used on ${current.usedOnLivePages} live page(s)` : ""}</div>
              {current.version.submitNote && <p className="quote">“{current.version.submitNote}”</p>}
              {current.whyHere && <div className="why"><b>Why it's here:</b> {current.whyHere}.</div>}
              {current.agentReview && <DimensionSummary review={current.agentReview} />}
              {err && <p className="error">{err}</p>}
              {!review && !err && <p className="muted">Loading the submission…</p>}
              {review && (
                <>
                  <h4>Draft checks</h4>
                  <div className="scores">
                    {byCheck.length === 0 && <div className="sc"><small>Checks</small><b>✓</b><small>All checks pass</small></div>}
                    {byCheck.map(([check, g]) => (
                      <div key={check} className={`sc ${g.errors ? "low" : ""}`}>
                        <small>{check}</small>
                        <b>{g.errors ? g.errors : g.warnings ? g.warnings : "✓"}</b>
                        <small>{g.errors ? `${g.errors} error(s)` : g.warnings ? `${g.warnings} warning(s)` : "OK"}{g.errors && g.warnings ? `, ${g.warnings} warning(s)` : ""}</small>
                      </div>
                    ))}
                  </div>
                  {(review.findings ?? []).length > 0 && <details><summary>All findings</summary><ChecksView data={{ errors: 0, warnings: 0, findings: review.findings }} /></details>}
                  <h4>Changes against live</h4>
                  <Changes data={{ diff: review.changes ?? [] }} />
                  {(review.affectedLivePages ?? []).length > 0 && (
                    <>
                      <h4>Live pages affected</h4>
                      <ul className="plain">{review.affectedLivePages.map((p: any) => <li key={p.itemId}>{p.title} <span className="muted">{p.url}</span></li>)}</ul>
                    </>
                  )}
                  {(review.comments ?? []).length > 0 && (
                    <>
                      <h4>Comments</h4>
                      <ul className="plain">{review.comments.map((c: any, i: number) => <li key={c.id ?? i}>{c.body} <span className="muted">{c.author ?? c.createdBy ?? ""}</span></li>)}</ul>
                    </>
                  )}
                  <textarea className="note-in" placeholder="Note to the author (required to request changes)" aria-label="Note to the author" value={note} onChange={(e) => setNote(e.target.value)} />
                  <div className="acts flat">
                    <ConfirmButton primary label={`Approve and publish v${current.version.versionNo}`} confirm={`Approve and publish v${current.version.versionNo} now? The approval applies to this exact version.`}
                      onYes={() => onAct("approve", { version: current.version.id, comment: note, publishNow: true }, "Approved and published.")} />
                    {note.trim()
                      ? <ConfirmButton label="Request changes" confirm="Send it back with your note?" onYes={() => onAct("reject", { version: current.version.id, reason: note }, "Sent back to the author.")} />
                      : <button className="btn ghost" disabled title="Write a note first">Request changes</button>}
                    {review.previewUrl && <a className="btn ghost" href={review.previewUrl} target="_blank" rel="noreferrer">Open preview ↗</a>}
                    <button className="btn ghost" onClick={() => onAskAi(current.item.id)}>Ask AI about it</button>
                  </div>
                </>
              )}
            </div>
          )}
        </div>
      </section>
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// AI review: the agents' verdict, every sub-check with its evidence, and the brief it was scored against.
// ------------------------------------------------------------------------------------------------------------------

const DIM_NAMES: Record<string, [string, string]> = {
  intent: ["Intent", "Does it do what the author asked?"],
  brand: ["Brand", "Does it sound like us?"],
  policy: ["Policy", "Is it correct and safe to say?"],
  ui: ["UI", "Does it render and work properly?"],
};

function reviewDot(status: ReviewStatus | null, latestId?: string) {
  const r = status?.latest;
  if (!r || r.versionId !== latestId) return null;
  const cls = r.status === "running" ? "warn" : r.outcome === "returned" ? "err" : r.outcome === "awaiting_approval" ? "warn" : "";
  return <i className={`dot-s ${cls}`} aria-hidden="true" />;
}

function shortWhy(why: string) { return why.split(":")[0].replace(/, and new URLs.*$/, ""); }

function verdictOf(status: ReviewStatus): { cls: string; title: string; text: string } {
  const r = status.latest!;
  if (status.state === "in_review" || r.status === "running")
    return { cls: "v-run", title: `AI review running on v${r.versionNo}`, text: "Intent first. Brand, policy and UI run in parallel once intent passes." };
  if (r.outcome === "returned") {
    const n = r.dimensions.reduce((a, d) => a + d.checks.filter((c) => !c.passed).length + (d.score != null && d.threshold != null && d.score < d.threshold && !d.skipped ? 1 : 0), 0);
    return { cls: "v-ret", title: "Returned (by AI Agent)", text: `${r.reason ?? `${n} problem(s)`}. Fix them, then submit again; the agents re-run on the new version.` };
  }
  if (r.outcome === "awaiting_approval") {
    // Only say "passed" when every check that ran passed; an unavailable scorer is not a pass.
    const unscored = r.dimensions.some((d) => d.error);
    const title = unscored ? "Not scored by AI · waiting for an Approver" : "Passed · waiting for an Approver";
    const fix = unscored && /no AI provider/i.test(r.reason ?? "")
      ? " To turn AI review on, set LITECMS_REVIEW_API_KEY in LiteCMS's .env (the review key is separate from Studio's AI key) and restart the mcp and worker containers."
      : "";
    return { cls: "v-await", title, text: `${r.reason ?? ""}.${fix}` };
  }
  if (r.outcome === "superseded") return { cls: "v-await", title: "Result discarded", text: r.reason ?? "The version changed while it was reviewed." };
  if (r.status === "failed") return { cls: "v-await", title: "Review failed", text: `${r.reason ?? ""} It will run again.` };
  return { cls: "v-ok", title: `Auto-approved by AI Agent · v${r.versionNo}`, text: "Every sub-check passed and this content needs no sign-off." };
}

function ReviewPanel({ status, latestNo }: { status: ReviewStatus | null; latestNo?: number }) {
  if (!status) return <p className="pad muted">AI review results appear here once the draft is submitted.</p>;
  const r = status.latest;
  if (!r) return (
    <div className="pad">
      <p className="muted">{status.reviewEnabled ? `No AI review yet for v${latestNo}. Submit it and four agents check intent, brand, policy and UI.` : "AI review is off for this site; submissions go straight to an Approver."}</p>
      <p className="small muted">{status.nextStep}</p>
    </div>
  );
  const v = verdictOf(status);
  return (
    <div className="rv pad">
      {!r.current && r.outcome !== "superseded" && (
        <div className="verdict v-await"><b>This review was for v{r.versionNo}</b><span>The draft has changed since (now v{latestNo}). Any edit needs a new review, so submit again.</span></div>
      )}
      <div className={`verdict ${v.cls}`}><b>{v.cls === "v-run" && <span className="spin" />} {v.title}</b><span>{v.text}</span></div>
      <div className="flow">
        {r.dimensions.map((d, i) => (
          <span key={d.dimension}>{i === 1 ? " → " : i > 1 ? " · " : ""}<em className={d.skipped ? "" : d.error ? "run" : d.passed ? "ok" : "bad"}>{DIM_NAMES[d.dimension]?.[0] ?? d.dimension}</em></span>
        ))}
      </div>
      {r.dimensions.map((d) => <Dimension key={d.dimension} d={d} />)}
      <p className="small muted">Bound to v{r.versionNo} · hash <code>{r.reviewHash.slice(0, 10)}</code>{r.model ? ` · ${r.model}` : ""}. The scorer saw only the brief and the draft.</p>
      {status.history.length > 0 && (
        <details><summary>Earlier reviews of this version ({status.history.length})</summary>
          <ul className="plain">{status.history.map((h) => <li key={h.runId}>{new Date(h.startedAt).toLocaleString()} · {h.outcome.replace(/_/g, " ")}{h.reason ? ` · ${h.reason}` : ""}</li>)}</ul>
        </details>
      )}
    </div>
  );
}

function Dimension({ d }: { d: DimensionView }) {
  const [name, q] = DIM_NAMES[d.dimension] ?? [d.dimension, ""];
  const below = d.score != null && d.threshold != null && d.score < d.threshold;
  return (
    <section className={`dim ${d.skipped ? "wait" : ""}`}>
      <header>
        <div><h4>{name}</h4><small>{q}</small></div>
        <div className="sc">
          {d.skipped ? <small>{d.note ?? "Not checked"}</small>
            : d.error ? <small className="warn-t">Scorer unavailable</small>
            : d.score != null ? <><b className={d.passed ? "ok-t" : "bad-t"}>{d.score}</b><small>threshold {d.threshold}{below ? " · too low" : ""}</small></>
            : <><b className={d.passed ? "ok-t" : "bad-t"}>{d.checks.filter((c) => c.passed).length}/{d.checks.length}</b><small>rules · run as code</small></>}
        </div>
      </header>
      {d.error && <div className="chk warn"><span className="ic">!</span><div>{d.error}<small>A person will check this instead.</small></div></div>}
      {d.checks.map((c, i) => (
        <div key={i} className={`chk ${c.passed ? "ok" : "bad"}`}>
          <span className="ic">{c.passed ? "✓" : "✕"}</span>
          <div>{c.name}<small>{c.evidence}{c.source ? ` · source: ${c.source}` : ""}{c.path ? <> · <code>{c.path}</code></> : null}</small></div>
        </div>
      ))}
    </section>
  );
}

function DimensionSummary({ review }: { review: ReviewView }) {
  return (
    <div className="scores">
      {review.dimensions.map((d) => (
        <div key={d.dimension} className={`sc ${!d.passed && !d.error ? "low" : ""}`}>
          <small>{DIM_NAMES[d.dimension]?.[0] ?? d.dimension}</small>
          <b>{d.error ? "–" : d.score ?? `${d.checks.filter((c) => c.passed).length}/${d.checks.length}`}</b>
          <small>{d.error ? "scorer unavailable" : d.passed ? (d.threshold != null ? `passed · threshold ${d.threshold}` : "rules pass") : "failed"}</small>
        </div>
      ))}
    </div>
  );
}

function BriefView({ status }: { status: ReviewStatus | null }) {
  const b = status?.brief ?? {};
  const rows: Array<[string, React.ReactNode]> = [
    ["Audience", b.audience], ["Purpose", b.purpose],
    ["Key points", b.key_points?.length ? <ul>{b.key_points.map((k, i) => <li key={i}>{k}</li>)}</ul> : null],
    ["Call to action", b.call_to_action], ["Length and format", b.length_and_format],
    ["Source documents", b.sources?.length ? <ul>{b.sources.map((k, i) => <li key={i}><code>{k}</code></li>)}</ul> : null],
    ["Embargo until", b.embargo_until ? new Date(b.embargo_until).toLocaleString() : null],
    ["Expires", b.expires_at ? new Date(b.expires_at).toLocaleString() : null],
  ];
  return (
    <div className="brief pad">
      {status?.briefMissing?.length ? <p className="warn-t">AI review needs: {status.briefMissing.join("; ")}.</p> : null}
      <dl>{rows.map(([k, v]) => <Fragment key={k}><dt>{k}</dt><dd>{v || <span className="muted">Not set</span>}</dd></Fragment>)}</dl>
      <p className="small muted">The intent agent scores the draft against this. It's versioned with the content. Ask in chat to change it.</p>
    </div>
  );
}

function SpotCheckList({ spots, onAct }: { spots: any; onAct: (action: string, body: Record<string, unknown>, done: string) => Promise<boolean> }) {
  const [note, setNote] = useState<Record<string, string>>({});
  const open: any[] = spots.open ?? [];
  const recent: any[] = (spots.recentAutoApproved ?? []).filter((r: any) => !open.some((o) => o.review.runId === r.review.runId)).slice(0, 8);
  return (
    <div className="spots">
      <div className="grp">Spot checks {open.length > 0 && <span className="badge b-review">{open.length}</span>}
        {spots.disagreementRate != null && <span className="muted small"> · disagree {Math.round(spots.disagreementRate * 100)}% of {spots.agreed + spots.disagreed}</span>}</div>
      {open.length === 0 && <p className="note">No auto-approvals picked for checking right now.</p>}
      {open.map((o: any) => (
        <div key={o.review.runId} className="spot">
          <b>{o.item.name}</b> <span className="muted small">{o.item.url ?? o.item.path} · v{o.versionNo}</span>
          <input aria-label="What did the agents miss?" placeholder="If you disagree: what did the agents miss?" value={note[o.review.runId] ?? ""}
            onChange={(e) => setNote((n) => ({ ...n, [o.review.runId]: e.target.value }))} />
          <span className="acts flat">
            <button className="btn ghost" onClick={() => onAct("spot_check", { review: o.review.runId, verdict: "agree" }, "Thanks: agreement recorded.")}>Agree</button>
            <button className="btn ghost" disabled={!note[o.review.runId]?.trim()} title="Write what they missed first"
              onClick={() => onAct("spot_check", { review: o.review.runId, verdict: "disagree", note: note[o.review.runId] }, "Disagreement recorded. Unpublish or roll back separately if it's wrong live.")}>Disagree</button>
          </span>
        </div>
      ))}
      {recent.length > 0 && <>
        <div className="grp">Auto-approved by AI Agent</div>
        <ul className="plain small">{recent.map((r: any) => <li key={r.review.runId}>{r.item.name} <span className="muted">v{r.versionNo} · {new Date(r.review.finishedAt ?? r.review.startedAt).toLocaleString()}</span></li>)}</ul>
      </>}
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// Settings and prompt placeholders (unchanged behaviour)
// ------------------------------------------------------------------------------------------------------------------

type SettingsTab = "you" | "ai" | "review";

function Settings({ site, email, onSignOut, onClose }: { site: string; email: string; onSignOut: () => void; onClose: () => void }) {
  const [s, setS] = useState<any>(null);
  const [tab, setTab] = useState<SettingsTab>("you");
  useEffect(() => { api("/api/settings?site=" + encodeURIComponent(site)).then(setS).catch(() => setS(null)); }, [site]);
  const tabs: Array<[SettingsTab, string]> = [["you", "You"], ...(s?.isStudioAdmin ? [["ai", "AI key and allowances"] as [SettingsTab, string]] : []),
    ...(s?.isSiteAdmin ? [["review", "Agent review"] as [SettingsTab, string]] : [])];
  // Agent review rules and standards are versioned now; they live in the Admin console, not here.
  return (
    <div className="modal" onClick={onClose}>
      <div className="card wide" onClick={(e) => e.stopPropagation()}>
        <h2>Settings</h2>
        {tabs.length > 1 && (
          <nav className="ctabs flat" role="tablist">
            {tabs.map(([t, l]) => <button key={t} role="tab" aria-selected={tab === t} className={tab === t ? "on" : ""} onClick={() => setTab(t)}>{l}</button>)}
          </nav>
        )}
        <div className="settings-body">
          {!s ? <p className="muted">Loading…</p>
            : tab === "you" ? <YouSettings s={s} />
            : tab === "ai" ? <AiAdmin />
            : <div><h3>Agent review moved to the Admin console</h3>
                <p className="small muted">Rules and brand/policy standards are versioned: propose a change, dry-run it on recent pages, and a different Admin approves it.
                  Every review is explained there too. Switch to <b>Admin</b> at the top of Studio.</p></div>}
        </div>
        <div className="actions"><button className="btn ghost" onClick={onClose}>Close</button><span className="sp" /><span className="meta">{email}</span><button className="btn ghost" onClick={onSignOut}>Sign out</button></div>
      </div>
    </div>
  );
}

function fmtTokens(n: number) { return n >= 1_000_000 ? `${+(n / 1_000_000).toFixed(2)}M` : n >= 1000 ? `${Math.round(n / 1000)}k` : String(n); }

function UsageBar({ u }: { u: { used: number; allowance: number; percent: number; warn: boolean; blocked: boolean; resetsOn: string } }) {
  return (
    <div className={`usage ${u.blocked ? "blocked" : u.warn ? "warn" : ""}`}>
      <div className="bar"><i style={{ width: `${Math.min(100, u.percent)}%` }} /></div>
      <small>{fmtTokens(u.used)} of {fmtTokens(u.allowance)} tokens this month · resets {u.resetsOn}{u.blocked ? " · limit reached" : u.warn ? " · over 80%" : ""}</small>
    </div>
  );
}

function YouSettings({ s }: { s: any }) {
  return (
    <>
      <h3>Your AI allowance</h3>
      <UsageBar u={s.usage} />
      <p className="small muted">Counted as input plus output tokens (and cache reads at a tenth). Opening another page starts a fresh chat, which keeps this low.</p>
      <h3>AI key</h3>
      <p className="small muted">{s.appKey.set ? `Studio runs on the application key (${s.appKey.hint}${s.appKey.setBy ? `, set by ${s.appKey.setBy}` : s.appKey.source === "env" ? ", from the server's environment" : ""}).` : "No application key yet. A global Admin sets it under AI key and allowances."}</p>
      <p className="small muted">Model {s.model} · up to {s.maxTurns} turns and ${s.taskBudgetUsd} per task. {s.note}</p>
    </>
  );
}

function AiAdmin() {
  const [d, setD] = useState<any>(null);
  const [key, setKey] = useState("");
  const [def, setDef] = useState("");
  const [edit, setEdit] = useState<Record<string, string>>({});
  const [msg, setMsg] = useState("");
  const load = useCallback(() => api("/api/admin").then((x) => { setD(x); setDef(String(x.defaultAllowance)); }).catch((e) => setMsg((e as Error).message)), []);
  useEffect(() => { void load(); }, [load]);
  const put = async (path: string, body: object, done: string) => {
    setMsg("");
    try { await api(path, { method: "PUT", body }); await load(); setMsg(done); return true; } catch (e) { setMsg((e as Error).message); return false; }
  };
  if (!d) return <p className="muted">{msg || "Loading…"}</p>;
  return (
    <>
      <h3>Application AI key</h3>
      <p className="small muted">{d.appKey.set ? `Set (${d.appKey.hint})${d.appKey.setBy ? ` by ${d.appKey.setBy}` : d.appKey.source === "env" ? " from STUDIO_ANTHROPIC_API_KEY" : ""}. Every user's chats run on it.` : "Not set: nobody can chat until it is."}</p>
      <div className="row">
        <input type="password" placeholder="sk-ant-…" value={key} onChange={(e) => setKey(e.target.value)} aria-label="Anthropic API key" />
        <button className="btn pri" disabled={!key} onClick={async () => { if (await put("/api/admin/app-key", { apiKey: key }, "Key saved.")) setKey(""); }}>Save</button>
        {d.appKey.source === "studio" && <button className="btn ghost" onClick={() => put("/api/admin/app-key", { apiKey: "" }, "Key removed.")}>Remove</button>}
      </div>
      <h3>Monthly allowance per user</h3>
      <div className="row">
        <input inputMode="numeric" value={def} onChange={(e) => setDef(e.target.value.replace(/[^0-9]/g, ""))} aria-label="Default monthly tokens" />
        <span className="small muted">tokens ({fmtTokens(Number(def) || 0)})</span>
        <button className="btn pri" disabled={!def || Number(def) === d.defaultAllowance} onClick={() => put("/api/admin/allowance", { default: true, tokens: Number(def) }, "Default allowance saved.")}>Save</button>
      </div>
      <h3>Usage in {d.month}</h3>
      {d.users.length === 0 ? <p className="small muted">Nobody has used Studio yet.</p> : (
        <table className="usage-table">
          <thead><tr><th>Person</th><th>Used</th><th>Allowance</th><th /></tr></thead>
          <tbody>
            {d.users.map((u: any) => (
              <tr key={u.userId} className={u.blocked ? "blocked" : u.warn ? "warn" : ""}>
                <td data-l="Person">{u.name || u.email}<small className="muted"> {u.email}</small></td>
                <td data-l="Used" className="num">{fmtTokens(u.used)} <small className="muted">{u.percent}%</small></td>
                <td data-l="Allowance" className="num">
                  <input inputMode="numeric" value={edit[u.userId] ?? String(u.allowance)} aria-label={`Allowance for ${u.email}`}
                    onChange={(e) => setEdit((x) => ({ ...x, [u.userId]: e.target.value.replace(/[^0-9]/g, "") }))} />
                  {u.custom ? <small className="muted"> custom</small> : null}
                </td>
                <td>
                  <button className="btn ghost" disabled={edit[u.userId] === undefined || edit[u.userId] === String(u.allowance)}
                    onClick={async () => { if (await put("/api/admin/allowance", { userId: u.userId, tokens: Number(edit[u.userId]) }, `Allowance saved for ${u.email}.`)) setEdit((x) => { const y = { ...x }; delete y[u.userId]; return y; }); }}>Save</button>
                  {u.custom && <button className="btn ghost" onClick={() => put("/api/admin/allowance", { userId: u.userId, tokens: null }, `${u.email} is back on the default.`)}>Default</button>}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {msg && <p className="small">{msg}</p>}
    </>
  );
}

const lines = (v: string) => v.split(/\n|,/).map((x) => x.trim()).filter(Boolean);

function PlaceholderForm({ prompt, onSubmit, onCancel }: { prompt: Prompt; onSubmit: (args: Record<string, string>) => void; onCancel: () => void }) {
  const fields = prompt.placeholders.filter((p) => p !== "site");
  const [values, setValues] = useState<Record<string, string>>({});
  return (
    <div className="modal" onClick={onCancel}>
      <form className="card" onClick={(e) => e.stopPropagation()} onSubmit={(e) => { e.preventDefault(); onSubmit(values); }}>
        <h2>{prompt.title}</h2>
        {fields.map((f) => (
          <label key={f}>{f.replaceAll("_", " ")}
            <input value={values[f] ?? ""} onChange={(e) => setValues({ ...values, [f]: e.target.value })} required />
          </label>
        ))}
        <div className="actions"><button className="btn pri">Start</button><button type="button" className="btn ghost" onClick={onCancel}>Cancel</button></div>
      </form>
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------------
// Helpers
// ------------------------------------------------------------------------------------------------------------------

const CONTEXT_START = "[Studio context]";
const CONTEXT_END = "[/Studio context]";

function withContext(text: string, pointers: Pointer[]): string {
  if (pointers.length === 0) return text;
  return `${contextOnly(pointers)}\n\n${text}`;
}

function contextOnly(pointers: Pointer[]): string {
  if (pointers.length === 0) return "";
  return [CONTEXT_START, "The author is looking at this in Studio's canvas; \"this\" refers to it.", ...pointers.map((p) => `- ${p.brief}`), CONTEXT_END].join("\n");
}

function stripContext(text: string): string {
  const end = text.indexOf(CONTEXT_END);
  return text.startsWith(CONTEXT_START) && end >= 0 ? text.slice(end + CONTEXT_END.length).trim() || "(pointed at the canvas)" : text;
}

function label(i: ItemSummary) { return i.url ? `${i.name} (${i.url})` : i.name; }

function itemPointer(id: string, name: string, d?: ItemDetail): Pointer {
  const brief = d
    ? `${d.item.kind} "${d.item.name}" ${d.item.url ?? d.item.path} (id ${d.item.id}, schema ${d.item.schema ?? "?"}), latest v${d.latest?.versionNo ?? "?"} ${d.latest?.state ?? ""}${d.live ? `, live v${d.live.versionNo}` : ", not live"}.`
    : `Item ${id}.`;
  return { key: `item:${id}`, label: name, brief };
}

function blockPointer(d: ItemDetail, zone: string, index: number, block: any, text: string): Pointer {
  const shown = text || blockText(block);
  return {
    key: `block:${block.id ?? `${zone}.${index}`}`,
    label: `${zone} › ${block.type ?? "block"}${shown ? `: ${shown.slice(0, 28)}${shown.length > 28 ? "…" : ""}` : ""}`,
    brief: `Block ${block.id ?? "(no id)"} of type ${block.type} at $.zones.${zone}[${index}] on ${d.item.url ?? d.item.path}`
      + (block.ref ? `, a reference to shared item ${block.ref} (changing the shared item changes every page using it; ask whether to change it everywhere or detach a copy).` : ", inline.")
      + (shown ? ` It currently shows: "${shown}".` : ""),
  };
}

function findBlock(fields: Record<string, any> | null | undefined, id: string) {
  for (const [zone, list] of Object.entries((fields?.zones ?? {}) as Record<string, any[]>))
    for (let i = 0; i < (list ?? []).length; i++) if (list[i]?.id === id) return { zone, index: i, block: list[i] };
  return null;
}

function blockText(b: any): string {
  const d = b?.inline ?? {};
  for (const k of ["title", "headline", "heading", "text", "body", "label", "name"]) if (typeof d[k] === "string" && d[k].trim()) return stripHtml(d[k]).slice(0, 80);
  return b?.ref ? String(b.ref) : "";
}

const stripHtml = (s: string) => s.replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim();
const firstLine = (s: string) => { const l = s.split("\n")[0]; return l.length > 70 ? l.slice(0, 67) + "…" : l; };

function doneMessage(subtype: string) {
  if (subtype === "error_max_turns") return "Stopped: this task reached its turn limit. Start a new task to continue (your drafts are saved).";
  if (subtype === "error_max_budget_usd") return "Stopped: this task reached its budget cap. Start a new task to continue (your drafts are saved).";
  return "The task stopped because of an error.";
}

function short(v: unknown): string {
  const s = typeof v === "string" ? v : JSON.stringify(v);
  return s.length > 240 ? s.slice(0, 237) + "…" : s;
}

function readStore(k: string): string | null { try { return localStorage.getItem(k); } catch { return null; } }
function writeStore(k: string, v: string) { try { localStorage.setItem(k, v); } catch { /* storage may be unavailable */ } }
