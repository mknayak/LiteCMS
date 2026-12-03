-- Phase 3: webhooks (signed, retried, delivered by the Worker).

CREATE TABLE webhook (
    id               text PRIMARY KEY,
    site_id          text NOT NULL REFERENCES site(id),
    url              text NOT NULL,
    events           text[] NOT NULL,
    secret_protected text NOT NULL,
    active           boolean NOT NULL DEFAULT true,
    created_by       text NOT NULL,
    created_at       timestamptz NOT NULL,
    failure_streak   integer NOT NULL DEFAULT 0
);
CREATE INDEX ix_webhook_site ON webhook (site_id);

CREATE TABLE webhook_delivery (
    id               text PRIMARY KEY,
    webhook_id       text NOT NULL REFERENCES webhook(id) ON DELETE CASCADE,
    event            text NOT NULL,
    payload          jsonb NOT NULL,
    status           text NOT NULL CHECK (status IN ('pending','succeeded','failed','dead')),
    attempts         integer NOT NULL DEFAULT 0,
    next_attempt_at  timestamptz NOT NULL,
    last_status_code integer NULL,
    last_error       text NULL,
    created_at       timestamptz NOT NULL,
    delivered_at     timestamptz NULL
);
CREATE INDEX ix_webhook_delivery_due ON webhook_delivery (next_attempt_at) WHERE status = 'pending';
CREATE INDEX ix_webhook_delivery_hook ON webhook_delivery (webhook_id, created_at DESC);
