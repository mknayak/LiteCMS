import { useCallback, useEffect, useState } from "react";
import { api } from "./api";

/**
 * Admin console for agent review (a third mode beside Author and Approver, for site Admins).
 * Reviews: every review, explained. Rules and Standards: versioned, proposed → dry run → approved by another Admin → active.
 * Insights: return rates, spot-check disagreement, tokens and alerts.
 */

type Tab = "reviews" | "rules" | "standards" | "insights";
type Msg = { text: string; tone?: "ok" | "error"; stepUp?: string } | null;

const read = <T = any,>(tool: string, site: string, q: Record<string, string | number | undefined> = {}) => {
  const p = new URLSearchParams({ site });
  for (const [k, v] of Object.entries(q)) if (v !== undefined && v !== "") p.set(k, String(v));
  return api<T>(`/api/review-admin/${tool}?${p}`);
};
const write = (tool: string, site: string, args: Record<string, unknown>) => api(`/api/review-admin/${tool}`, { method: "POST", body: { site, args } });

async function attempt(fn: () => Promise<any>, setMsg: (m: Msg) => void): Promise<any> {
  try {
    const r = await fn();
    setMsg({ text: r?.summary ?? "Done.", tone: "ok" });
    return r;
  } catch (e) {
    const m = (e as Error).message;
    if (/StepUpRequired/.test(m)) {
      const cfg = await api<{ stepUpUrl: string }>("/api/auth-config").catch(() => null);
      setMsg({ text: "Confirm it's you in LiteCMS, then try again.", tone: "error", stepUp: cfg?.stepUpUrl });
    } else setMsg({ text: m, tone: "error" });
    return null;
  }
}

function Note({ msg }: { msg: Msg }) {
  if (!msg) return null;
  return <p className={`small ${msg.tone === "error" ? "error" : msg.tone === "ok" ? "ok" : "muted"}`}>{msg.text}{" "}
    {msg.stepUp && <a href={`${msg.stepUp}?return=/step-up/done`} target="_blank" rel="noopener">Confirm in LiteCMS</a>}</p>;
}

const OUTCOME: Record<string, [string, string]> = {
  auto_approved: ["Published by AI Agent", "ok"], returned: ["Returned (by AI Agent)", "bad"],
  awaiting_approval: ["Sent to an Approver", "warn"], superseded: ["Superseded", "mute"], pending: ["Pending", "mute"],
};
const fmt = (n?: number | null) => n == null ? "–" : n >= 1_000_000 ? `${+(n / 1_000_000).toFixed(2)}M` : n >= 1000 ? `${+(n / 1000).toFixed(1)}k` : String(n);
const pct = (n?: number | null) => n == null ? "–" : `${Math.round(n * 100)}%`;
const when = (s?: string | null) => s ? new Date(s).toLocaleString() : "";

export function AdminConsole({ site, meId, onOpenPage }: { site: string; meId: string; onOpenPage: (itemId: string, name: string) => void }) {
  const [tab, setTab] = useState<Tab>("reviews");
  const [openRun, setOpenRun] = useState<string | null>(null);
  return (
    <div className="admin-console">
      <nav className="ctabs" role="tablist">
        {([["reviews", "Reviews"], ["rules", "Rules"], ["standards", "Standards"], ["insights", "Insights"]] as Array<[Tab, string]>).map(([t, l]) => (
          <button key={t} role="tab" aria-selected={tab === t} className={tab === t ? "on" : ""} onClick={() => { setTab(t); setOpenRun(null); }}>{l}</button>
        ))}
      </nav>
      <div className="ac-body">
        {tab === "reviews" && (openRun
          ? <ReviewRecordView site={site} runId={openRun} onBack={() => setOpenRun(null)} onOpenPage={onOpenPage} />
          : <Reviews site={site} onOpen={setOpenRun} />)}
        {tab === "rules" && <Configs site={site} kind="rules" meId={meId} />}
        {(tab === "rules" || tab === "standards") && <ExportButton site={site} />}
        {tab === "standards" && <Standards site={site} meId={meId} />}
        {tab === "insights" && <Insights site={site} onOpenRun={(id) => { setTab("reviews"); setOpenRun(id); }} />}
      </div>
    </div>
  );
}

function ExportButton({ site }: { site: string }) {
  const [err, setErr] = useState("");
  const go = async () => {
    try {
      const data = await read("export_review_config", site);
      const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: "application/json" }));
      const a = Object.assign(document.createElement("a"), { href: url, download: `review-config-${site}.json` });
      a.click();
      URL.revokeObjectURL(url);
    } catch (e) { setErr((e as Error).message); }
  };
  return <p className="small muted">Keep this site's active rules and standards in git: <button className="chip" onClick={go}>Export as JSON</button>
    {" "}Importing is a proposal (<code>propose_review_config</code>), so it gets the same dry run and approval. Platform limits come from the deployment's appsettings.
    {err && <span className="error"> {err}</span>}</p>;
}

// ───────────────────────── Reviews ─────────────────────────

function Reviews({ site, onOpen }: { site: string; onOpen: (runId: string) => void }) {
  const [f, setF] = useState({ outcome: "", change_class: "", dimension: "", days: "30" });
  const [rows, setRows] = useState<any[] | null>(null);
  const [err, setErr] = useState("");
  const load = useCallback(() => {
    setErr("");
    const since = f.days ? new Date(Date.now() - Number(f.days) * 86400_000).toISOString() : undefined;
    read<any[]>("review_list", site, { outcome: f.outcome, change_class: f.change_class, dimension: f.dimension, since, take: 200 })
      .then(setRows).catch((e) => setErr((e as Error).message));
  }, [site, f]);
  useEffect(load, [load]);
  return (
    <>
      <div className="ac-filters">
        <select aria-label="Outcome" value={f.outcome} onChange={(e) => setF({ ...f, outcome: e.target.value })}>
          <option value="">Any outcome</option>
          {Object.entries(OUTCOME).filter(([k]) => k !== "pending").map(([k, [l]]) => <option key={k} value={k}>{l}</option>)}
        </select>
        <select aria-label="Change class" value={f.change_class} onChange={(e) => setF({ ...f, change_class: e.target.value })}>
          <option value="">Any change</option>
          {["Minor text edit", "Text edit with a claim", "Larger text edit", "Link added or changed", "Meta change", "URL change", "Image change",
            "Reorder or variant change", "Block removed", "Block added", "Brief changed", "New page", "Shared item change"].map((c) => <option key={c}>{c}</option>)}
        </select>
        <select aria-label="Failed dimension" value={f.dimension} onChange={(e) => setF({ ...f, dimension: e.target.value })}>
          <option value="">Any dimension</option>
          {["intent", "brand", "policy", "ui"].map((d) => <option key={d} value={d}>Failed {d}</option>)}
        </select>
        <select aria-label="Period" value={f.days} onChange={(e) => setF({ ...f, days: e.target.value })}>
          <option value="7">Last 7 days</option><option value="30">Last 30 days</option><option value="90">Last 90 days</option><option value="">All time</option>
        </select>
      </div>
      {err && <p className="error small">{err}</p>}
      {!rows ? <p className="muted pad">Loading…</p> : rows.length === 0 ? <p className="muted pad">No reviews match.</p> : (
        <table className="ac-table">
          <thead><tr><th>Page</th><th>Outcome</th><th>Change</th><th>Failed</th><th className="num">Tokens</th><th>When</th></tr></thead>
          <tbody>
            {rows.map((r) => {
              const [label, tone] = OUTCOME[r.outcome] ?? [r.outcome, "mute"];
              return (
                <tr key={r.runId} onClick={() => onOpen(r.runId)} tabIndex={0} onKeyDown={(e) => e.key === "Enter" && onOpen(r.runId)}>
                  <td><b>{r.item.name}</b><small className="muted"> v{r.versionNo} · {r.item.url ?? r.item.path}</small></td>
                  <td><span className={`pill ${tone}`}>{label}</span>{r.spotCheck && <small className="muted"> · spot check{r.spotCheckVerdict ? `: ${r.spotCheckVerdict}` : ""}</small>}</td>
                  <td className="small">{r.changeClasses.join(", ") || "–"}</td>
                  <td className="small">{r.failedDimensions.join(", ") || "–"}</td>
                  <td className="num">{r.aiUsed ? fmt(r.tokens) : <span className="ok">0 · no AI</span>}</td>
                  <td className="small muted">{when(r.startedAt)}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
    </>
  );
}

function ReviewRecordView({ site, runId, onBack, onOpenPage }: { site: string; runId: string; onBack: () => void; onOpenPage: (itemId: string, name: string) => void }) {
  const [r, setR] = useState<any>(null);
  const [msg, setMsg] = useState<Msg>(null);
  const [explaining, setExplaining] = useState<string | null>(null);
  const [verdictNote, setVerdictNote] = useState("");
  const load = useCallback(() => { read("review_record", site, { run_id: runId }).then(setR).catch((e) => setMsg({ text: (e as Error).message, tone: "error" })); }, [site, runId]);
  useEffect(load, [load]);
  if (!r) return <><button className="btn ghost" onClick={onBack}>← All reviews</button><Note msg={msg} />{!msg && <p className="muted">Loading…</p>}</>;
  const rev = r.review;
  const scope = r.scope ?? {};
  const [label, tone] = OUTCOME[rev.outcome] ?? [rev.outcome, "mute"];
  const explain = async (dimension: string, check: string) => {
    setExplaining(`${dimension}:${check}`);
    await attempt(() => write("explain_review_check", site, { run_id: runId, dimension, check }), setMsg);
    setExplaining(null);
    load();
  };
  const spot = async (verdict: "agree" | "disagree") => {
    const res = await attempt(() => api("/api/actions", { method: "POST", body: { action: "spot_check", site, review: runId, verdict, note: verdictNote } }), setMsg);
    if (res) load();
  };
  const tokens = scope.tokens ?? {};
  return (
    <div className="ac-record">
      <div className="ac-row"><button className="btn ghost" onClick={onBack}>← All reviews</button><span className="sp" />
        <button className="btn ghost" onClick={() => onOpenPage(r.item.id, r.item.name)}>Open page</button></div>
      <h2>{r.item.name} <small className="muted">v{rev.versionNo} · {r.item.url ?? r.item.path}</small></h2>
      <p><span className={`pill ${tone}`}>{label}</span> {rev.reason}</p>

      <section className="ac-card">
        <h3>What changed</h3>
        <p>{scope.summary ?? "Not recorded (reviewed before change-aware review)."}</p>
        {scope.words_changed != null && <p className="small muted">{scope.words_changed} words changed of {scope.total_words}{scope.cumulative_words ? ` · ${scope.cumulative_words} since the last AI review` : ""}{scope.baseline_version ? ` · compared with live v${scope.baseline_version}` : " · no live version (new page)"}</p>}
        {(scope.claims ?? []).length > 0 && <><h4>Claim signals</h4><ul>{scope.claims.map((c: string, i: number) => <li key={i}>{c}</li>)}</ul></>}
        {(scope.unknown_links ?? []).length > 0 && <><h4>Links to unknown domains</h4><ul>{scope.unknown_links.map((c: string, i: number) => <li key={i}><code>{c}</code></li>)}</ul></>}
        {(scope.floors ?? []).length > 0 && <p className="small warn-t">{scope.floors.join(" ")}</p>}
      </section>

      <section className="ac-card">
        <h3>Checks run and skipped</h3>
        <div className="ac-two">
          <div><h4>Run by AI</h4>{(scope.checks_run ?? []).length === 0 ? <p className="ok small">None: this change needed no AI tokens.</p>
            : <ul>{scope.checks_run.map((c: any, i: number) => <li key={i}><b>{c.check}</b> <span className="small muted">· {c.scope} · {c.model}</span></li>)}</ul>}</div>
          <div><h4>Skipped</h4>{(scope.checks_skipped ?? []).length === 0 ? <p className="small muted">Nothing skipped.</p>
            : <ul>{scope.checks_skipped.map((c: any, i: number) => <li key={i}><b>{c.check}</b> <span className="small muted">· {c.why}</span></li>)}</ul>}</div>
        </div>
        {(scope.key_facts ?? []).length > 0 && <><h4>Key facts (checked by code)</h4>
          <ul>{scope.key_facts.map((k: any, i: number) => <li key={i} className={k.passed ? "ok" : "error"}>{k.passed ? "✓" : "✕"} {k.fact}: <span className="small">{k.claim}</span></li>)}</ul></>}
      </section>

      {rev.dimensions.map((d: any) => (
        <section key={d.dimension} className={`dim ${d.skipped ? "wait" : ""}`}>
          <header>
            <div><h4>{d.dimension[0].toUpperCase() + d.dimension.slice(1)}</h4><small>{d.note ?? ""}</small></div>
            <div className="sc">
              {d.skipped ? <small>Not checked</small> : d.error ? <small className="warn-t">Scorer unavailable</small>
                : d.score != null ? <><b className={d.passed ? "ok-t" : "bad-t"}>{d.score}</b><small>threshold {d.threshold}</small></>
                : <><b className={d.passed ? "ok-t" : "bad-t"}>{d.checks.filter((c: any) => c.passed).length}/{d.checks.length}</b><small>code checks</small></>}
            </div>
          </header>
          {d.error && <div className="chk warn"><span className="ic">!</span><div>{d.error}</div></div>}
          {d.checks.map((c: any, i: number) => (
            <div key={i} className={`chk ${c.passed ? "ok" : "bad"}`}>
              <span className="ic">{c.passed ? "✓" : "✕"}</span>
              <div className="grow">{c.name}{c.deterministic && <span className="small muted"> · code</span>}
                <small>{c.evidence}{c.source ? ` · source: ${c.source}` : ""}{c.path ? <> · <code>{c.path}</code></> : null}</small>
                {c.reasoning && <small className="reason">Reasoning{c.explainedBy ? " (explained on request)" : ""}: {c.reasoning}</small>}
              </div>
              {!c.deterministic && !d.skipped && !d.error && (
                <button className="chip" disabled={explaining !== null} onClick={() => explain(d.dimension, c.name)}>
                  {explaining === `${d.dimension}:${c.name}` ? "Explaining…" : c.reasoning ? "Explain again" : "Explain"}</button>)}
            </div>
          ))}
        </section>
      ))}

      <section className="ac-card">
        <h3>Context</h3>
        <dl className="ac-dl">
          <dt>Rules version</dt><dd>{r.standards?.rules ? `v${r.standards.rules}` : "site settings (unversioned)"}</dd>
          <dt>Brand standards</dt><dd>{r.standards?.brand ? `v${r.standards.brand}` : "none active"}</dd>
          <dt>Policy standards</dt><dd>{r.standards?.policy ? `v${r.standards.policy}` : "none active"}</dd>
          <dt>Tokens</dt><dd>{fmt(r.tokens)} {tokens.input != null && <span className="small muted">(in {fmt(tokens.input)}, out {fmt(tokens.output)}, cached {fmt(tokens.cache_read)}{scope.explain_tokens ? `, explain ${fmt(scope.explain_tokens)}` : ""}) · estimate {fmt(scope.estimated_tokens)} · budget {fmt(scope.budget)}</span>}</dd>
          <dt>Author</dt><dd>{r.author ?? "–"}</dd>
          <dt>Model</dt><dd>{rev.model ?? "–"}</dd>
        </dl>
        <h4>Timeline</h4>
        <ol className="ac-timeline">{r.timeline.map((t: any, i: number) => <li key={i}><span className="small muted">{when(t.at)}</span> {t.what} <span className="small muted">· {t.who}</span></li>)}</ol>
      </section>

      {rev.outcome === "auto_approved" && (
        <section className="ac-card">
          <h3>Spot check</h3>
          {rev.spotCheckVerdict ? <p>Checked: <b>{rev.spotCheckVerdict}</b>{rev.spotCheckNote ? ` — ${rev.spotCheckNote}` : ""}</p> : <>
            <p className="small muted">Do you agree with the agents? Disagreements feed Insights and alerts.</p>
            <input value={verdictNote} onChange={(e) => setVerdictNote(e.target.value)} placeholder="What did the agents miss? (needed to disagree)" />
            <div className="ac-row"><button className="btn ghost" onClick={() => spot("agree")}>Agree</button>
              <button className="btn danger" disabled={!verdictNote.trim()} onClick={() => spot("disagree")}>Disagree</button></div>
          </>}
        </section>
      )}
      <Note msg={msg} />
    </div>
  );
}

// ───────────────────────── Versioned configs (rules and standards) ─────────────────────────

function Configs({ site, kind, meId, editor }: { site: string; kind: "rules" | "brand" | "policy"; meId: string; editor?: (active: any, propose: (body: any, note: string) => Promise<void>) => React.ReactNode }) {
  const [list, setList] = useState<any>(null);
  const [msg, setMsg] = useState<Msg>(null);
  const [dry, setDry] = useState<Record<string, any>>({});
  const [busy, setBusy] = useState(false);
  const load = useCallback(() => { read("review_configs", site, { kind }).then(setList).catch((e) => setMsg({ text: (e as Error).message, tone: "error" })); }, [site, kind]);
  useEffect(load, [load]);
  const run = async (fn: () => Promise<any>) => { setBusy(true); const r = await attempt(fn, setMsg); setBusy(false); load(); return r; };
  const propose = async (body: any, note: string) => { await run(() => write("propose_review_config", site, { kind, body, note })); };
  if (!list) return <><Note msg={msg} />{!msg && <p className="muted">Loading…</p>}</>;
  const configs: any[] = list.configs;
  const active = configs.find((c) => c.status === "active");
  const current = kind === "rules" ? (active?.body ?? list.effective.rules) : active?.body;
  return (
    <>
      <p className="small muted">Changes go through the same path as content: propose a draft, dry-run it against recent pages, then a <b>different Admin</b> approves it.
        Earlier reviews keep the version they used; rolling back is one action.</p>
      {(editor ?? ((a, p) => <RulesEditor current={a} onPropose={p} busy={busy} />))(current, propose)}
      <h3>Versions</h3>
      {configs.length === 0 ? <p className="small muted">No versions yet{kind === "rules" ? "; reviews use the site's settings until the first version is activated" : ""}.</p> : (
        <div className="ac-versions">
          {configs.map((c) => (
            <div key={c.id} className={`ac-version ${c.status}`}>
              <div className="ac-row">
                <b>v{c.version}</b><span className={`pill ${c.status === "active" ? "ok" : c.status === "draft" ? "warn" : "mute"}`}>{c.status}</span>
                <span className="small muted">proposed by {c.proposedBy === meId ? "you" : c.proposedBy} · {when(c.proposedAt)}{c.approvedBy ? ` · approved by ${c.approvedBy === meId ? "you" : c.approvedBy}` : ""}</span>
                <span className="sp" />
                {c.status === "draft" && <>
                  <button className="btn ghost" disabled={busy} onClick={async () => { const r = await run(() => write("dry_run_review_config", site, { config_id: c.id })); if (r?.data) setDry({ ...dry, [c.id]: r.data }); }}>Dry run</button>
                  <button className="btn pri" disabled={busy || !c.dryRunId || c.proposedBy === meId}
                    title={c.proposedBy === meId ? "You proposed this; a different Admin must approve it." : !c.dryRunId ? "Run a dry run first." : ""}
                    onClick={() => run(() => write("approve_review_config", site, { config_id: c.id }))}>Approve and activate</button>
                  <button className="btn ghost" disabled={busy} onClick={() => run(() => write("reject_review_config", site, { config_id: c.id, reason: "Not needed" }))}>Reject</button>
                </>}
                {c.status === "active" && configs.some((x) => x.status === "retired") &&
                  <button className="btn ghost danger" disabled={busy} onClick={() => run(() => write("rollback_review_config", site, { kind }))}>Roll back</button>}
              </div>
              {c.note && <p className="small">{c.note}</p>}
              {c.status === "draft" && <p className="small muted">{c.proposedBy === meId ? "Waiting for another Admin. " : ""}{c.nextStep}</p>}
              {c.rejectedReason && <p className="small muted">Rejected: {c.rejectedReason}</p>}
              <ConfigSummary kind={kind} body={c.body} />
              {dry[c.id] && <DryRunView d={dry[c.id]} />}
            </div>
          ))}
        </div>
      )}
      <Note msg={msg} />
    </>
  );
}

function ConfigSummary({ kind, body }: { kind: string; body: any }) {
  if (kind === "rules") {
    const t = body.thresholds ?? {};
    return <p className="small muted">Thresholds intent {t.intent} · brand {t.brand} · policy {t.policy} · minor edit ≤ {body.minor_edit_words} words · budget {fmt(body.token_budget)} tokens · spot checks {pct(body.spot_check_rate)}
      {body.enabled === false ? " · review off" : ""}</p>;
  }
  return <p className="small muted">{(body.rules ?? []).length} rules · {(body.preferred_terms ?? []).length} preferred and {(body.banned_terms ?? []).length} banned terms · {(body.names ?? []).length} names · {(body.domains ?? []).length} domains · {(body.key_facts ?? []).length} key facts · {(body.passages ?? []).length} passages · about {fmt(body.prompt_tokens)} prompt tokens</p>;
}

function DryRunView({ d }: { d: any }) {
  return (
    <div className="ac-dry">
      <p className="small"><b>Dry run:</b> {d.changed} of {d.pages} page(s) would get a different result.
        {d.draftPromptTokens || d.activePromptTokens ? ` Prompt size ${fmt(d.activePromptTokens)} → ${fmt(d.draftPromptTokens)} tokens.` : ""} <span className="muted">{d.note}</span></p>
      {d.results.length > 0 && <table className="ac-table compact"><thead><tr><th>Page</th><th>Active</th><th>Draft</th><th>Why</th></tr></thead>
        <tbody>{d.results.map((p: any) => <tr key={p.itemId} className={p.changed ? "changed" : ""}><td>{p.name}</td><td>{p.active}</td><td>{p.draft}</td><td className="small">{p.detail}</td></tr>)}</tbody></table>}
    </div>
  );
}

const lines = (v: string) => v.split(/\n|,/).map((x) => x.trim()).filter(Boolean);

function RulesEditor({ current, onPropose, busy }: { current: any; onPropose: (body: any, note: string) => Promise<void>; busy: boolean }) {
  const [p, setP] = useState<any>(current);
  const [note, setNote] = useState("");
  useEffect(() => setP(current), [current]);
  if (!p) return null;
  const set = (path: string[], v: unknown) => setP((old: any) => {
    const next = structuredClone(old);
    let o = next;
    for (const k of path.slice(0, -1)) o = o[k] ??= {};
    o[path[path.length - 1]] = v;
    return next;
  });
  const dims = p.dimensions ?? {};
  const changed = JSON.stringify(p) !== JSON.stringify(current);
  const dimRow = (key: string, name: string, q: string, threshold?: string, required?: boolean) => (
    <div className="dimrow" key={key}>
      <label className="check"><input type="checkbox" checked={required || dims[key] !== false} disabled={required} onChange={(e) => set(["dimensions", key], e.target.checked)} /> <b>{name}</b></label>
      <span className="small muted grow">{q}{required ? " Always on." : ""}</span>
      {threshold ? <label className="thr">Threshold <input type="number" min={50} max={100} value={p.thresholds?.[threshold] ?? 85} onChange={(e) => set(["thresholds", threshold], Number(e.target.value))} /></label>
        : <span className="small muted thr">rules run as code</span>}
    </div>
  );
  return (
    <details className="ac-card" open>
      <summary><b>Current rules</b> <span className="small muted">edit and propose a new version</span></summary>
      <label className="check big"><input type="checkbox" checked={!!p.enabled} onChange={(e) => set(["enabled"], e.target.checked)} /> <b>AI agents review drafts on this site</b></label>
      <h4>Dimensions</h4>
      {dimRow("intent", "Intent", "Does it do what the brief asked?", "intent", true)}
      {dimRow("brand", "Brand", "Does it sound like us?", "brand")}
      {dimRow("policy", "Policy", "Is it correct and safe? A new claim is always checked.", "policy")}
      {dimRow("ui", "UI", "Schema, links, SEO, accessibility.")}
      <label className="check"><input type="checkbox" checked={p.general_knowledge !== false} onChange={(e) => set(["general_knowledge"], e.target.checked)} />
        Well-established general knowledge (textbook definitions, documented history) can pass without a source. Claims about us, figures and anything time-sensitive always need one.</label>
      <h4>Change classes</h4>
      <div className="ac-grid">
        <label>Minor edit limit (words changed)<input type="number" min={0} max={500} value={p.minor_edit_words ?? 30} onChange={(e) => set(["minor_edit_words"], Number(e.target.value))} /></label>
        <label>Token budget per review<input type="number" min={1000} step={1000} value={p.token_budget ?? 15000} onChange={(e) => set(["token_budget"], Number(e.target.value))} /></label>
        <label>Shared item: Approver when used on more than (pages)<input type="number" min={1} value={p.shared_usage_limit ?? 10} onChange={(e) => set(["shared_usage_limit"], Number(e.target.value))} /></label>
        <label>Spot checks (% of auto-approvals)<input type="number" min={0} max={100} value={Math.round((p.spot_check_rate ?? 0.05) * 100)} onChange={(e) => set(["spot_check_rate"], Number(e.target.value) / 100)} /></label>
      </div>
      <label>Allowed link domains (links elsewhere get a policy check)<input value={(p.allowed_link_domains ?? []).join(", ")} onChange={(e) => set(["allowed_link_domains"], lines(e.target.value))} placeholder="litecms.dev, github.com" /></label>
      <label>Product and partner names (count as claim signals)<input value={(p.product_names ?? []).join(", ")} onChange={(e) => set(["product_names"], lines(e.target.value))} placeholder="LiteCMS Cloud, Acme Partner" /></label>
      <h4>Manual-approval list</h4>
      <label className="check"><input type="checkbox" checked={p.manual_approval?.new_url !== false} onChange={(e) => set(["manual_approval", "new_url"], e.target.checked)} /> New pages</label>
      <label className="check"><input type="checkbox" checked={p.manual_approval?.url_change !== false} onChange={(e) => set(["manual_approval", "url_change"], e.target.checked)} /> URL changes on live pages</label>
      <label>Content types (schema keys)<input value={(p.manual_approval?.schemas ?? []).join(", ")} onChange={(e) => set(["manual_approval", "schemas"], lines(e.target.value))} placeholder="LegalPage" /></label>
      <label>URL sections<input value={(p.manual_approval?.paths ?? []).join(", ")} onChange={(e) => set(["manual_approval", "paths"], lines(e.target.value))} placeholder="/legal, /pricing" /></label>
      <label>Why this change<input value={note} onChange={(e) => setNote(e.target.value)} placeholder="e.g. Pricing pages need a person until the key facts are complete" /></label>
      <div className="ac-row"><button className="btn pri" disabled={busy || !changed} onClick={() => onPropose(p, note)}>Propose as a new version</button>
        {changed && <button className="btn ghost" onClick={() => setP(current)}>Discard edits</button>}</div>
    </details>
  );
}

// ───────────────────────── Standards ─────────────────────────

function Standards({ site, meId }: { site: string; meId: string }) {
  const [kind, setKind] = useState<"brand" | "policy">("brand");
  return (
    <>
      <div className="seg sm" role="group" aria-label="Standards">
        <button className={kind === "brand" ? "on" : ""} onClick={() => setKind("brand")}>Brand</button>
        <button className={kind === "policy" ? "on" : ""} onClick={() => setKind("policy")}>Policy</button>
      </div>
      <p className="small muted">Upload what you already have. LiteCMS prepares it once per version: short numbered rules, code-checked term, name and domain lists,
        key facts and ~300-word passages. Reviews only send the rules and the 2–3 passages that match each claim, never the whole documents or brand CSS.</p>
      <Configs key={kind} site={site} kind={kind} meId={meId} editor={(active, propose) => <StandardsEditor kind={kind} current={active} onPropose={propose} />} />
    </>
  );
}

type Src = { name: string; kind: string; text: string };

function StandardsEditor({ kind, current, onPropose }: { kind: "brand" | "policy"; current: any; onPropose: (body: any, note: string) => Promise<void> }) {
  const empty = { rules: [], preferred_terms: [], banned_terms: [], names: [], domains: [], key_facts: [], sources: [] };
  const base = current ?? empty;
  const [sources, setSources] = useState<Src[]>(base.sources ?? []);
  const [rules, setRules] = useState<string>((base.rules ?? []).join("\n"));
  const [terms, setTerms] = useState<string>((base.preferred_terms ?? []).map((t: any) => `${t.use} | ${t.not}`).join("\n"));
  const [banned, setBanned] = useState<string>((base.banned_terms ?? []).join(", "));
  const [names, setNames] = useState<string>((base.names ?? []).join(", "));
  const [domains, setDomains] = useState<string>((base.domains ?? []).join(", "));
  const [facts, setFacts] = useState<string>((base.key_facts ?? []).map((f: any) => [f.fact, f.value, f.unit ?? "", f.valid_until?.slice(0, 10) ?? "", f.source ?? ""].join(" | ")).join("\n"));
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);
  const [reprepare, setReprepare] = useState(false);
  const submit = async () => {
    setBusy(true);
    const body: any = {
      sources,
      preferred_terms: terms.split("\n").map((l: string) => l.split("|").map((x) => x.trim())).filter((x: string[]) => x[0] && x[1]).map(([use, not]: string[]) => ({ use, not })),
      banned_terms: lines(banned), names: lines(names), domains: lines(domains),
      key_facts: facts.split("\n").map((l) => l.split("|").map((x) => x.trim())).filter((x) => x[0] && x[1])
        .map(([fact, value, unit, valid_until, source]) => ({ fact, value, unit: unit || null, valid_until: valid_until || null, source: source || null })),
    };
    // Leave rules (and lists) empty to have them prepared from the sources again.
    if (!reprepare) body.rules = rules.split("\n").map((x: string) => x.trim()).filter(Boolean);
    else { body.preferred_terms = []; body.banned_terms = []; body.key_facts = []; }
    await onPropose(body, note);
    setBusy(false);
  };
  return (
    <details className="ac-card" open={!current}>
      <summary><b>{current ? "Active standards" : "No standards yet"}</b> <span className="small muted">edit and propose a new version</span></summary>
      <h4>Sources</h4>
      {sources.map((s, i) => (
        <div key={i} className="ac-source">
          <div className="ac-row">
            <input value={s.name} onChange={(e) => setSources(sources.map((x, j) => j === i ? { ...x, name: e.target.value } : x))} placeholder="Name" />
            <select value={s.kind} onChange={(e) => setSources(sources.map((x, j) => j === i ? { ...x, kind: e.target.value } : x))}>
              <option value="guide">Brand guide</option><option value="terms">Term list</option><option value="policy">Policy document</option>
            </select>
            <button className="btn ghost" onClick={() => setSources(sources.filter((_, j) => j !== i))}>Remove</button>
          </div>
          <textarea rows={4} value={s.text} onChange={(e) => setSources(sources.map((x, j) => j === i ? { ...x, text: e.target.value } : x))}
            placeholder={s.kind === "policy" ? "Team plan price: $12 per author per month (until 2027-06-30)\n\nParagraphs become passages…" : "- Write plain, direct sentences.\n- Say LiteCMS, not Lite CMS.\n- Never say world-class."} />
          <small className="muted">{s.text.split(/\s+/).filter(Boolean).length} words</small>
        </div>
      ))}
      <button className="btn ghost" onClick={() => setSources([...sources, { name: kind === "brand" ? "Brand guide" : "Policy document", kind: kind === "brand" ? "guide" : "policy", text: "" }])}>Add a source</button>
      <label className="check"><input type="checkbox" checked={reprepare} onChange={(e) => setReprepare(e.target.checked)} /> Prepare rules, terms and key facts again from the sources (replaces the edits below)</label>
      {!reprepare && <>
        <label>Rules (one per line, numbered when sent){kind === "brand" ? "" : " — usually empty for policy"}<textarea rows={6} value={rules} onChange={(e) => setRules(e.target.value)} /></label>
        <div className="ac-grid">
          <label>Preferred terms (use | not, one per line)<textarea rows={3} value={terms} onChange={(e) => setTerms(e.target.value)} placeholder="LiteCMS | Lite CMS" /></label>
          <label>Banned terms<textarea rows={3} value={banned} onChange={(e) => setBanned(e.target.value)} placeholder="world-class, revolutionary" /></label>
          <label>Product and partner names<textarea rows={2} value={names} onChange={(e) => setNames(e.target.value)} /></label>
          <label>Allowed link domains<textarea rows={2} value={domains} onChange={(e) => setDomains(e.target.value)} /></label>
        </div>
        <label>Key facts (fact | value | unit | valid until | source)<textarea rows={4} value={facts} onChange={(e) => setFacts(e.target.value)} placeholder="Team plan price | $12 | per author per month | 2027-06-30 | Pricing sheet" /></label>
      </>}
      <label>Why this change<input value={note} onChange={(e) => setNote(e.target.value)} /></label>
      <div className="ac-row"><button className="btn pri" disabled={busy} onClick={submit}>{busy ? "Preparing…" : "Propose as a new version"}</button></div>
    </details>
  );
}

// ───────────────────────── Insights ─────────────────────────

function Insights({ site, onOpenRun }: { site: string; onOpenRun: (id: string) => void }) {
  const [days, setDays] = useState(30);
  const [d, setD] = useState<any>(null);
  const [msg, setMsg] = useState<Msg>(null);
  const load = useCallback(() => { read("review_insights", site, { days }).then(setD).catch((e) => setMsg({ text: (e as Error).message, tone: "error" })); }, [site, days]);
  useEffect(load, [load]);
  if (!d) return <><Note msg={msg} />{!msg && <p className="muted">Loading…</p>}</>;
  const rateTable = (title: string, rows: any[], what = "Returned") => (
    <div><h4>{title}</h4>{rows.length === 0 ? <p className="small muted">No data yet.</p> :
      <table className="ac-table compact"><thead><tr><th></th><th className="num">Reviews</th><th className="num">{what}</th><th className="num">Rate</th></tr></thead>
        <tbody>{rows.map((r) => <tr key={r.key}><td>{r.key}</td><td className="num">{r.reviews}</td><td className="num">{r.returned}</td><td className="num">{pct(r.returnRate)}</td></tr>)}</tbody></table>}</div>
  );
  return (
    <>
      <div className="ac-row"><select aria-label="Period" value={days} onChange={(e) => setDays(Number(e.target.value))}>
        <option value={7}>Last 7 days</option><option value={30}>Last 30 days</option><option value={90}>Last 90 days</option></select></div>
      {d.alerts.length > 0 && <section className="ac-alerts">
        {d.alerts.map((a: any) => (
          <div key={a.id} className="ac-alert">
            <b>{a.kind === "spot_check_disagreement" ? "Spot checks disagree" : a.kind === "return_rate_jump" ? "Returns jumped after an activation" : "Reviews over budget"}</b>
            <p>{a.detail}</p>
            <div className="ac-row">
              {a.runIds.slice(0, 5).map((id: string) => <button key={id} className="chip" onClick={() => onOpenRun(id)}>Review {id.slice(-6)}</button>)}
              <span className="sp" />
              <button className="btn ghost" onClick={async () => { await attempt(() => write("dismiss_review_alert", site, { alert_id: a.id }), setMsg); load(); }}>Dismiss</button>
            </div>
          </div>))}
      </section>}
      <div className="scores">
        <div className="sc"><small>Reviews</small><b>{d.reviews}</b><small>{Object.entries(d.outcomes).map(([k, v]) => `${v} ${OUTCOME[k]?.[0] ?? k}`).join(" · ")}</small></div>
        <div className="sc"><small>No AI needed</small><b>{pct(d.aiFreeShare)}</b><small>minor edits, links, images, reorders</small></div>
        <div className="sc"><small>Tokens per review</small><b>{fmt(d.avgTokens)}</b><small>{d.overBudget} over budget</small></div>
        <div className="sc"><small>Tokens this month</small><b>{fmt(d.tokensThisMonth)}</b><small>agent review only</small></div>
        <div className={`sc ${d.spotCheckDisagreement > 0.1 ? "low" : ""}`}><small>Spot-check disagreement</small><b>{pct(d.spotCheckDisagreement)}</b><small>last {d.spotChecks} checks</small></div>
      </div>
      <div className="ac-two">{rateTable("Return rate by change class", d.byChangeClass)}{rateTable("Failures by dimension", d.byDimension, "Failed")}</div>
      <Note msg={msg} />
    </>
  );
}

