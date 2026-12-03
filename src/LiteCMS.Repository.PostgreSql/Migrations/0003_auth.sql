-- LiteCMS sign-in: passwordless (passkeys, email code + TOTP, SSO), OAuth 2.1 for MCP clients and Studio.
-- Every secret (codes, tokens, session cookies, recovery codes) is stored hashed; TOTP secrets are encrypted.

ALTER TABLE app_user
    ADD COLUMN IF NOT EXISTS email_verified_at timestamptz NULL,
    ADD COLUMN IF NOT EXISTS failed_attempts int NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS locked_until timestamptz NULL;

ALTER TABLE api_key ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'personal' CHECK (kind IN ('personal','service'));

CREATE TABLE user_passkey (
    id               text PRIMARY KEY,
    user_id          text NOT NULL REFERENCES app_user(id),
    credential_id    text NOT NULL UNIQUE,
    public_key       bytea NOT NULL,
    sign_count       bigint NOT NULL DEFAULT 0,
    aaguid           uuid NOT NULL,
    name             text NOT NULL,
    backup_eligible  boolean NOT NULL DEFAULT false,
    created_at       timestamptz NOT NULL,
    last_used_at     timestamptz NULL
);
CREATE INDEX ix_passkey_user ON user_passkey (user_id);

CREATE TABLE user_totp (
    user_id           text PRIMARY KEY REFERENCES app_user(id),
    secret_protected  text NOT NULL,
    last_step         bigint NULL,
    confirmed_at      timestamptz NULL,
    created_at        timestamptz NOT NULL
);

CREATE TABLE recovery_code (
    id         text PRIMARY KEY,
    user_id    text NOT NULL REFERENCES app_user(id),
    code_hash  text NOT NULL,
    used_at    timestamptz NULL
);
CREATE INDEX ix_recovery_user ON recovery_code (user_id);

CREATE TABLE login_challenge (
    id           text PRIMARY KEY,
    kind         text NOT NULL CHECK (kind IN ('email_code','second_factor','web_authn_register','web_authn_login','invite','oidc')),
    user_id      text NULL,
    email        text NULL,
    secret_hash  text NULL,
    data         jsonb NOT NULL DEFAULT '{}',
    attempts     int NOT NULL DEFAULT 0,
    created_at   timestamptz NOT NULL,
    expires_at   timestamptz NOT NULL,
    consumed_at  timestamptz NULL
);
CREATE INDEX ix_challenge_secret ON login_challenge (kind, secret_hash) WHERE secret_hash IS NOT NULL;
CREATE INDEX ix_challenge_expiry ON login_challenge (expires_at);

CREATE TABLE auth_session (
    id           text PRIMARY KEY,
    user_id      text NOT NULL REFERENCES app_user(id),
    secret_hash  text NOT NULL UNIQUE,
    method       text NOT NULL,
    created_at   timestamptz NOT NULL,
    expires_at   timestamptz NOT NULL,
    step_up_at   timestamptz NULL,
    revoked_at   timestamptz NULL,
    user_agent   text NULL
);
CREATE INDEX ix_session_user ON auth_session (user_id);

CREATE TABLE oauth_client (
    id             text PRIMARY KEY,
    name           text NOT NULL,
    redirect_uris  text[] NOT NULL,
    secret_hash    text NULL,
    created_at     timestamptz NOT NULL,
    last_used_at   timestamptz NULL
);

CREATE TABLE oauth_code (
    code_hash       text PRIMARY KEY,
    client_id       text NOT NULL REFERENCES oauth_client(id),
    user_id         text NOT NULL REFERENCES app_user(id),
    session_id      text NOT NULL REFERENCES auth_session(id),
    redirect_uri    text NOT NULL,
    code_challenge  text NOT NULL,
    scope           text NOT NULL,
    resource        text NULL,
    expires_at      timestamptz NOT NULL,
    used_at         timestamptz NULL
);

CREATE TABLE oauth_token (
    id           text PRIMARY KEY,
    kind         text NOT NULL CHECK (kind IN ('access','refresh')),
    token_hash   text NOT NULL UNIQUE,
    client_id    text NOT NULL REFERENCES oauth_client(id),
    user_id      text NOT NULL REFERENCES app_user(id),
    session_id   text NOT NULL REFERENCES auth_session(id),
    scope        text NOT NULL,
    created_at   timestamptz NOT NULL,
    expires_at   timestamptz NOT NULL,
    revoked_at   timestamptz NULL,
    replaced_by  text NULL
);
CREATE INDEX ix_token_session ON oauth_token (session_id);
CREATE INDEX ix_token_expiry ON oauth_token (expires_at);

CREATE TABLE external_login (
    provider    text NOT NULL,
    subject     text NOT NULL,
    user_id     text NOT NULL REFERENCES app_user(id),
    email       text NULL,
    created_at  timestamptz NOT NULL,
    PRIMARY KEY (provider, subject)
);
CREATE INDEX ix_external_user ON external_login (user_id);
