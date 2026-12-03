import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { api, type Me, type Prompt, type TaskEvent } from "./api";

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
        <h1>LiteCMS Studio</h1>
        <p className="muted">Sign in with your LiteCMS account: a passkey, your organisation's sign-in, or an email code with your authenticator app.</p>
        {error && <div className="error">{error}</div>}
        <a className="button" href="/api/oauth/start">Sign in with LiteCMS</a>
        {apiKeyLogin && (
          <form onSubmit={submit}>
            <p className="muted">Development: or paste a personal API key.</p>
            <input type="password" placeholder="lcms_…" value={key} onChange={(e) => setKey(e.target.value)} />
            <button disabled={busy || !key}>{busy ? "Signing in…" : "Use API key"}</button>
          </form>
        )}
      </div>
    </div>
  );
}

type ChatItem =
  | { kind: "user"; text: string }
  | { kind: "assistant"; text: string }
  | { kind: "tool"; id: string; name: string; summary: string; status: "running" | "ok" | "error"; result?: string }
  | { kind: "confirm"; id: string; tool: string; summary: string; args: Record<string, unknown>; state: "open" | "allowed" | "declined" }
  | { kind: "info"; text: string; tone?: "error" }
  | { kind: "step_up"; url: string; action: string };

type Panel = { preview?: any; checks?: any; changes?: any };

function Studio({ me, onSignOut }: { me: Me; onSignOut: () => void }) {
  const sites = me.sites.length > 0 ? me.sites : [];
  const [site, setSite] = useState(() => localStorage.getItem("studio.site") ?? sites[0]?.site ?? "");
  const roles = useMemo(() => [...new Set([...me.globalRoles, ...(sites.find((s) => s.site === site)?.roles ?? [])])], [me, site, sites]);
  const [prompts, setPrompts] = useState<Prompt[]>([]);
  const [work, setWork] = useState<any>(null);
  const [taskId, setTaskId] = useState<string | null>(null);
  const [chat, setChat] = useState<ChatItem[]>([]);
  const [panel, setPanel] = useState<Panel>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [showSettings, setShowSettings] = useState(false);
  const [placeholderPrompt, setPlaceholderPrompt] = useState<Prompt | null>(null);
  const source = useRef<EventSource | null>(null);

  useEffect(() => { try { localStorage.setItem("studio.site", site); } catch { /* storage may be unavailable */ } }, [site]);

  const refreshWork = useCallback(() => {
    if (!site) return;
    api("/api/work?site=" + encodeURIComponent(site)).then(setWork).catch(() => setWork(null));
  }, [site]);

  useEffect(() => {
    if (!site) return;
    api<Prompt[]>("/api/prompts?site=" + encodeURIComponent(site)).then(setPrompts).catch(() => setPrompts([]));
    refreshWork();
  }, [site, refreshWork]);

  const onEvent = useCallback((e: TaskEvent) => {
    switch (e.type) {
      case "user": setChat((c) => [...c, { kind: "user", text: e.text }]); break;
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
      case "panel": setPanel((p) => ({ ...p, [e.kind]: e.data })); break;
      case "done":
        setBusy(false);
        refreshWork();
        if (e.subtype !== "success") setChat((c) => [...c, { kind: "info", tone: "error", text: doneMessage(e.subtype) }]);
        else if (e.costUsd !== undefined) setChat((c) => [...c, { kind: "info", text: `Done · ${e.turns ?? 0} turns · $${e.costUsd!.toFixed(3)}` }]);
        break;
      case "error": setBusy(false); setChat((c) => [...c, { kind: "info", tone: "error", text: e.message }]); break;
      case "step_up": setChat((c) => [...c, { kind: "step_up", url: e.url, action: e.action }]); break;
      case "closed": setBusy(false); break;
    }
  }, [refreshWork]);

  const listen = (id: string) => {
    source.current?.close();
    const es = new EventSource(`/api/tasks/${id}/events`);
    es.onmessage = (m) => onEvent(JSON.parse(m.data));
    source.current = es;
  };

  const startTask = async (body: Record<string, unknown>) => {
    setError("");
    if (taskId) await closeTask();
    setChat([]);
    setPanel({});
    setBusy(true);
    try {
      const { id } = await api<{ id: string }>("/api/tasks", { body: { site, ...body } });
      setTaskId(id);
      listen(id);
    } catch (e) {
      setBusy(false);
      setError((e as Error).message);
    }
  };

  const closeTask = async () => {
    source.current?.close();
    source.current = null;
    if (taskId) await api(`/api/tasks/${taskId}`, { method: "DELETE" }).catch(() => {});
    setTaskId(null);
    setBusy(false);
  };

  const send = async (text: string) => {
    if (!taskId) return startTask({ text });
    setBusy(true);
    await api(`/api/tasks/${taskId}/messages`, { body: { text } }).catch((e) => { setBusy(false); setError((e as Error).message); });
  };

  const confirm = (id: string, allow: boolean) => taskId && api(`/api/tasks/${taskId}/confirm`, { body: { id, allow } });

  const usePrompt = (p: Prompt) => {
    const extra = p.placeholders.filter((x) => x !== "site");
    if (extra.length > 0) setPlaceholderPrompt(p);
    else startTask({ promptId: p.id });
  };

  const starters = prompts.filter((p) => p.starter);
  const others = prompts.filter((p) => !p.starter);

  return (
    <div className="studio">
      <header>
        <strong>LiteCMS Studio</strong>
        <select value={site} onChange={(e) => { setSite(e.target.value); void closeTask(); setChat([]); setPanel({}); }}>
          {sites.map((s) => <option key={s.site} value={s.site}>{s.name} ({s.site})</option>)}
        </select>
        <span className="muted roles">{roles.join(" · ")}</span>
        <span className="spacer" />
        <button className="ghost" onClick={() => setShowSettings(true)}>Settings</button>
        <span className="muted">{me.user.name || me.user.email}</span>
        <button className="ghost" onClick={onSignOut}>Sign out</button>
      </header>

      <aside className="left">
        <section>
          <h3>Start</h3>
          {starters.map((p) => <button key={p.id} className="starter" onClick={() => usePrompt(p)}>{p.title}</button>)}
          {others.length > 0 && (
            <details>
              <summary>More prompts</summary>
              {others.map((p) => <button key={p.id} className="link" onClick={() => usePrompt(p)}>{p.title}</button>)}
            </details>
          )}
        </section>
        <WorkList work={work} onResume={(itemId) => startTask({ resumeItem: itemId })}
          onReview={(itemId) => startTask({ text: `Review the submission for ${itemId}: summarise what changed, the check results and which live pages are affected. Don't approve until I say so.` })} />
      </aside>

      <main>
        <Chat items={chat} busy={busy} onConfirm={confirm} onSend={send} />
        {error && <div className="error banner">{error}</div>}
        <Composer busy={busy} hasTask={!!taskId} onSend={send}
          onNew={() => { void closeTask(); setChat([]); setPanel({}); }}
          onStop={() => taskId && api(`/api/tasks/${taskId}/interrupt`, { method: "POST" })} />
      </main>

      <SidePanel panel={panel} />

      {showSettings && <Settings site={site} onClose={() => setShowSettings(false)} />}
      {placeholderPrompt && (
        <PlaceholderForm prompt={placeholderPrompt} onCancel={() => setPlaceholderPrompt(null)}
          onSubmit={(args) => { setPlaceholderPrompt(null); void startTask({ promptId: placeholderPrompt.id, args }); }} />
      )}
    </div>
  );
}

function doneMessage(subtype: string) {
  if (subtype === "error_max_turns") return "Stopped: this task reached its turn limit. Start a new task to continue (your drafts are saved).";
  if (subtype === "error_max_budget_usd") return "Stopped: this task reached its budget cap. Start a new task to continue (your drafts are saved).";
  return "The task stopped because of an error.";
}

function WorkList({ work, onResume, onReview }: { work: any; onResume: (id: string) => void; onReview: (id: string) => void }) {
  if (!work) return null;
  const groups: Array<[string, any[]]> = [
    ["Rejected", work.work?.rejected ?? []],
    ["Drafts", work.work?.drafts ?? []],
    ["Pending approval", work.work?.pending ?? []],
  ];
  return (
    <>
      {work.work && (
        <section>
          <h3>My work</h3>
          {groups.every(([, l]) => l.length === 0) && <p className="muted small">Nothing in progress.</p>}
          {groups.map(([label, list]) => list.length > 0 && (
            <div key={label}>
              <div className="group">{label}</div>
              {list.map((w: any) => (
                <button key={w.version.id} className="work" onClick={() => onResume(w.item.id)} title="Resume in a new task">
                  <span>{w.item.url ?? w.item.path}</span>
                  <small>{w.item.name}{w.comments?.length ? ` · ${w.comments.length} comment(s)` : ""}</small>
                </button>
              ))}
            </div>
          ))}
        </section>
      )}
      {work.queue && (
        <section>
          <h3>Approval queue</h3>
          {work.queue.length === 0 && <p className="muted small">Nothing waiting.</p>}
          {work.queue.map((q: any) => (
            <button key={q.version.id} className="work" onClick={() => onReview(q.item.id)}>
              <span>{q.item.url ?? q.item.path} <em className={`risk ${q.risk}`}>{q.risk}</em></span>
              <small>{q.version.state.replace("_", " ")} · {q.ageHours}h · {q.checkErrors ?? 0} errors, {q.checkWarnings ?? 0} warnings</small>
            </button>
          ))}
        </section>
      )}
    </>
  );
}

function Chat({ items, busy, onConfirm, onSend }: { items: ChatItem[]; busy: boolean; onConfirm: (id: string, allow: boolean) => void; onSend: (text: string) => void }) {
  const end = useRef<HTMLDivElement>(null);
  // Braces matter: scrollIntoView returns a Promise in current browsers, and an effect's return value is its cleanup.
  useEffect(() => { void end.current?.scrollIntoView({ behavior: "smooth" }); }, [items]);
  if (items.length === 0)
    return (
      <div className="chat empty">
        <h2>What do you want to work on?</h2>
        <p className="muted">Pick a starter on the left, resume something from your work list, or just describe it below.</p>
      </div>
    );
  return (
    <div className="chat">
      {items.map((i, n) => {
        switch (i.kind) {
          case "user": return <div key={n} className="msg user">{i.text}</div>;
          case "assistant": return <div key={n} className="msg assistant">{i.text}</div>;
          case "info": return <div key={n} className={`info ${i.tone ?? ""}`}>{i.text}</div>;
          case "step_up": return (
            <div key={n} className="confirm">
              <div><strong>Confirm it's you</strong> to {i.action.replace(/_/g, " ")}: publishing and admin changes need a passkey or authenticator check from the last 15 minutes.</div>
              <div className="row">
                <a className="button" href={`${i.url}?return=/step-up/done`} target="_blank" rel="noopener">Confirm in LiteCMS</a>
                <button className="ghost" onClick={() => onSend("Done, I confirmed it's me. Please try again.")}>I've confirmed, retry</button>
              </div>
            </div>
          );
          case "tool":
            return (
              <div key={n} className={`tool ${i.status}`} title={i.result}>
                <span className="dot" /> {i.summary}{i.result && i.status !== "running" ? <span className="muted"> — {i.result}</span> : null}
              </div>
            );
          case "confirm":
            return (
              <div key={n} className={`confirm ${i.state}`}>
                <div><strong>Confirm:</strong> {i.summary}</div>
                <details><summary className="small muted">Details</summary><pre>{JSON.stringify(i.args, null, 2)}</pre></details>
                {i.state === "open" ? (
                  <div className="actions">
                    <button onClick={() => onConfirm(i.id, true)}>{i.tool.startsWith("approve") || i.tool === "publish" ? "Yes, do it" : "Confirm"}</button>
                    <button className="ghost" onClick={() => onConfirm(i.id, false)}>Decline</button>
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

function Composer({ busy, hasTask, onSend, onNew, onStop }: { busy: boolean; hasTask: boolean; onSend: (t: string) => void; onNew: () => void; onStop: () => void }) {
  const [text, setText] = useState("");
  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    if (!text.trim()) return;
    onSend(text.trim());
    setText("");
  };
  return (
    <form className="composer" onSubmit={submit}>
      <textarea value={text} placeholder={hasTask ? "Reply…" : "Describe what you need, e.g. “Add a customer story to /about”"}
        onChange={(e) => setText(e.target.value)}
        onKeyDown={(e) => { if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); submit(e); } }} rows={2} />
      <div className="composer-actions">
        {busy ? <button type="button" className="ghost" onClick={onStop}>Stop</button> : <button disabled={!text.trim()}>Send</button>}
        {hasTask && <button type="button" className="ghost" onClick={onNew}>New task</button>}
      </div>
    </form>
  );
}

function SidePanel({ panel }: { panel: Panel }) {
  const [tab, setTab] = useState<"preview" | "changes" | "checks">("preview");
  const checks = panel.checks;
  return (
    <aside className="right">
      <nav className="tabs">
        <button className={tab === "preview" ? "on" : ""} onClick={() => setTab("preview")}>Preview</button>
        <button className={tab === "changes" ? "on" : ""} onClick={() => setTab("changes")}>Changes{panel.changes?.diff?.length ? ` (${panel.changes.diff.length})` : ""}</button>
        <button className={tab === "checks" ? "on" : ""} onClick={() => setTab("checks")}>
          Checks{checks ? ` (${checks.errors}/${checks.warnings})` : ""}
        </button>
      </nav>
      {tab === "preview" && <Preview data={panel.preview} />}
      {tab === "changes" && <Changes data={panel.changes} />}
      {tab === "checks" && <Checks data={checks} />}
    </aside>
  );
}

function Preview({ data }: { data: any }) {
  const [channel, setChannel] = useState("web");
  const [device, setDevice] = useState<"desktop" | "mobile">("desktop");
  const [shot, setShot] = useState<string | null>(null);
  const [shotError, setShotError] = useState("");
  if (!data) return <p className="muted pad">Previews appear here after the AI creates or changes something.</p>;
  const channels: any[] = data.channels ?? [];
  const current = channels.find((c) => c.channel === channel) ?? channels[0] ?? { url: data.url, builtIn: true, channel: "web" };
  const capture = async () => {
    setShotError("");
    setShot(null);
    const res = await fetch(`/api/screenshot?width=${device === "mobile" ? 390 : 1280}&url=${encodeURIComponent(current.url)}`);
    if (res.ok) setShot(URL.createObjectURL(await res.blob()));
    else setShotError((await res.json().catch(() => ({}))).error ?? "Screenshot failed");
  };
  return (
    <div className="preview">
      <div className="toolbar">
        {channels.length > 1 && (
          <select value={current.channel} onChange={(e) => { setChannel(e.target.value); setShot(null); }}>
            {channels.map((c) => <option key={c.channel} value={c.channel}>{c.name}</option>)}
          </select>
        )}
        <button className={device === "desktop" ? "on" : "ghost"} onClick={() => setDevice("desktop")}>Desktop</button>
        <button className={device === "mobile" ? "on" : "ghost"} onClick={() => setDevice("mobile")}>Mobile</button>
        <button className="ghost" onClick={capture} disabled={!current.builtIn}>Screenshot</button>
        <a href={current.url} target="_blank" rel="noreferrer">Open ↗</a>
      </div>
      {shotError && <div className="error small">{shotError}</div>}
      {shot ? <img className="shot" src={shot} alt="Preview screenshot" /> : (
        <div className={`frame ${device}`}><iframe title="Preview" src={current.url} sandbox="allow-same-origin allow-popups" /></div>
      )}
      <p className="small muted">Signed link, valid 30 minutes · noindex.</p>
    </div>
  );
}

function Changes({ data }: { data: any }) {
  if (!data?.diff?.length) return <p className="muted pad">Field-level changes appear here.</p>;
  return (
    <div className="pad">
      {data.summary && <p><strong>{data.summary}</strong></p>}
      <ul className="diff">
        {data.diff.map((d: any, i: number) => (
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

function Checks({ data }: { data: any }) {
  if (!data) return <p className="muted pad">Check results (schema, links, SEO, accessibility, policy, duplicates) appear here.</p>;
  if (!data.findings?.length) return <p className="pad ok">All checks pass.</p>;
  return (
    <ul className="checks pad">
      {data.findings.map((f: any, i: number) => (
        <li key={i} className={f.severity}>
          <span className="sev">{f.severity}</span> <strong>{f.check}</strong> {f.message}
          {f.path && <div className="small muted"><code>{f.path}</code></div>}
        </li>
      ))}
    </ul>
  );
}

function Settings({ site, onClose }: { site: string; onClose: () => void }) {
  const [s, setS] = useState<any>(null);
  const [mine, setMine] = useState("");
  const [siteKey, setSiteKey] = useState("");
  const [msg, setMsg] = useState("");
  const load = useCallback(() => api("/api/settings?site=" + encodeURIComponent(site)).then(setS), [site]);
  useEffect(() => { void load(); }, [load]);
  const save = async (path: string, body: object) => {
    setMsg("");
    try { await api(path, { method: "PUT", body }); setMine(""); setSiteKey(""); await load(); setMsg("Saved."); }
    catch (e) { setMsg((e as Error).message); }
  };
  return (
    <div className="modal" onClick={onClose}>
      <div className="card" onClick={(e) => e.stopPropagation()}>
        <h2>Settings</h2>
        {!s ? <p className="muted">Loading…</p> : (
          <>
            <h3>Your Anthropic key</h3>
            <p className="small muted">{s.user.set ? `Set (${s.user.hint}). Used instead of the site key.` : "Not set; tasks use the site key."}</p>
            <div className="row">
              <input type="password" placeholder="sk-ant-…" value={mine} onChange={(e) => setMine(e.target.value)} />
              <button onClick={() => save("/api/settings/my-key", { apiKey: mine })} disabled={!mine}>Save</button>
              {s.user.set && <button className="ghost" onClick={() => save("/api/settings/my-key", { apiKey: "" })}>Remove</button>}
            </div>
            <h3>Site key for “{site}”</h3>
            <p className="small muted">{s.site.set ? `Set by ${s.site.setBy} (${s.site.hint}).` : "Not set."}</p>
            {s.canSetSiteKey ? (
              <div className="row">
                <input type="password" placeholder="sk-ant-…" value={siteKey} onChange={(e) => setSiteKey(e.target.value)} />
                <button onClick={() => save("/api/settings/site-key", { site, apiKey: siteKey })} disabled={!siteKey}>Save</button>
                {s.site.set && <button className="ghost" onClick={() => save("/api/settings/site-key", { site, apiKey: "" })}>Remove</button>}
              </div>
            ) : <p className="small muted">Only a site Admin can set it.</p>}
            <p className="small muted">Model {s.model} · up to {s.maxTurns} turns and ${s.taskBudgetUsd} per task. {s.note}</p>
            {msg && <p className="small">{msg}</p>}
          </>
        )}
        <div className="actions"><button className="ghost" onClick={onClose}>Close</button></div>
      </div>
    </div>
  );
}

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
        <div className="actions"><button>Start</button><button type="button" className="ghost" onClick={onCancel}>Cancel</button></div>
      </form>
    </div>
  );
}

function short(v: unknown): string {
  const s = typeof v === "string" ? v : JSON.stringify(v);
  return s.length > 240 ? s.slice(0, 237) + "…" : s;
}
