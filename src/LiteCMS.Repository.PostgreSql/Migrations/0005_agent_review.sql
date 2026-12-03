-- Agent review: AI agents score drafts on intent, brand, policy and UI; passing drafts auto-approve,
-- failures come back as returned, and content on the manual-approval list goes to an Approver.

ALTER TABLE item_version DROP CONSTRAINT IF EXISTS item_version_state_check;
ALTER TABLE item_version ADD CONSTRAINT item_version_state_check
    CHECK (state IN ('draft','pending_approval','approved','published','archived','in_review','returned'));

-- The author's brief, versioned with the content. Intent is scored against it.
ALTER TABLE item_version ADD COLUMN brief jsonb NOT NULL DEFAULT '{}';

CREATE TABLE review_run (
    id                  text PRIMARY KEY,
    version_id          text NOT NULL REFERENCES item_version(id),
    item_id             text NOT NULL REFERENCES item(id),
    site_id             text NOT NULL REFERENCES site(id),
    version_no          int  NOT NULL,
    review_hash         text NOT NULL,
    status              text NOT NULL CHECK (status IN ('running','completed','failed')),
    outcome             text NOT NULL CHECK (outcome IN ('pending','auto_approved','awaiting_approval','returned','superseded')),
    reason              text NULL,
    dimensions          jsonb NOT NULL DEFAULT '[]',
    model               text NULL,
    started_at          timestamptz NOT NULL,
    finished_at         timestamptz NULL,
    spot_check          boolean NOT NULL DEFAULT false,
    spot_check_verdict  text NULL CHECK (spot_check_verdict IN ('agree','disagree')),
    spot_check_by       text NULL,
    spot_check_note     text NULL,
    spot_check_at       timestamptz NULL
);
CREATE INDEX ix_review_run_version ON review_run (version_id, started_at DESC);
CREATE INDEX ix_review_run_site ON review_run (site_id, started_at DESC);
CREATE INDEX ix_review_run_spot ON review_run (site_id) WHERE spot_check AND spot_check_verdict IS NULL;
-- One running review per version and content: a second worker can't claim the same work.
CREATE UNIQUE INDEX ux_review_run_running ON review_run (version_id, review_hash) WHERE status = 'running';
