export type Me = {
  user: { id: string; email: string; name: string };
  globalRoles: string[];
  sites: Array<{ site: string; name: string; roles: string[] }>;
};

export type Prompt = { id: string; key: string; title: string; body: string; starter: boolean; scope: string; placeholders: string[] };

export type TaskEvent =
  | { type: "user"; text: string }
  | { type: "delta"; text: string }
  | { type: "tool"; id: string; name: string; summary: string }
  | { type: "tool_result"; id: string; ok: boolean; summary: string }
  | { type: "confirm"; id: string; tool: string; summary: string; args: Record<string, unknown> }
  | { type: "confirm_resolved"; id: string; allowed: boolean }
  | { type: "panel"; kind: "preview" | "checks" | "changes"; data: any }
  | { type: "done"; subtype: string; costUsd?: number; turns?: number }
  | { type: "error"; message: string }
  | { type: "step_up"; url: string; action: string }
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
