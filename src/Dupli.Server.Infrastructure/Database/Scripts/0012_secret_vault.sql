-- Secret vault: S3 access keys and PostgreSQL passwords become first-class, reusable rows instead of
-- columns on the agent (s3_*) / per-agent escrow rows (agent_secret). An agent references one S3 secret,
-- a pg_connection one optional PostgreSQL secret; several agents/connections can share the same secret.
-- The repository password stays per agent (agent.repository_password_protected): it is the key of that
-- agent's own repository, not a credential to share.
--
-- value_protected keeps the exact Data Protection payload (same SecretProtector purpose as before), so every
-- existing ciphertext is copied as-is: nothing is decrypted or re-encrypted by this script.

CREATE TABLE secret (
    id               uuid PRIMARY KEY,
    name             text NOT NULL UNIQUE,
    type             text NOT NULL CHECK (type IN ('S3', 'Postgres')),
    -- The S3 access key id is not secret and is shown to operators; NULL for postgres secrets.
    access_key_id    text NULL,
    value_protected  text NOT NULL,
    created_at       timestamptz NOT NULL,
    created_by       text NOT NULL,
    updated_at       timestamptz NOT NULL,
    updated_by       text NOT NULL,
    CONSTRAINT secret_access_key_only_s3 CHECK ((type = 'S3') = (access_key_id IS NOT NULL))
);

-- The new ids are generated on the legacy rows themselves, so the data below can be copied and re-linked
-- without any other join key. The defaults are dropped again once the data has moved.
ALTER TABLE agent ADD COLUMN s3_secret_id uuid NOT NULL DEFAULT gen_random_uuid();
ALTER TABLE agent_secret ADD COLUMN secret_id uuid NOT NULL DEFAULT gen_random_uuid();
ALTER TABLE pg_connection ADD COLUMN password_secret_id uuid NULL;

-- One S3 secret per agent. The ciphertext differs even for equal plaintext, so equal keys cannot be detected
-- here: operators consolidate them by hand afterwards.
INSERT INTO secret (id, name, type, access_key_id, value_protected, created_at, created_by, updated_at, updated_by)
SELECT a.s3_secret_id, a.name || ' S3', 'S3', a.s3_access_key_id, a.s3_secret_key_protected,
       now(), 'migration', COALESCE(a.s3_credentials_updated_at, now()), COALESCE(a.s3_credentials_updated_by, 'migration')
FROM agent a;

-- One postgres secret per escrowed password still referenced by a connection (an orphaned agent_secret, left
-- behind by a deleted connection, is dropped). A password shared by several connections of the agent stays a
-- single secret, named after the first of them.
INSERT INTO secret (id, name, type, access_key_id, value_protected, created_at, created_by, updated_at, updated_by)
SELECT s.secret_id, a.name || ' / ' || c.first_name, 'Postgres', NULL, s.value_protected,
       now(), 'migration', s.updated_at, 'migration'
FROM agent_secret s
JOIN agent a ON a.id = s.agent_id
JOIN LATERAL (
    SELECT min(pc.name) AS first_name
    FROM pg_connection pc
    WHERE pc.agent_id = s.agent_id AND pc.password_secret = s.name
) c ON c.first_name IS NOT NULL;

UPDATE pg_connection pc
SET password_secret_id = s.secret_id
FROM agent_secret s
WHERE s.agent_id = pc.agent_id AND s.name = pc.password_secret;

ALTER TABLE agent ALTER COLUMN s3_secret_id DROP DEFAULT;
ALTER TABLE agent ADD CONSTRAINT agent_s3_secret_fk FOREIGN KEY (s3_secret_id) REFERENCES secret (id) ON DELETE RESTRICT;
ALTER TABLE pg_connection ADD CONSTRAINT pg_connection_password_secret_fk
    FOREIGN KEY (password_secret_id) REFERENCES secret (id) ON DELETE RESTRICT;

-- The "desired state via heartbeat" credential rotation (0007) is gone: the agent fetches the live secret
-- with every job. Rotation now happens on the secret itself.
ALTER TABLE agent
    DROP COLUMN s3_access_key_id,
    DROP COLUMN s3_secret_key_protected,
    DROP COLUMN s3_credentials_version,
    DROP COLUMN s3_credentials_applied_version,
    DROP COLUMN s3_credentials_updated_at,
    DROP COLUMN s3_credentials_updated_by;

ALTER TABLE pg_connection DROP COLUMN password_secret;
DROP TABLE agent_secret;
