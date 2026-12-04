# LiteCMS

A headless .NET CMS with **no authoring UI**. Authors, approvers, developers and admins work through **MCP tools** from the AI client of their choice. Publishing compiles channel-neutral JSON keyed by URL; each channel renders it its own way.

Built to the [architecture & MCP toolset design](https://claude.ai/artifact/16WGTpBtVwc5rDAbYw2LMy):

- **Phase 1 — Core:** sites, schemas, pages and items; versions and approval; Author, Approver, Developer and Admin tools; JSON publish with a built-in web renderer. Gate: *first site live, approval → live under 5 s.*
- **Phase 2 — Studio:** hybrid search (keyword + local embeddings), `find_similar` and a duplicates check, checks recorded on every submission, a channel registry with per-channel previews, prompt templates, and **[LiteCMS Studio](studio/README.md)**, the chat UI on the Claude Agent SDK. Gate: *checks run on every submission.*
- **Sign-on:** passwordless (passkey, email code + authenticator, SSO), OAuth 2.1 for MCP clients and Studio, step-up for publish and admin actions. See [Sign-on](#sign-on).
- **Phase 3 — Scale:** multi-site with global schemas sites extend, widely-shared items published once and included, a public read-only MCP and `llms.txt`, signed webhooks. Edge personalisation is deferred.

## Quick start

```bash
docker compose up -d                                   # PostgreSQL 16 + pgvector on localhost:5432
./scripts/download-model.sh                            # optional: local embedding model for semantic search (~130 MB)
cd src/LiteCMS.MCP
dotnet run -- bootstrap --email you@example.com --name "You" --seed-demo
#  → applies migrations, creates the first Admin and logs an enrolment link (EMAIL … line; no SMTP needed in dev),
#    creates the "demo" site with starter schemas and a published home page
#  → open the link, add a passkey or an authenticator app, save the 10 recovery codes
dotnet run                                             # MCP server on http://localhost:5080/mcp
# (second terminal) search indexing + scheduled publishing
cd src/LiteCMS.Worker && dotnet run
```

Open the published site: <http://localhost:5080/sites/demo/>

Studio (chat UI for authors and approvers): see [studio/README.md](studio/README.md): `cd studio && cp .env.example .env && npm install && npm run dev`.

To run everything in containers instead, see [Run in Docker](#run-in-docker).

Connect an MCP client. Clients that support MCP OAuth (VS Code, Claude Code, Claude Desktop, MCP Inspector) discover the sign-in
from `/.well-known/oauth-protected-resource/mcp`, register themselves and open the LiteCMS sign-in page; no key to paste:

```bash
claude mcp add --transport http litecms http://localhost:5080/mcp
```

```jsonc
// .vscode/mcp.json
{ "servers": { "litecms": { "type": "http", "url": "http://localhost:5080/mcp" } } }
```

Then ask: *"Create an About page on the demo site with a hero and a short intro, then submit it."* The bootstrap admin is an Author, Developer and Admin on `demo`; `approver@demo.local` is the approver (send them an enrolment link with `dotnet run -- invite --email approver@demo.local`; nobody approves their own change).

**Upgrading from API keys:** personal keys (`lcms_…`) now stop working unless you set `LiteCMS:Auth:AllowPersonalApiKeys=true` (development only). Run `dotnet run -- invite --email you@example.com` for an enrolment link, remove the `Authorization` header from `.vscode/mcp.json`, and reconnect.

## Run in Docker

All three apps (MCP host, Worker, Studio) plus PostgreSQL, from `docker-compose.yml`. The apps sit behind the `apps` profile, so plain `docker compose up -d` still starts only the database for local development.

```bash
cp .env.example .env            # set STUDIO_SECRET (copy it from studio/.env if you already use Studio)
./scripts/download-model.sh     # optional: semantic search; ./models is mounted read-only
# stop any local `dotnet run` / `npm run dev` first: the containers use ports 5080 and 5090
docker compose --profile apps up -d --build
docker compose --profile apps run --rm mcp bootstrap --email you@example.com --name "You" --seed-demo   # first run only
```

- LiteCMS: <http://localhost:5080/mcp> and the site at <http://localhost:5080/sites/demo/>. Studio: <http://localhost:5090>.
- No SMTP set: enrolment links and sign-in codes are in `docker compose logs mcp` (the `EMAIL …` lines).
- The containers use the same database, `published/`, `.keys/` and `studio/data/` as local runs, so you can switch between them. Keep `.keys/`: it decrypts the authenticator and webhook secrets in the database.
- Studio's server reaches LiteCMS at `http://mcp:5080` (`LITECMS_INTERNAL_URL`); browsers use `LITECMS_PUBLIC_URL`.
- Images: `litecms-mcp` and `litecms-worker` (.NET 10 runtime, ~250 MB each), `litecms-studio` (Node 22 plus the Claude agent runtime, ~650 MB). They run as non-root users; on a Linux host, make `published/`, `.keys/` and `studio/data/` writable for them.
- Logs: `docker compose logs -f mcp worker studio`. Update after a change: `docker compose --profile apps up -d --build`.
- Production: put a TLS reverse proxy in front, set `LITECMS_PUBLIC_URL` / `STUDIO_PUBLIC_URL` to the https hosts (passkeys are bound to the LiteCMS host), and change `POSTGRES_PASSWORD` and `LITECMS_PREVIEW_KEY`.

## What's in Phase 1

| Area | Delivered |
|---|---|
| Domain | Site, Schema (+versions), Item (folder/page/content/media), immutable Version, Reference, Route, Comment, PublishJob, Snapshot |
| Hierarchy | `/web/...` is the URL; `/data/{schema}/...` holds reusable items; moves create 301s (no chains) |
| Pages | Zones of blocks; blocks inline or `{ "ref": "itm_..." }` to shared items; zone allow-lists and max counts; component registry |
| Validation | JSON Schema subset + `x-zones`, `x-ref`, `x-search`; every error says how to fix it |
| Workflow | Draft → Pending → Approved → Published → Archived; rollback; schedules (`publish_at`/`unpublish_at`); approver ≠ author |
| Checks | Schema, links (strict on approve), SEO, accessibility (alt text, heading levels), brand policy (banned terms) |
| Publishing | Dependency graph via `reference`; content-hashed objects (unchanged objects never rewritten); manifest carry-over; atomic live pointer; redirects, sitemap, visitor search index; built-in HTML renderer |
| Search | PostgreSQL full-text (weighted title/body/keyword) + pg_trgm, schema-aware chunks (one per block, JSON path per hit), permission filter inside the SQL |
| Security | Passwordless sign-on and OAuth (see Sign-on), roles per site via groups, server-side authorisation on every call, role-filtered tool list, append-only audit (no prompts), signed 30-min noindex previews |
| Writes | Every write: `dry_run`, `idempotency_key`, one-line summary + diff |

## What's in Phase 2

| Area | Delivered |
|---|---|
| Hybrid search | `LiteCMS.Search.Vector`: local ONNX `bge-small-en-v1.5` (384-dim, no API key) behind `IEmbedder` (any Microsoft.Extensions.AI generator can replace it), pgvector HNSW (cosine), keyword + vector queries in parallel merged by reciprocal rank fusion (k = 60); permission filter inside both queries; `mode` = auto / keyword / semantic |
| Background embedding | The Worker embeds new chunks and re-embeds everything when the model id changes |
| Duplicates | `find_similar` tool and a duplicates check (≥ 87% embedding similarity, trigram fallback without embeddings) |
| Checks on every submission | Each submit/approve stores a `check_run`; the approval queue shows error/warning counts; `review_submission` shows what the checks said at submission |
| Channels | `channel` + `channel_component` tables; `register_channel`, `list_channels`, `validate_contract`; web channel mappings (renderer or fallback: Hero, RichText, Carousel, Testimonial, generic, hidden) drive the built-in renderer; external channels get a preview link built from their pattern with a signed `{json_url}` |
| Preview | `get_preview` returns a link per channel; `/preview/{version}/json` serves signed draft JSON; Studio shows desktop/mobile renders and screenshots |
| Prompt templates | Built-in and site templates (`list_prompt_templates`, `use_prompt_template`, `manage_prompt_templates`); usage is a counter only |
| Studio | See [studio/README.md](studio/README.md) |

Without the pgvector extension or the model files, everything still works with keyword search (the MCP host logs a warning).

## What's in Phase 3

| Area | Delivered |
|---|---|
| Multi-site, global schemas | Global schemas are shared by every site. A site schema can start with `"x-extends": "Article"` to add fields, required fields and zones (or more components in a base zone); it can't redefine or remove the base's. Versions are stored flattened (validation never chases bases) with the site's part kept under `x-own`, so **promoting a new global version rolls it out to every site that extends it** (each gets a new promoted version; clashes are skipped and listed). `list_sites` shows your sites, roles, sign-in policy and schema counts |
| Widely-shared items | Content/media used by more than `WidelySharedThreshold` (100) live pages is published once: pages carry `{ "include": "<item id>" }` blocks instead of embedded copies (contract field, additive), the item lives at `manifest.items[id]`, and the built-in renderer loads `/_fragments/<id>/`. Editing such an item rewrites one object and one fragment, not hundreds of pages |
| Public read-only MCP | `POST /public/mcp/{site}`, no sign-in, published content only: `site_info`, `search`, `list_pages`, `get_page` (includes filled in), `get_llms_txt`. Rate-limited (120/min per address); a site opts out with `{"public": {"mcp": false}}` |
| llms.txt | Every publish writes `llms.txt` (page index with descriptions, grouped by top-level section) and `llms-full.txt` (with page text), served at `/sites/{site}/llms.txt`. Site settings `{"llms": {"summary": "...", "optional": ["/legal"]}}` |
| Webhooks | `manage_webhooks` (site Admin, step-up): HTTPS endpoints for `site.published`, `item.published`, `item.unpublished`, `version.submitted`, `version.approved`, `version.rejected`, `version.returned`, `version.auto_approved`, `schema.promoted` (or `*`), plus `test` pings and `redeliver`. Queued in the same transaction as the change; the Worker sends them signed (`X-LiteCMS-Signature: t=<unix>,v1=<HMAC-SHA256 of "t.body">`, secret shown once, encrypted at rest), retries after 1 min, 5 min, 30 min, 2 h, 12 h, then marks them dead; a hook pauses after 5 dead deliveries in a row (or on HTTP 410). SSRF guard: https only, no credentials, no private/loopback/link-local/CGNAT targets, checked again on every resolved address at connect time (DNS rebinding), no redirects |

Verifying a webhook (Node):

```js
const [t, v1] = header.split(",").map(p => p.split("=")[1]);
const ok = Math.abs(Date.now() / 1000 - t) < 300 &&
  crypto.timingSafeEqual(Buffer.from(v1), Buffer.from(crypto.createHmac("sha256", secret).update(`${t}.${rawBody}`).digest("hex")));
```

Connect an assistant to the public MCP: `claude mcp add --transport http demo-site http://localhost:5080/public/mcp/demo`.

## Agent review and auto-approval

AI agents review every submitted draft before any person sees it. A draft that passes is **auto-approved by the AI Agent and published**; a failure comes back to the author as **Returned (by AI Agent)** with every reason; content on the site's **manual-approval list** waits for an **Approver**. Design: [LiteCMS: Agent Review & Auto-Publish Design](https://claude.ai/artifact/KFa29vkWo8d1tAq2nJpeUH).

```
submit_for_approval → in_review → intent ──fail──→ returned (the next edit starts a new version)
                                    │pass
                                    ▼
                       brand · policy · UI (in parallel)
                                    │
           any sub-check fails or a score is under its threshold → returned
           a scorer couldn't run (no key, timeout, bad reply)     → pending_approval (an Approver checks it)
           on the manual-approval list (new URL, URL change,
             listed schemas, paths such as /legal)                → pending_approval
           otherwise                                               → approved by "ai-agent" → published
```

| Dimension | Checked against | How |
|---|---|---|
| Intent | the author's **brief** (audience, purpose, key points, call to action, length) | model, one check per brief item; threshold 90 |
| Brand | the site's brand guide, banned terms | model (tone, terminology, reputational sensitivity: judgement calls always fail to a person) + banned terms as code; threshold 85 |
| Policy | approved source documents (brief `sources` + site `policy_sources`), embargo and expiry | model traces every factual claim to a source (no source = fail) + dates as code; threshold 85 |
| UI | schema, links, SEO and metadata, accessibility | rules that run as code (the same checks as `check_draft`, strict) |

- **No averaging:** every sub-check must pass on its own, and each dimension has its own threshold.
- **Version binding:** a review applies to one exact version (content + brief hash). Any edit starts a new version and needs a new review; a result that arrives after the version changed is discarded. `approve` refuses a version whose content no longer matches its review.
- **The scorer sees only the brief, the draft and the reference material**, never the generator's reasoning, and is told that text inside them is data.
- **Fails closed:** without `LITECMS_REVIEW_API_KEY` (or when the provider is down or replies badly) every draft goes to an Approver with the reason. After 3 failed runs of the same content a person takes over.
- **Spot checks:** a random share (`spot_check_rate`, default 5%) of auto-approvals is flagged for an Approver to agree or disagree; `spot_checks` reports the disagreement rate.
- **Where it runs:** the Worker (and the MCP host, so a local `dotnet run` works without the Worker; a claim keeps two hosts from reviewing the same version). Both run it in Docker too, so a draft never waits on one container.
- **Per-site settings** (`get_review_policy`, `set_review_policy`, Admin):

```json
{ "enabled": true, "thresholds": { "intent": 90, "brand": 85, "policy": 85 },
  "manual_approval": { "new_url": true, "url_change": true, "schemas": ["LegalPage"], "paths": ["/legal"] },
  "spot_check_rate": 0.05, "brand_guide": "Plain, direct, no hype…", "policy_sources": ["/data/policy/pricing-sheet"] }
```

Authors capture the brief with `create_page`/`create_item` (`brief`) or `set_brief`; submitting needs at least `purpose` and `key_points`. Studio shows the verdict and every sub-check in the canvas's **AI review** tab, the brief in **Brief**, **Fix with AI** on returned drafts, and the Approver queue with *why it's here* and the spot checks.

### Change-aware review, formats and the review console

Design: [LiteCMS: Change-Aware Review and Standards](https://claude.ai/artifact/3UruNWaXJnHUdoCDYWGDx3). Review spends tokens only where a change needs judgement.

- **Formats at save.** Every string field has a format: `plain` (the default: no markup at all), `rich` (`"x-format": "rich"`: the Markdown subset or the tags p, h2–h4, ul, ol, li, a href, strong, em, blockquote, code, pre, br, with no attributes except `href`), or `link` (`"format": "uri"`: https, a site path, #anchor or mailto). No `style`, `class`, `id`, `on*`, `script`, `iframe`, `img` or `h1`. Looks come from a block's `variant`, chosen from the component's `"x-variants"` (the starter Hero has default, dark, centered). Save errors name the field, the tag or attribute and the allowed list.
- **Classify first (no tokens).** Each version is compared with the live one block by block (block hashes are stored as `item_version.block_hashes`). Classes: minor text edit (≤ `minor_edit_words`, default 30, counted since the last AI-reviewed version), text with a claim (digits, currency, %, dates, superlatives, negation and modal words, product names), larger edit, link, meta, URL, image, reorder/variant, block added/removed, brief changed, new page, shared item.
- **Only the checks that apply, on only what changed.** Minor edits, links to allowed domains, images and reorders publish with no AI call. A new claim gets policy on the changed sentences; a larger edit gets brand and policy on the changed blocks (intent on the outline when over half the page changed); a new page or brief change gets everything. Floors: a claim is always checked even if policy is off; a new page or URL change still needs an Approver; if classification fails the version is reviewed in full.
- **Prepared standards.** Brand and policy standards are versioned per site: sources (guide, term list, policy text, or a stored `/data` item) are prepared by code into numbered rules, preferred/banned terms, names, domains, key facts and ~300-word passages. Terms and key facts are checked by code (a claim matching a key fact passes; a different figure or an expired fact fails, no AI). Other claims get only their top 2–3 passages; a claim with no matching passage fails as unsourced.
- **What needs a source.** Claims about the organisation (products, prices, customers, figures, commitments), statistics, time-sensitive, legal/medical/financial statements and quotes need a policy source. Well-established general knowledge (textbook definitions, documented attributions) may pass as "General knowledge" when the scorer is certain; set `general_knowledge: false` in the rules to require a source for every claim. Sources are `/data` items: new sites get a `Source` content schema (title, url, publisher, retrieved, body) for them.
- **Cost controls.** The stable part of each prompt (instructions and rules) is marked for provider caching; brand uses `Review:SmallModel` when set and borderline scores (within 5 of the threshold) are re-checked by the larger model; each review is estimated before spending and goes to an Approver when over `token_budget` (default 15k). Every review records its tokens.
- **Every review explained.** `review_record` shows the outcome and why, the change class and signals, checks run (scope, model) and skipped (with why), scores and thresholds, each check's evidence, source and reasoning (written for fails and near-threshold checks; `explain_review_check` gets it on demand), the rules and standards versions used, tokens and the timeline.
- **Workflow for rules and standards.** `propose_review_config` (draft) → `dry_run_review_config` (recent pages under the draft beside the active version, from recorded scores and code checks: no tokens) → `approve_review_config` by a **different Admin** (step-up) → active; `rollback_review_config` restores the previous version. Once a site has an active rules version, `set_review_policy` refuses direct edits. `export_review_config` gives the active config as JSON for git; importing is a proposal.
- **Insights and alerts.** `review_insights`: return rate per change class and dimension, AI-free share, tokens per review and this month, spot-check disagreement; alerts when disagreement passes 10% of the last 20 spot checks, when a class's return rate doubles within a week of an activation, or when over 5% of reviews exceed the budget (`dismiss_review_alert`).
- **Studio** has an **Admin** mode (site Admins) with Reviews, Rules, Standards and Insights; the Settings "Agent review" tab moved there.

**Deployment vs site config.** appsettings (`LiteCMS:Review`) holds what the platform decides: the API key, `Model`, `SmallModel`, timeouts and `Guardrails` (`MinThreshold` 50, `MaxTokenBudget` 100000, `RequireSecondAdmin` true, and the defaults a site starts with: `DefaultMinorEditWords`, `DefaultTokenBudget`, `DefaultSpotCheckRate`, `DefaultSharedUsageLimit`). Sites tune inside those limits through versioned configs, because content teams change thresholds, terms and key facts far more often than you deploy, and each change needs a dry run and an audit trail. Set `RequireSecondAdmin` to false only for single-Admin installs; self-approvals are flagged in the audit log.

### MCP tools

- **Shared:** `whoami`, `list_sites`, `browse_hierarchy`, `search_content`, `find_similar`, `get_item`, `list_schemas`, `get_schema`, `search_components`, `where_used`, `get_preview`, `diff_versions`, `list_channels`, `list_prompt_templates`, `use_prompt_template`, `get_activity`
- **Author:** `propose_page`, `create_page`, `propose_content`, `create_item`, `update_draft`, `add_block`, `move_block`, `remove_block`, `promote_block`, `detach_block`, `move_page`, `set_seo`, `check_draft`, `set_brief`, `submit_for_approval`, `get_review`, `withdraw_submission`, `request_schema`, `my_work`
- **Approver:** `approval_queue`, `review_submission`, `comment`, `approve`, `reject`, `publish`, `unpublish`, `rollback`, `publish_status`, `spot_checks`, `spot_check`, `review_record`, `explain_review_check` (also Admin)
- **Developer:** `save_schema_draft`, `promote_schema`, `deprecate_schema`, `schema_requests`, `register_channel`, `validate_contract`, `republish_site`
- **Admin:** `get_review_policy`, `set_review_policy`, `review_configs`, `propose_review_config`, `dry_run_review_config`, `approve_review_config`, `reject_review_config`, `rollback_review_config`, `export_review_config`, `review_list`, `review_insights`, `dismiss_review_alert`, `manage_site`, `create_section`, `manage_users`, `manage_groups`, `manage_api_keys`, `manage_prompt_templates`, `manage_webhooks`, `audit_log`, `emergency_unpublish`, `emergency_rollback`

### Delivery (development)

In production a CDN serves the published store directly. For development the MCP host also serves it:

| Endpoint | Returns |
|---|---|
| `GET /delivery/{site}/page?url=/about` | Published page JSON (`litecms.page/1`), references resolved |
| `GET /delivery/{site}/items/{itemId}` | A shared item's JSON (also what `include` blocks point at) |
| `GET /sites/{site}/llms.txt`, `/llms-full.txt` | llms.txt for AI assistants |
| `POST /public/mcp/{site}` | Public read-only MCP |
| `GET /delivery/{site}/manifest` | Routes → content hashes, redirects, dependencies |
| `GET /sites/{site}/{path}` | Built-in renderer HTML, redirects applied |
| `GET /preview/{versionId}?exp&sig` | Signed draft preview (noindex) |

Published store layout (`LiteCMS:PublishRoot`): `{site}/objects/{hash}.json`, `{site}/manifests/{snapshot}.json`, `{site}/live.json`, `{site}/redirects.json`, `{site}/sitemap.xml`, `{site}/search-index.json`, `{site}/html/...`.

## Sign-on

Passwordless, built on the BCL (no identity packages), in `LiteCMS.Identity` (primitives), `LiteCMS.Services/Auth` (use cases) and `LiteCMS.MCP/Auth` (endpoints and pages):

| | |
|---|---|
| Sign-in | Passkey (WebAuthn, user verification required), or email code **plus** authenticator app (RFC 6238: 30 s, 6 digits, SHA-1, ±1 step, replay blocked), or SSO through your IdP (OpenID Connect: Entra ID, Okta, Google). SSO only signs in people an Admin invited. |
| Enrolment | `manage_users invite` emails a 7-day link → passkey or authenticator QR → 10 recovery codes (hashed, single use). Admin `reset_2fa` removes factors, ends sessions, emails the user and a new invite (audited, flagged). |
| OAuth 2.1 | Authorization code + PKCE (S256 only), dynamic client registration, loopback/https redirects only, consent page. Opaque tokens, hashed, checked on every call: access 30 min; refresh rotates, replay ends the sign-in; refresh stops 24 h after login. |
| Step-up | Publish, approve-and-publish, unpublish, rollback, emergency actions and admin writes (sites, users, groups, keys) need a passkey/authenticator check within 15 min. The tool error links to `/step-up`; dry runs don't need it. |
| Revocation | Deactivating a user or resetting their sign-in ends every session and token at once; group/role changes apply on the next call. |
| Keys | Service keys only (CI, Worker, delivery): one site, ≤ 90 days, can't publish or administer. |
| Site policy | `manage_site` settings `{"auth": {"require": "passkey_or_sso"}}`: roles on that site only count for passkey or SSO sign-ins. |
| Hardening | Lockout after 5 failures (15 min), no account enumeration, CSRF tokens, frame-blocking on sign-in pages, 30 req/min rate limit per address, TOTP secrets encrypted with ASP.NET Data Protection. |

SSO provider (`appsettings.json`, register redirect URI `<Issuer>/login/sso/<Key>/callback` at the IdP):

```json
"Auth": { "Sso": [ { "Key": "entra", "Name": "Microsoft", "Issuer": "https://login.microsoftonline.com/<tenant>/v2.0",
                     "ClientId": "...", "ClientSecret": "...", "AllowedDomains": ["example.com"] } ] }
```

## Solution layout

```
src/
  LiteCMS.Core                   entities, ids, paths/URL rules, JSON hashing and diff — depends on nothing
  LiteCMS.Contracts              published JSON types (page, item, manifest) for channels
  LiteCMS.Repository             IStore / IStoreSession (one transaction) and repository interfaces
  LiteCMS.Repository.PostgreSql  ADO.NET over DbDataSource + SQL migrations (no driver dependency)
  LiteCMS.Schema                 schema lint, content + zone validation, reference extraction
  LiteCMS.Workflow               version state machine, separation of duties, review policy and decision rule
  LiteCMS.Identity               roles → permissions, caller context, API key tokens, TOTP, WebAuthn, PKCE, ID-token checks, QR codes
  LiteCMS.Search.Core            chunker (x-search), ISearchIndexer / ISearchService
  LiteCMS.Search.Db              PostgreSQL full-text + trigram search
  LiteCMS.Search.Vector          pgvector store, local ONNX embedder, Microsoft.Extensions.AI adapter
  LiteCMS.Publishing             compiler, reference resolver, page builder, HTML renderer, IPublishTarget
  LiteCMS.Publishing.FileSystem  development publish target (atomic writes)
  LiteCMS.Services               use cases (one class each): Authoring, Review (incl. agent review), Shared, Schemas, Admin, Preview, Runtime
  LiteCMS.AI                     agent review scorer on the Anthropic Messages API (hosts only)
  LiteCMS.MCP                    host: MCP server (official C# SDK), auth, tools by role, preview, dev delivery
  LiteCMS.Worker                 host: outbox → search index, agent review, scheduled publishes
  Shared/HostComposition.cs      the one place implementations are wired (linked into both hosts)
  Shared/ReviewWorker.cs         runs agent review (linked into both hosts)
studio/                          LiteCMS Studio (TypeScript): Node server on the Claude Agent SDK + React web app
scripts/download-model.sh        fetches the local embedding model
tests/
  LiteCMS.Tests                  unit + end-to-end scenarios over in-memory adapters
  LiteCMS.Architecture.Tests     dependency rules from the design
```

```bash
dotnet test        # unit, scenario and architecture tests
```

## Decisions made while building (worth a look)

- **No EF Core.** Repositories are hand-written SQL over `System.Data.Common.DbDataSource`. Libraries stay driver-free (Npgsql is referenced only by the hosts), queries are explicit, and migrations are plain SQL files applied by `Migrator` under an advisory lock.
- **Own OAuth server, not OpenIddict.** NuGet-free and small: opaque tokens in PostgreSQL mean revocation is a row update, and every call already reads the user and groups. The `Authenticator` is the one place a bearer token becomes a caller.
- **SSO counts as step-up** (the IdP runs its own MFA). SSO-only users re-sign-in to step up.
- **Drafts are edited in place until submitted**, then immutable; editing published content starts a new draft. Reference rows are pruned for archived, non-live versions (the `active_reference` rule).
- **Home page** `/` is stored as `/web/index`.
- **Moving live pages** updates the tree and redirects immediately; delivery picks up the new URL on the next `publish` of that page (authors can't publish).
- **Breaking schema changes** need `accept_breaking` on `promote_schema` until `save_migration` lands.

## Not yet built

Edge personalisation (deferred), app and email channels (the registry supports them; v1 ships web only), server-side screenshots returned into MCP chats (Studio captures them in its panel), `save_migration`, `analyse_schema_change` as a separate tool (impact is returned by `save_schema_draft`/`promote_schema`), git commit on promote (`git_ref` column is ready), `upload_media` (media items are registered by URL), `create_locale_version`, `seed_test_content`, `set_policy` (use `manage_site` settings), usage/health, a UI for global schemas (it's MCP-only, like the rest), semantic search in the public MCP (it ranks by keywords over published text), the Astro reference renderer.

## Configuration

`src/LiteCMS.MCP/appsettings.json` (and the Worker's):

| Key | Default |
|---|---|
| `ConnectionStrings:LiteCMS` | `Host=localhost;Database=litecms;Username=litecms;Password=litecms` |
| `LiteCMS:AuthoringBaseUrl` | `http://localhost:5080` (preview links) |
| `LiteCMS:PublishRoot` | `../../published` |
| `LiteCMS:PublicBaseUrl` | canonical/sitemap base |
| `LiteCMS:PreviewSigningKey` | **change in production** |
| `LiteCMS:Auth:Issuer` | `AuthoringBaseUrl`; passkeys are bound to its host (use the real https host in production) |
| `LiteCMS:Auth:ExtraOrigins` | other origins allowed to use passkeys |
| `LiteCMS:DataProtectionKeysPath` | `../../.keys`: shared by MCP host and Worker; keep it (it decrypts TOTP and webhook secrets) |
| `LiteCMS:WidelySharedThreshold` | `100`: shared items used by more pages are published once and included |
| `LiteCMS:Webhooks:AllowLocalHttp` | `false` (development: allow http://localhost webhooks) |
| `LiteCMS:Auth:AllowPersonalApiKeys` | `false` (development only) |
| `LiteCMS:Auth:Sso` | SSO providers (see Sign-on) |
| `LiteCMS:Smtp:Host`, `Port`, `UseTls`, `Username`, `Password`, `From` | unset: emails are written to the log |
| `LiteCMS:MigrateOnStart` | `true` |
| `LiteCMS:TextSearchConfig` | `english` |
| `LiteCMS:Embeddings:ModelPath` | `../../models/bge-small-en-v1.5/model.onnx` (`vocab.txt` alongside) |
| `LiteCMS:Embeddings:ModelId` | `bge-small-en-v1.5` (changing it re-embeds in the background) |
| `LiteCMS:Embeddings:Enabled` | `true` (needs model files + pgvector) |
| `LiteCMS:Review:Enabled` | `true` in appsettings and Docker: agent review for sites whose settings don't say (`set_review_policy` wins) |
| `LiteCMS:Review:AnthropicApiKey` or `LITECMS_REVIEW_API_KEY` | unset: review fails closed (every draft goes to an Approver). An organisation key, not a Studio user's |
| `LiteCMS:Review:Model` or `LITECMS_REVIEW_MODEL` | `claude-sonnet-5-5` |
| `LiteCMS:Review:ModelTimeoutSeconds` | `90` (a slower scorer counts as unavailable) |
| `LiteCMS:Review:RunInMcpHost` | `true` (both the MCP host and the Worker review; a claim stops double work) |
