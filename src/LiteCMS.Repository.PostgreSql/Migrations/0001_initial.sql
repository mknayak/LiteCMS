-- LiteCMS authoring store, Phase 1.
-- Relational structure, JSON (jsonb) for field data. Every content table carries site_id.

CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE TABLE site (
    id              text PRIMARY KEY,
    key             text NOT NULL UNIQUE,
    name            text NOT NULL,
    domains         text[] NOT NULL DEFAULT '{}',
    locales         text[] NOT NULL DEFAULT '{en}',
    default_locale  text NOT NULL DEFAULT 'en',
    settings        jsonb NOT NULL DEFAULT '{}',
    created_at      timestamptz NOT NULL
);

CREATE TABLE schema_def (
    id                  text PRIMARY KEY,
    site_id             text NULL REFERENCES site(id),      -- null = global
    key                 text NOT NULL,
    name                text NOT NULL,
    kind                text NOT NULL CHECK (kind IN ('page','content','component','media')),
    status              text NOT NULL CHECK (status IN ('draft','active','deprecated')),
    current_version_id  text NULL,
    created_at          timestamptz NOT NULL
);
CREATE UNIQUE INDEX ux_schema_site_key ON schema_def (COALESCE(site_id, ''), key);

CREATE TABLE schema_version (
    id           text PRIMARY KEY,
    schema_id    text NOT NULL REFERENCES schema_def(id),
    version_no   int  NOT NULL,
    json_schema  jsonb NOT NULL,
    git_ref      text NULL,
    created_by   text NOT NULL,
    created_at   timestamptz NOT NULL,
    promoted_by  text NULL,
    promoted_at  timestamptz NULL,
    UNIQUE (schema_id, version_no)
);

CREATE TABLE item (
    id                 text PRIMARY KEY,
    site_id            text NOT NULL REFERENCES site(id),
    kind               text NOT NULL CHECK (kind IN ('folder','page','content','media')),
    schema_id          text NULL REFERENCES schema_def(id),
    parent_id          text NULL REFERENCES item(id),
    slug               text NOT NULL,
    path               text NOT NULL,
    name               text NOT NULL,
    live_version_id    text NULL,
    latest_version_id  text NULL,
    created_by         text NOT NULL,
    created_at         timestamptz NOT NULL,
    archived_at        timestamptz NULL
);
CREATE UNIQUE INDEX ux_item_site_path ON item (site_id, path);
CREATE INDEX ix_item_parent ON item (parent_id);
CREATE INDEX ix_item_path_prefix ON item (site_id, path text_pattern_ops);

CREATE TABLE item_version (
    id                   text PRIMARY KEY,
    item_id              text NOT NULL REFERENCES item(id),
    site_id              text NOT NULL REFERENCES site(id),
    version_no           int  NOT NULL,
    locale               text NOT NULL,
    schema_version_id    text NULL REFERENCES schema_version(id),
    fields               jsonb NOT NULL,
    meta                 jsonb NOT NULL DEFAULT '{}',
    state                text NOT NULL CHECK (state IN ('draft','pending_approval','approved','published','archived')),
    based_on_version_id  text NULL,
    content_hash         text NOT NULL,
    created_by           text NOT NULL,
    created_at           timestamptz NOT NULL,
    updated_at           timestamptz NOT NULL,
    submitted_by         text NULL,
    submit_note          text NULL,
    publish_at           timestamptz NULL,
    unpublish_at         timestamptz NULL,
    approved_by          text NULL,
    UNIQUE (item_id, locale, version_no)
);
CREATE INDEX ix_version_site_state ON item_version (site_id, state);
CREATE INDEX ix_version_author ON item_version (created_by, state);
CREATE INDEX ix_version_schedule ON item_version (publish_at) WHERE publish_at IS NOT NULL;

CREATE TABLE version_event (
    id             text PRIMARY KEY,
    version_id     text NOT NULL REFERENCES item_version(id),
    from_state     text NULL,
    to_state       text NOT NULL,
    actor_user_id  text NOT NULL,
    agent          text NULL,
    comment        text NULL,
    at             timestamptz NOT NULL
);
CREATE INDEX ix_version_event_version ON version_event (version_id, at);

-- One row per link inside content JSON; powers where-used and incremental rebuilds.
CREATE TABLE reference (
    from_version_id    text NOT NULL REFERENCES item_version(id),
    from_item_id       text NOT NULL REFERENCES item(id),
    json_path          text NOT NULL,
    to_item_id         text NOT NULL REFERENCES item(id),
    pinned_version_id  text NULL,
    ref_kind           text NOT NULL CHECK (ref_kind IN ('block','link','media')),
    PRIMARY KEY (from_version_id, json_path)
);
CREATE INDEX ix_reference_to ON reference (to_item_id);

CREATE TABLE route (
    site_id      text NOT NULL REFERENCES site(id),
    locale       text NOT NULL,
    path         text NOT NULL,
    item_id      text NULL REFERENCES item(id),
    kind         text NOT NULL CHECK (kind IN ('canonical','redirect')),
    redirect_to  text NULL,
    status_code  int  NOT NULL,
    PRIMARY KEY (site_id, locale, path)
);
CREATE INDEX ix_route_item ON route (item_id);

CREATE TABLE comment (
    id           text PRIMARY KEY,
    version_id   text NOT NULL REFERENCES item_version(id),
    field_path   text NULL,
    author_id    text NOT NULL,
    body         text NOT NULL,
    created_at   timestamptz NOT NULL,
    resolved_at  timestamptz NULL
);
CREATE INDEX ix_comment_version ON comment (version_id);

CREATE TABLE schema_request (
    id            text PRIMARY KEY,
    site_id       text NOT NULL REFERENCES site(id),
    requested_by  text NOT NULL,
    summary       text NOT NULL,
    detail        text NULL,
    status        text NOT NULL CHECK (status IN ('open','resolved','declined')),
    resolution    text NULL,
    created_at    timestamptz NOT NULL
);

CREATE TABLE publish_job (
    id              text PRIMARY KEY,
    site_id         text NOT NULL REFERENCES site(id),
    requested_by    text NOT NULL,
    item_ids        text[] NOT NULL DEFAULT '{}',
    full_rebuild    boolean NOT NULL DEFAULT false,
    status          text NOT NULL CHECK (status IN ('queued','running','succeeded','failed')),
    snapshot_id     text NULL,
    error           text NULL,
    pages_written   int NOT NULL DEFAULT 0,
    objects_reused  int NOT NULL DEFAULT 0,
    created_at      timestamptz NOT NULL,
    started_at      timestamptz NULL,
    finished_at     timestamptz NULL
);
CREATE INDEX ix_publish_job_site ON publish_job (site_id, created_at DESC);

CREATE TABLE snapshot (
    id            text PRIMARY KEY,
    site_id       text NOT NULL REFERENCES site(id),
    manifest_key  text NOT NULL,
    is_live       boolean NOT NULL DEFAULT false,
    created_at    timestamptz NOT NULL
);
CREATE UNIQUE INDEX ux_snapshot_live ON snapshot (site_id) WHERE is_live;

-- ---------- Identity ----------
CREATE TABLE app_user (
    id          text PRIMARY KEY,
    email       text NOT NULL,
    name        text NOT NULL,
    active      boolean NOT NULL DEFAULT true,
    created_at  timestamptz NOT NULL
);
CREATE UNIQUE INDEX ux_user_email ON app_user (lower(email));

CREATE TABLE user_group (
    id       text PRIMARY KEY,
    site_id  text NULL REFERENCES site(id),   -- null = global group
    name     text NOT NULL,
    roles    text[] NOT NULL DEFAULT '{}'
);
CREATE UNIQUE INDEX ux_group_site_name ON user_group (COALESCE(site_id, ''), name);

CREATE TABLE group_member (
    group_id  text NOT NULL REFERENCES user_group(id),
    user_id   text NOT NULL REFERENCES app_user(id),
    PRIMARY KEY (group_id, user_id)
);
CREATE INDEX ix_group_member_user ON group_member (user_id);

CREATE TABLE api_key (
    id            text PRIMARY KEY,
    user_id       text NOT NULL REFERENCES app_user(id),
    name          text NOT NULL,
    prefix        text NOT NULL UNIQUE,
    secret_hash   text NOT NULL,
    site_id       text NULL REFERENCES site(id),
    created_at    timestamptz NOT NULL,
    expires_at    timestamptz NULL,
    revoked_at    timestamptz NULL,
    last_used_at  timestamptz NULL
);

-- Append-only: the application role should only be granted INSERT/SELECT on this table.
CREATE TABLE audit_log (
    id          bigserial PRIMARY KEY,
    at          timestamptz NOT NULL,
    user_id     text NOT NULL,
    agent       text NULL,
    action      text NOT NULL,
    site_id     text NULL,
    item_id     text NULL,
    version_id  text NULL,
    outcome     text NOT NULL,
    summary     text NULL,
    diff        jsonb NULL,
    flagged     boolean NOT NULL DEFAULT false
);
CREATE INDEX ix_audit_user ON audit_log (user_id, at DESC);
CREATE INDEX ix_audit_site ON audit_log (site_id, at DESC);
CREATE INDEX ix_audit_item ON audit_log (item_id, at DESC);

CREATE TABLE outbox (
    id            bigserial PRIMARY KEY,
    kind          text NOT NULL,
    payload       jsonb NOT NULL,
    created_at    timestamptz NOT NULL,
    processed_at  timestamptz NULL
);
CREATE INDEX ix_outbox_pending ON outbox (id) WHERE processed_at IS NULL;

CREATE TABLE idempotency (
    user_id     text NOT NULL,
    key         text NOT NULL,
    action      text NOT NULL,
    response    jsonb NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (user_id, key)
);

-- ---------- Authoring search (Search.Db) ----------
-- One row per indexed chunk (block or field group) of a version.
CREATE TABLE search_document (
    id            bigserial PRIMARY KEY,
    site_id       text NOT NULL,
    item_id       text NOT NULL,
    version_id    text NOT NULL,
    item_kind     text NOT NULL,
    schema_key    text NULL,
    state         text NOT NULL,
    created_by    text NOT NULL,
    is_live       boolean NOT NULL DEFAULT false,
    is_latest     boolean NOT NULL DEFAULT true,
    path          text NOT NULL,
    json_path     text NOT NULL,
    title         text NOT NULL,
    body          text NOT NULL,
    keywords      text NOT NULL DEFAULT '',
    facets        jsonb NOT NULL DEFAULT '{}',
    tsv           tsvector NOT NULL,
    updated_at    timestamptz NOT NULL
);
CREATE INDEX ix_search_tsv ON search_document USING gin (tsv);
CREATE INDEX ix_search_title_trgm ON search_document USING gin (title gin_trgm_ops);
CREATE INDEX ix_search_keywords_trgm ON search_document USING gin (keywords gin_trgm_ops);
CREATE INDEX ix_search_scope ON search_document (site_id, state);
CREATE INDEX ix_search_version ON search_document (version_id);
CREATE INDEX ix_search_item ON search_document (item_id);
