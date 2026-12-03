# LiteCMS Studio

A thin, chat-first web app for **authors and approvers** who won't set up an MCP client. Studio is itself an MCP client of `LiteCMS.MCP`, so it uses the same tools, permissions and audit as Claude Code or VS Code. There is still no form-based authoring UI.

```
Browser ──SSE/JSON──► Studio server (Node) ──Claude Agent SDK──► Claude (your Anthropic key)
                           │                       │
                           │                       └─ MCP (only mcp__litecms__*) ─┐
                           └─ direct MCP calls (task list, previews, diffs, checks) ─► LiteCMS.MCP
```

## Run it

```bash
cd studio
cp .env.example .env        # set STUDIO_SECRET to a long random string
npm install
npm run dev                 # server on :5090, web app on http://localhost:5173
# production: npm run build && npm start   (serves the web app from :5090)
```

LiteCMS.MCP must be running (default `http://localhost:5080/mcp`).

1. **Sign in with LiteCMS**: Studio sends you to the LiteCMS sign-in page (passkey, SSO, or email code + authenticator) and back. With `npm run dev`, set `STUDIO_PUBLIC_URL=http://localhost:5173` in `.env` so the sign-in returns to the Vite app.
2. **Add an Anthropic key** in Settings: a site Admin sets one key per site; anyone can add a personal key, which takes precedence.
3. Pick a **starter** (Create a page, Update an existing page, Resume my work, Review my queue), resume an item from **My work**, or type a request.

Optional: `GET /api/screenshot` (full-page PNG of a preview link) needs `npx playwright install chromium`.

## The three panes

| Pane | What it's for | How |
|---|---|---|
| **Navigator** (left) | Seeing what exists: my work, the page tree (`/web`), shared content (`/data`), search | Read-only: `browse_hierarchy`, `search_content`, `my_work`. Opening an item shows it in the canvas and adds it to the chat context |
| **Chat** (middle) | Creating and changing things | The agent, as before. Starters and common prompts come from `list_prompt_templates`. Context chips (the open item, a picked block) travel with the next message as a short `[Studio context]` block |
| **Canvas** (right) | Proof | Preview, Zones and blocks, Changes, Checks, JSON, History, from `get_item`, `get_preview`, `check_draft`, `diff_versions`. Clicking a block in the preview (or in Zones and blocks) points at it in chat |

The preview loads `get_preview`'s signed link with `?pick=1`, which makes LiteCMS add a small picker script (hover outline, click posts the block id to Studio). The iframe runs scripts but without `allow-same-origin`, so the preview can't reach Studio. Published pages never get the script.

**Buttons, not prompts, for deterministic actions.** Submit for review, Withdraw, Unpublish, Make live again (rollback), and the approver's Approve and publish / Request changes each call exactly one LiteCMS tool through `POST /api/actions`, after a confirm step in the button. No model, no tokens; permissions, checks, step-up and audit are LiteCMS's as usual.

**Approver view.** Users with the approver (or admin) role get an Author / Approver switch. The approver view is a review screen: the queue (`approval_queue`), check results grouped by check, the diff against live, affected live pages, comments, a note, and the two decisions (`review_submission`, `approve`, `reject`). "Ask AI about it" opens a chat task for the submission.

On screens under 980px the author view shows one pane at a time with tabs.

## How it follows the design

| Rule | How |
|---|---|
| Only LiteCMS tools | `tools: []` turns off the SDK's shell, file and web tools; `strictMcpConfig` loads only the LiteCMS server |
| Confirmations are buttons, not a model round-trip | `canUseTool` pauses every write tool and shows a Confirm/Decline card; read-only tools (MCP `readOnlyHint`) and `dry_run` calls run without asking |
| Previews, diffs, checks stay out of the model's context | After a write, Studio calls `get_preview` and `check_draft` itself and pushes the results to the side panel |
| No chat history | `persistSession: false`; the conversation lives in memory for the life of the task. Resuming builds a short brief from `get_item` and `my_work` and starts a fresh session |
| Runaway sessions stop | `maxTurns` (default 40) and `maxBudgetUsd` (default $2) per task |
| Bring your own key | Anthropic keys are encrypted (AES-256-GCM, key derived from `STUDIO_SECRET`) in `data/studio.json`, never sent to the browser |
| Sign-on | OAuth 2.1 + PKCE as a registered public client (dynamic registration, once). Tokens stay on the Studio server, encrypted in memory; access tokens (30 min) refresh on demand; when LiteCMS ends the sign-in (24 h, sign-out, deactivation) Studio asks you to sign in again. `STUDIO_ALLOW_API_KEY=true` keeps API-key sign-in for development |
| Agents never hold a LiteCMS token | Each task's agent talks to `/mcp-proxy/<task>` on Studio with a random per-task secret; the proxy adds your current access token |
| Step-up | When publishing or an admin change needs a fresh check, the chat shows **Confirm in LiteCMS** (opens `/step-up`), then **retry** |
| Prompt templates | Starters and common prompts come from LiteCMS (`list_prompt_templates`); using one bumps a counter only |
| Audit | Every tool call reaches LiteCMS with the user's own key and agent `litecms-studio/0.1` |

## Configuration (`.env`)

| Variable | Default |
|---|---|
| `LITECMS_MCP_URL` | `http://localhost:5080/mcp` |
| `LITECMS_INTERNAL_URL` | unset; where Studio's server reaches LiteCMS when browsers use another address (Docker Compose sets `http://mcp:5080`) |
| `STUDIO_SECRET` | required (24+ chars) |
| `PORT` | `5090` |
| `STUDIO_MODEL` | `claude-sonnet-5-5` |
| `STUDIO_MAX_TURNS` | `40` |
| `STUDIO_TASK_BUDGET_USD` | `2` |
| `STUDIO_DATA` | `data` |
