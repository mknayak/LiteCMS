# LiteCMS

A headless .NET CMS with **no authoring UI**. Authors, approvers, developers and admins work through **MCP tools** from the AI client of their choice. Publishing compiles channel-neutral JSON keyed by URL; each channel renders it its own way.

This is **Phase 1 — Core** of the [architecture & MCP toolset design](https://claude.ai/artifact/16WGTpBtVwc5rDAbYw2LMy): sites, schemas, pages and items; versions and approval; Author and Approver tools (plus the Developer and Admin tools needed to run a site); JSON publish with a built-in web renderer.

Phase 1 gate: *first site live, approval → live under 5 s.*

## Quick start

```bash
docker compose up -d                                   # PostgreSQL 16 on localhost:5432
cd src/LiteCMS.MCP
dotnet run -- bootstrap --email you@example.com --name "You" --seed-demo
#  → applies migrations, creates the first Admin, prints an API key (shown once),
#    creates the "demo" site with starter schemas and a published home page
dotnet run                                             # MCP server on http://localhost:5080/mcp
# (second terminal) search indexing + scheduled publishing
cd src/LiteCMS.Worker && dotnet run
```

Open the published site: <http://localhost:5080/sites/demo/>

Connect an MCP client, e.g. Claude Code:

```bash
claude mcp add --transport http litecms http://localhost:5080/mcp \
  --header "Authorization: Bearer lcms_xxxxxxxxxxxx_..."
```

Then ask: *"Create an About page on the demo site with a hero and a short intro, then submit it."* The bootstrap admin is an Author, Developer and Admin on `demo`; `approver@demo.local` is the approver. Issue them a key with `manage_api_keys` (separation of duties: nobody approves their own change).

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
| Security | Bearer API keys (hashed), roles per site via groups, server-side authorisation on every call, role-filtered tool list, append-only audit (no prompts), signed 30-min noindex previews |
| Writes | Every write: `dry_run`, `idempotency_key`, one-line summary + diff |

### MCP tools

- **Shared:** `whoami`, `browse_hierarchy`, `search_content`, `get_item`, `list_schemas`, `get_schema`, `search_components`, `where_used`, `get_preview`, `diff_versions`, `get_activity`
- **Author:** `propose_page`, `create_page`, `propose_content`, `create_item`, `update_draft`, `add_block`, `move_block`, `remove_block`, `promote_block`, `detach_block`, `move_page`, `set_seo`, `check_draft`, `submit_for_approval`, `withdraw_submission`, `request_schema`, `my_work`
- **Approver:** `approval_queue`, `review_submission`, `comment`, `approve`, `reject`, `publish`, `unpublish`, `rollback`, `publish_status`
- **Developer:** `save_schema_draft`, `promote_schema`, `deprecate_schema`, `schema_requests`, `republish_site`
- **Admin:** `manage_site`, `create_section`, `manage_users`, `manage_groups`, `manage_api_keys`, `audit_log`, `emergency_unpublish`, `emergency_rollback`

### Delivery (development)

In production a CDN serves the published store directly. For development the MCP host also serves it:

| Endpoint | Returns |
|---|---|
| `GET /delivery/{site}/page?url=/about` | Published page JSON (`litecms.page/1`), references resolved |
| `GET /delivery/{site}/items/{itemId}` | A shared item's JSON |
| `GET /delivery/{site}/manifest` | Routes → content hashes, redirects, dependencies |
| `GET /sites/{site}/{path}` | Built-in renderer HTML, redirects applied |
| `GET /preview/{versionId}?exp&sig` | Signed draft preview (noindex) |

Published store layout (`LiteCMS:PublishRoot`): `{site}/objects/{hash}.json`, `{site}/manifests/{snapshot}.json`, `{site}/live.json`, `{site}/redirects.json`, `{site}/sitemap.xml`, `{site}/search-index.json`, `{site}/html/...`.

## Solution layout

```
src/
  LiteCMS.Core                   entities, ids, paths/URL rules, JSON hashing and diff — depends on nothing
  LiteCMS.Contracts              published JSON types (page, item, manifest) for channels
  LiteCMS.Repository             IStore / IStoreSession (one transaction) and repository interfaces
  LiteCMS.Repository.PostgreSql  ADO.NET over DbDataSource + SQL migrations (no driver dependency)
  LiteCMS.Schema                 schema lint, content + zone validation, reference extraction
  LiteCMS.Workflow               version state machine, separation of duties
  LiteCMS.Identity               roles → permissions, caller context, API key tokens
  LiteCMS.Search.Core            chunker (x-search), ISearchIndexer / ISearchService
  LiteCMS.Search.Db              PostgreSQL full-text + trigram search
  LiteCMS.Publishing             compiler, reference resolver, page builder, HTML renderer, IPublishTarget
  LiteCMS.Publishing.FileSystem  development publish target (atomic writes)
  LiteCMS.Services               use cases (one class each): Authoring, Review, Shared, Schemas, Admin, Preview, Runtime
  LiteCMS.MCP                    host: MCP server (official C# SDK), auth, tools by role, preview, dev delivery
  LiteCMS.Worker                 host: outbox → search index, scheduled publishes
  Shared/HostComposition.cs      the one place implementations are wired (linked into both hosts)
tests/
  LiteCMS.Tests                  unit + end-to-end scenarios over in-memory adapters
  LiteCMS.Architecture.Tests     dependency rules from the design
```

```bash
dotnet test        # unit, scenario and architecture tests
```

## Decisions made while building (worth a look)

- **No EF Core.** Repositories are hand-written SQL over `System.Data.Common.DbDataSource`. Libraries stay driver-free (Npgsql is referenced only by the hosts), queries are explicit, and migrations are plain SQL files applied by `Migrator` under an advisory lock.
- **Auth is API keys for now.** `lcms_{prefix}_{secret}`, SHA-256 hashed, optional site restriction, revoked on deactivation. OAuth 2.1 + PKCE, passkeys, TOTP and step-up (design §Security) are the next increment; the `Authenticator` is the single seam to replace.
- **Drafts are edited in place until submitted**, then immutable; editing published content starts a new draft. Reference rows are pruned for archived, non-live versions (the `active_reference` rule).
- **Home page** `/` is stored as `/web/index`.
- **Moving live pages** updates the tree and redirects immediately; delivery picks up the new URL on the next `publish` of that page (authors can't publish).
- **Breaking schema changes** need `accept_breaking` on `promote_schema` until `save_migration` lands.

## Not in Phase 1 (by design or deferred)

LiteCMS Studio and per-channel previews/screenshots (Phase 2), embeddings search via `Search.Vector` (Phase 2; `mode` is accepted and falls back to keyword), `save_migration`, `analyse_schema_change` as a separate tool (impact is returned by `save_schema_draft`/`promote_schema`), git commit on promote (`git_ref` column is ready), `upload_media` (media items are registered by URL), `create_locale_version`, `find_similar`, `seed_test_content`, `validate_contract`, `register_channel`, `set_policy` (use `manage_site` settings), webhooks, usage/health, separately published widely-shared items (>100 pages), multi-site global schemas UI, public read-only MCP and `llms.txt` (Phase 3), the Astro reference renderer.

## Configuration

`src/LiteCMS.MCP/appsettings.json` (and the Worker's):

| Key | Default |
|---|---|
| `ConnectionStrings:LiteCMS` | `Host=localhost;Database=litecms;Username=litecms;Password=litecms` |
| `LiteCMS:AuthoringBaseUrl` | `http://localhost:5080` (preview links) |
| `LiteCMS:PublishRoot` | `../../published` |
| `LiteCMS:PublicBaseUrl` | canonical/sitemap base |
| `LiteCMS:PreviewSigningKey` | **change in production** |
| `LiteCMS:MigrateOnStart` | `true` |
| `LiteCMS:TextSearchConfig` | `english` |
