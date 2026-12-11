-- Local (username/password) authentication: password, session security stamp, optional TOTP, lockout counters,
-- plus single-use activation/reset tokens and TOTP recovery codes.

ALTER TABLE operator_user ADD COLUMN password_hash text NULL;
ALTER TABLE operator_user ADD COLUMN password_changed_at timestamptz NULL;
ALTER TABLE operator_user ADD COLUMN security_stamp text NOT NULL DEFAULT replace(gen_random_uuid()::text, '-', '');
ALTER TABLE operator_user ADD COLUMN totp_secret_protected text NULL;
ALTER TABLE operator_user ADD COLUMN totp_enabled_at timestamptz NULL;
ALTER TABLE operator_user ADD COLUMN totp_last_step bigint NULL;
ALTER TABLE operator_user ADD COLUMN failed_login_count integer NOT NULL DEFAULT 0;
ALTER TABLE operator_user ADD COLUMN lockout_until timestamptz NULL;

CREATE TABLE operator_user_token (
    id          uuid PRIMARY KEY,
    user_id     uuid NOT NULL REFERENCES operator_user (id) ON DELETE CASCADE,
    purpose     text NOT NULL CHECK (purpose IN ('activation', 'password_reset')),
    token_hash  text NOT NULL,
    expires_at  timestamptz NOT NULL,
    used_at     timestamptz NULL,
    created_at  timestamptz NOT NULL,
    created_by  text NOT NULL
);

CREATE UNIQUE INDEX operator_user_token_hash_unique ON operator_user_token (token_hash);
CREATE INDEX operator_user_token_user ON operator_user_token (user_id, purpose);

CREATE TABLE operator_user_recovery_code (
    id          uuid PRIMARY KEY,
    user_id     uuid NOT NULL REFERENCES operator_user (id) ON DELETE CASCADE,
    code_hash   text NOT NULL,
    used_at     timestamptz NULL
);

CREATE INDEX operator_user_recovery_code_user ON operator_user_recovery_code (user_id);
