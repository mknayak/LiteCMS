# LiteCMS Studio

A thin, chat-first web app for **authors and approvers** who won't set up an MCP client. Studio is itself an MCP client of `LiteCMS.MCP`, so it uses the same tools, permissions and audit as Claude Code or VS Code. There is still no form-based authoring UI.

```
Browser ──SSE/JSON──► Studio server (Node) ──Claude Agent SDK──► Claude (the application's Anthropic key)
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
2. **Add the application's Anthropic key**: a global Admin sets it in Settings → AI key and allowances (or set `STUDIO_ANTHROPIC_API_KEY`). Everyone's chats run on it, each person within a monthly token allowance (1M by default).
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

**One chat per page.** A chat is about one page (or item). Opening another page in the navigator ends the current chat and starts a fresh one; the old chat is saved for its page (in `data/studio.json`, per user) and shown read-only when you come back, with **Continue** (the AI gets a short summary of it, up to ~3,000 characters, never the whole transcript) or **Start fresh**. A general chat (no page open) attaches itself to the first page it opens or creates. This keeps every request small.

**Changes apply directly.** When the AI knows what to do, draft edits (create, update, blocks, SEO, brief) happen without a confirm prompt: they only change the draft, nothing reaches visitors, and History reverts them. Submitting (which may now auto-publish after AI review), moving a page, unpublishing, rolling back, publishing and any edit to a shared item under `/data` still show a Confirm button.

**Admin settings.** Settings has **You** (your monthly usage) and **AI key and allowances** (global Admin: the application key, the default monthly allowance, and per-user usage with an editable allowance).

**Admin mode.** Site Admins get a third switch, **Admin**, for agent review: **Reviews** (every review, filterable by outcome, change class, failed dimension and period; opening one shows what changed, checks run and skipped and why, scores, evidence, sources, reasoning with an **Explain** button, the rules and standards versions used, tokens, the timeline and the spot-check verdict), **Rules** and **Standards** (edit and *propose* a new version, **Dry run**, **Approve and activate** by a different Admin, **Reject**, **Roll back**, **Export as JSON**) and **Insights** (return rates, AI-free share, tokens, spot-check disagreement and alerts). It calls the same MCP tools through `GET/POST /api/review-admin/:tool` (an allow-list; LiteCMS enforces the permissions).

**Token allowance.** Usage is counted per user per calendar month (UTC) from the SDK's `modelUsage`: input + output + cache writes, plus cache reads at a tenth (they cost a tenth). At 80% the chat warns; at 100% new chats and messages are refused until the 1st or until an Admin raises that person's allowance.

**Approver view.** Users with the approver (or admin) role get an Author / Approver switch. The approver view is a review screen: the queue (`approval_queue`), check results grouped by check, the diff against live, affected live pages, comments, a note, and the two decisions (`review_submission`, `approve`, `reject`). "Ask AI about it" opens a chat task for the submission.

On screens under 980px the author view shows one pane at a time with tabs.

## How it follows the design

| Rule | How |
|---|---|
| Only LiteCMS tools | `tools: []` turns off the SDK's shell, file and web tools; `strictMcpConfig` loads only the LiteCMS server |
| Confirmations are buttons, not a model round-trip | `canUseTool` lets read-only tools, `dry_run` and draft edits through; submit, moves, publishing, rollback, admin tools and edits to shared `/data` items pause for a Confirm/Decline card |
| Previews, diffs, checks stay out of the model's context | After a write, Studio calls `get_preview` and `check_draft` itself and pushes the results to the side panel |
| Small contexts | `persistSession: false` and one task per page. A saved chat is shown, not resent; continuing it sends a short summary. Resuming work builds a short brief from `get_item` and `my_work` |
| Runaway sessions stop | `maxTurns` (default 40) and `maxBudgetUsd` (default $2) per task |
| One application key | Encrypted (AES-256-GCM, key derived from `STUDIO_SECRET`) in `data/studio.json`, never sent to the browser. Older per-site and personal keys are used only when no application key is set |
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
| `STUDIO_ANTHROPIC_API_KEY` | unset (set it here or in Settings → AI key and allowances; the Settings value wins) |
| `STUDIO_MONTHLY_TOKENS` | `1000000` (default allowance per user; Admins can change it in Settings) |
