-- Mailien Cloud Phase 4 Schema: Server Automations, Scheduled Jobs, Remote MCP Tokens & Zero-Content Audit Log
-- PostgreSQL 14+, idempotent on startup.

-- 1. Server-Side Automation Specs (1 row per user; validated by WorkspaceSpecValidator + Roslyn sandbox on write)
CREATE TABLE IF NOT EXISTS server_automations (
    user_id    UUID PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
    spec_yaml  TEXT NOT NULL,
    enabled    BOOLEAN NOT NULL DEFAULT true,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- 2. Scheduled Jobs (scheduled_send | snooze | cron_digest)
CREATE TABLE IF NOT EXISTS scheduled_jobs (
    id           UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id      UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    kind         TEXT NOT NULL CHECK (kind IN ('scheduled_send', 'snooze', 'cron_digest')),
    status       TEXT NOT NULL DEFAULT 'pending',
    run_at       TIMESTAMPTZ NOT NULL,
    payload_json JSONB NOT NULL DEFAULT '{}'::jsonb,
    last_error   TEXT,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at   TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS idx_scheduled_jobs_status_run_at ON scheduled_jobs (status, run_at ASC);
CREATE INDEX IF NOT EXISTS idx_scheduled_jobs_user_status ON scheduled_jobs (user_id, status, run_at ASC);

-- 3. Scoped Remote MCP Tokens (SHA-256 hash stored only; plaintext returned once on creation)
CREATE TABLE IF NOT EXISTS mcp_tokens (
    id                     UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id                UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    name                   TEXT NOT NULL,
    token_hash             BYTEA NOT NULL UNIQUE,
    scopes                 TEXT[] NOT NULL DEFAULT '{}',
    allow_send             BOOLEAN NOT NULL DEFAULT false,
    allow_permanent_delete BOOLEAN NOT NULL DEFAULT false,
    expires_at             TIMESTAMPTZ,
    revoked_at             TIMESTAMPTZ,
    created_at             TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS idx_mcp_tokens_user ON mcp_tokens (user_id, created_at DESC);

-- 4. Metadata-Only MCP Audit Log (ZERO email bodies, subjects, or tool arguments)
CREATE TABLE IF NOT EXISTS mcp_audit_log (
    id          BIGSERIAL PRIMARY KEY,
    user_id     UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    token_id    UUID REFERENCES mcp_tokens(id) ON DELETE SET NULL,
    tool_name   TEXT NOT NULL,
    ok          BOOLEAN NOT NULL,
    executed_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS idx_mcp_audit_log_user_exec ON mcp_audit_log (user_id, executed_at DESC);
