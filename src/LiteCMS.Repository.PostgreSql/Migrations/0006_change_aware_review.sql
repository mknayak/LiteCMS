-- Change-aware review: per-block hashes, what each review checked and why, versioned rules and standards
-- that go through a propose → dry run → approve → activate workflow, and drift alerts.

ALTER TABLE item_version ADD COLUMN block_hashes jsonb NOT NULL DEFAULT '{}';

ALTER TABLE review_run ADD COLUMN scope jsonb NOT NULL DEFAULT '{}';
ALTER TABLE review_run ADD COLUMN standards jsonb NOT NULL DEFAULT '{}';
ALTER TABLE review_run ADD COLUMN tokens int NOT NULL DEFAULT 0;
CREATE INDEX ix_review_run_item ON review_run (item_id, started_at DESC);

CREATE TABLE review_config (
    id               text PRIMARY KEY,
    site_id          text NOT NULL REFERENCES site(id),
    kind             text NOT NULL CHECK (kind IN ('rules','brand','policy')),
    version          int  NOT NULL,
    status           text NOT NULL CHECK (status IN ('draft','active','retired','rejected')),
    body             jsonb NOT NULL DEFAULT '{}',
    note             text NULL,
    proposed_by      text NOT NULL,
    proposed_at      timestamptz NOT NULL,
    approved_by      text NULL,
    approved_at      timestamptz NULL,
    activated_at     timestamptz NULL,
    retired_at       timestamptz NULL,
    dry_run_id       text NULL,
    rejected_reason  text NULL,
    UNIQUE (site_id, kind, version)
);
-- At most one active version per site and kind.
CREATE UNIQUE INDEX ux_review_config_active ON review_config (site_id, kind) WHERE status = 'active';

CREATE TABLE review_dry_run (
    id          text PRIMARY KEY,
    site_id     text NOT NULL REFERENCES site(id),
    config_id   text NOT NULL REFERENCES review_config(id),
    created_by  text NOT NULL,
    created_at  timestamptz NOT NULL,
    result      jsonb NOT NULL DEFAULT '{}'
);

CREATE TABLE review_alert (
    id            text PRIMARY KEY,
    site_id       text NOT NULL REFERENCES site(id),
    kind          text NOT NULL,
    measure       double precision NOT NULL,
    threshold     double precision NOT NULL,
    detail        text NOT NULL,
    run_ids       jsonb NOT NULL DEFAULT '[]',
    config_id     text NULL,
    created_at    timestamptz NOT NULL,
    dismissed_by  text NULL,
    dismissed_at  timestamptz NULL
);
CREATE INDEX ix_review_alert_open ON review_alert (site_id, created_at DESC) WHERE dismissed_at IS NULL;
