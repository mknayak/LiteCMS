-- LiteCMS Phase 2: hybrid search (pgvector), stored check runs, channels, prompt templates.

-- ---------- Embeddings (optional: skipped when the pgvector extension is not installed) ----------
-- Use the pgvector/pgvector:pg16 image (see docker-compose.yml). Without it, search stays keyword-only.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_available_extensions WHERE name = 'vector') THEN
        CREATE EXTENSION IF NOT EXISTS vector;
        ALTER TABLE search_document ADD COLUMN IF NOT EXISTS embedding vector(384);
        ALTER TABLE search_document ADD COLUMN IF NOT EXISTS embedding_model text;
        CREATE INDEX IF NOT EXISTS ix_search_embedding ON search_document USING hnsw (embedding vector_cosine_ops);
        CREATE INDEX IF NOT EXISTS ix_search_needs_embedding ON search_document (id) WHERE embedding IS NULL;
    ELSE
        RAISE NOTICE 'pgvector not available: semantic search disabled (keyword search still works).';
    END IF;
END
$$;

-- ---------- Checks recorded on every submission and approval ----------
CREATE TABLE check_run (
    id          text PRIMARY KEY,
    version_id  text NOT NULL REFERENCES item_version(id),
    trigger     text NOT NULL,
    errors      int  NOT NULL,
    warnings    int  NOT NULL,
    findings    jsonb NOT NULL,
    at          timestamptz NOT NULL
);
CREATE INDEX ix_check_run_version ON check_run (version_id, at DESC);

-- ---------- Channels ----------
CREATE TABLE channel (
    id                   text PRIMARY KEY,
    site_id              text NOT NULL REFERENCES site(id),
    key                  text NOT NULL,
    name                 text NOT NULL,
    preview_url_pattern  text NULL,
    built_in             boolean NOT NULL DEFAULT false,
    created_at           timestamptz NOT NULL,
    UNIQUE (site_id, key)
);

CREATE TABLE channel_component (
    channel_id     text NOT NULL REFERENCES channel(id),
    component_key  text NOT NULL,
    renderer_ref   text NULL,
    fallback       text NOT NULL,
    PRIMARY KEY (channel_id, component_key)
);

-- Every existing site gets the built-in web channel.
INSERT INTO channel (id, site_id, key, name, built_in, created_at)
SELECT 'chn_web_' || s.id, s.id, 'web', 'Website (built-in renderer)', true, now()
FROM site s
ON CONFLICT DO NOTHING;

-- ---------- Prompt templates (configuration; usage is a counter only) ----------
CREATE TABLE prompt_template (
    id           text PRIMARY KEY,
    site_id      text NULL REFERENCES site(id),   -- null = built-in
    key          text NOT NULL,
    title        text NOT NULL,
    body         text NOT NULL,
    roles        text[] NOT NULL DEFAULT '{}',
    starter      boolean NOT NULL DEFAULT false,
    sort         int NOT NULL DEFAULT 100,
    active       boolean NOT NULL DEFAULT true,
    usage_count  bigint NOT NULL DEFAULT 0
);
CREATE UNIQUE INDEX ux_prompt_site_key ON prompt_template (COALESCE(site_id, ''), key);

-- Built-in templates are inserted by the application at start-up (Services.PromptCatalog.EnsureBuiltInsAsync).
