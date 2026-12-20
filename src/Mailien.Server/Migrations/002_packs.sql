CREATE TABLE IF NOT EXISTS packs (
    id                UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    slug              TEXT NOT NULL UNIQUE,
    owner_user_id     UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    name              TEXT NOT NULL,
    description       TEXT NOT NULL DEFAULT '',
    version           TEXT NOT NULL DEFAULT '1.0.0',
    visibility        TEXT NOT NULL DEFAULT 'public',
    tags              TEXT[] NOT NULL DEFAULT '{}',
    spec_yaml         TEXT NOT NULL,
    capabilities_json JSONB NOT NULL,
    sha256            TEXT NOT NULL,
    downloads         INTEGER NOT NULL DEFAULT 0,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at        TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS idx_packs_visibility_updated ON packs (visibility, updated_at DESC);
CREATE INDEX IF NOT EXISTS idx_packs_owner ON packs (owner_user_id);
