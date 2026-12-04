export type Me = {
  user: { id: string; email: string; name: string };
  globalRoles: string[];
  sites: Array<{ site: string; name: string; roles: string[] }>;
  usage?: { used: number; allowance: number; percent: number; warn: boolean; blocked: boolean; resetsOn: string };
  aiReady?: boolean;
};

export type Prompt = { id: string; key: string; title: string; body: string; starter: boolean; scope: string; placeholders: string[] };

export type TaskEvent =
  | { type: "user"; text: string }
  | { type: "delta"; text: string }
  | { type: "tool"; id: string; name: string; summary: string }
  | { type: "tool_result"; id: string; ok: boolean; summary: string }
  | { type: "confirm"; id: string; tool: string; summary: string; args: Record<string, unknown> }
  | { type: "confirm_resolved"; id: string; allowed: boolean }
  | { type: "panel"; kind: "preview" | "checks" | "changes" | "focus"; data: any }
  | { type: "done"; subtype: string; costUsd?: number; turns?: number }
  | { type: "error"; message: string }
  | { type: "step_up"; url: string; action: string }
  | { type: "usage"; used: number; allowance: number; percent: number; warn: boolean; blocked: boolean; resetsOn: string }
  | { type: "bound"; item: string }
  | { type: "closed" };

export async function api<T = any>(path: string, init?: { method?: string; body?: unknown }): Promise<T> {
  const res = await fetch(path, {
    method: init?.method ?? (init?.body ? "POST" : "GET"),
    headers: init?.body ? { "Content-Type": "application/json" } : undefined,
    body: init?.body ? JSON.stringify(init.body) : undefined,
    credentials: "same-origin",
  });
  const json = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(json.error ?? `${res.status} ${res.statusText}`);
  return json as T;
}

/** Shapes returned by LiteCMS tools that the navigator and canvas read. */
export type ItemSummary = {
  id: string; site: string; kind: string; path: string; url?: string | null; name: string; schema?: string | null;
  latestVersionId?: string | null; latestState?: string | null; liveVersionId?: string | null; archived: boolean;
};
export type TreeNode = { item: ItemSummary; childCount: number; children?: TreeNode[] | null };
export type VersionSummary = { id: string; versionNo: number; state: string; locale: string; createdBy: string; updatedAt: string; title?: string | null; submitNote?: string | null; stateLabel?: string | null };
/** Agent review (get_review). */
export type ReviewCheck = { name: string; passed: boolean; evidence: string; source?: string | null; path?: string | null; deterministic?: boolean };
export type DimensionView = { dimension: "intent" | "brand" | "policy" | "ui"; passed: boolean; score?: number | null; threshold?: number | null; skipped: boolean; error?: string | null; checks: ReviewCheck[]; note?: string | null };
export type ReviewView = {
  runId: string; versionId: string; versionNo: number; status: "running" | "completed" | "failed";
  outcome: "pending" | "auto_approved" | "awaiting_approval" | "returned" | "superseded"; reason?: string | null; dimensions: DimensionView[];
  model?: string | null; startedAt: string; finishedAt?: string | null; reviewHash: string; current: boolean; spotCheck: boolean; spotCheckVerdict?: string | null;
};
export type Brief = { audience?: string; purpose?: string; key_points?: string[]; call_to_action?: string; length_and_format?: string; sources?: string[]; embargo_until?: string; expires_at?: string };
export type ReviewStatus = { state: string; stateLabel: string; brief: Brief; briefMissing: string[]; reviewEnabled: boolean; latest?: ReviewView | null; history: ReviewView[]; nextStep: string };
export type Finding = { check: string; severity: string; message: string; path?: string | null };
export type Checks = { errors: number; warnings: number; findings: Finding[] };
export type DiffEntry = { path: string; op: string; before?: unknown; after?: unknown };
export type Preview = { versionId: string; url: string; jsonUrl: string; expiresAt: string; channels?: Array<{ channel: string; name: string; url: string; builtIn?: boolean }> };
export type ItemDetail = {
  item: ItemSummary; latest?: VersionSummary | null; live?: VersionSummary | null; versions: VersionSummary[];
  fields?: Record<string, any> | null; meta?: Record<string, any> | null; preview?: Preview | null; checks?: Checks | null; review?: ReviewStatus | null;
};
/** Something the author pointed at; sent with the next chat message so the AI knows what "this" is. */
export type Pointer = { key: string; label: string; brief: string };
