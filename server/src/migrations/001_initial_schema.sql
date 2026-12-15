-- APZZ ULTIMATE Central Licensing PostgreSQL Schema (Migration 001)

CREATE TABLE IF NOT EXISTS admins (
  id BIGSERIAL PRIMARY KEY,
  admin_id TEXT NOT NULL UNIQUE,
  title TEXT NOT NULL,
  password_hash TEXT NOT NULL,
  password_salt TEXT NOT NULL,
  role TEXT NOT NULL CHECK (role IN ('Administrator', 'Operator')),
  permissions INTEGER NOT NULL DEFAULT 0,
  is_primary_admin BOOLEAN NOT NULL DEFAULT FALSE,
  must_change_password BOOLEAN NOT NULL DEFAULT FALSE,
  is_active BOOLEAN NOT NULL DEFAULT TRUE,
  failed_login_count INTEGER NOT NULL DEFAULT 0,
  locked_until TIMESTAMPTZ NULL,
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  last_login_at TIMESTAMPTZ NULL,
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_admins_admin_id_lower ON admins (LOWER(admin_id));

CREATE TABLE IF NOT EXISTS admin_sessions (
  id BIGSERIAL PRIMARY KEY,
  session_token_hash TEXT NOT NULL UNIQUE,
  admin_pk BIGINT NOT NULL REFERENCES admins(id) ON DELETE CASCADE,
  admin_id TEXT NOT NULL,
  issued_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  expires_at TIMESTAMPTZ NOT NULL,
  revoked_at TIMESTAMPTZ NULL,
  last_used_at TIMESTAMPTZ NULL,
  ip_address TEXT NOT NULL DEFAULT '',
  user_agent TEXT NOT NULL DEFAULT ''
);

CREATE INDEX IF NOT EXISTS idx_admin_sessions_admin_pk ON admin_sessions (admin_pk);
CREATE INDEX IF NOT EXISTS idx_admin_sessions_expires_at ON admin_sessions (expires_at);

CREATE TABLE IF NOT EXISTS licenses (
  id BIGSERIAL PRIMARY KEY,
  license_id TEXT NOT NULL UNIQUE,
  license_key_hash TEXT NOT NULL UNIQUE,
  license_key_encrypted TEXT NOT NULL,
  license_key_hint TEXT NOT NULL DEFAULT '',
  subscription_type TEXT NOT NULL,
  license_status TEXT NOT NULL CHECK (license_status IN ('UNUSED', 'ACTIVATED', 'EXPIRED', 'REVOKED')),
  duration_days INTEGER NULL,
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  activated_at TIMESTAMPTZ NULL,
  expires_at TIMESTAMPTZ NULL,
  revoked_at TIMESTAMPTZ NULL,
  revoked_by_admin TEXT NULL REFERENCES admins(admin_id) ON DELETE SET NULL,
  revocation_reason TEXT NOT NULL DEFAULT '',
  created_by_admin TEXT NOT NULL REFERENCES admins(admin_id) ON DELETE RESTRICT,
  bound_device_fingerprint_hash TEXT NULL,
  machine_name TEXT NOT NULL DEFAULT '',
  customer_identifier TEXT NOT NULL DEFAULT 'Pending Activation',
  last_validated_at TIMESTAMPTZ NULL,
  signed_document_json TEXT NOT NULL DEFAULT '',
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_licenses_status ON licenses (license_status);
CREATE INDEX IF NOT EXISTS idx_licenses_created_at_desc ON licenses (created_at DESC);
CREATE INDEX IF NOT EXISTS idx_licenses_bound_fp_hash ON licenses (bound_device_fingerprint_hash);
CREATE INDEX IF NOT EXISTS idx_licenses_created_by ON licenses (created_by_admin);

CREATE TABLE IF NOT EXISTS device_activations (
  id BIGSERIAL PRIMARY KEY,
  license_id BIGINT NOT NULL REFERENCES licenses(id) ON DELETE CASCADE,
  device_fingerprint_hash TEXT NOT NULL,
  machine_name TEXT NOT NULL DEFAULT '',
  activation_status TEXT NOT NULL CHECK (activation_status IN ('ACTIVATED', 'REJECTED', 'RESET', 'REVOKED')),
  activated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  last_validated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  UNIQUE (license_id, device_fingerprint_hash)
);

CREATE INDEX IF NOT EXISTS idx_device_activations_license ON device_activations (license_id);
CREATE INDEX IF NOT EXISTS idx_device_activations_fp_hash ON device_activations (device_fingerprint_hash);

CREATE TABLE IF NOT EXISTS activation_history (
  id BIGSERIAL PRIMARY KEY,
  license_id BIGINT NULL REFERENCES licenses(id) ON DELETE SET NULL,
  license_public_id TEXT NOT NULL DEFAULT '',
  license_key_hash TEXT NOT NULL DEFAULT '',
  event_type TEXT NOT NULL,
  device_fingerprint_hash TEXT NOT NULL DEFAULT '',
  machine_name TEXT NOT NULL DEFAULT '',
  diagnostic_code TEXT NOT NULL DEFAULT '',
  actor TEXT NOT NULL DEFAULT 'System',
  details TEXT NOT NULL DEFAULT '',
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_activation_history_license_time ON activation_history (license_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_activation_history_created_desc ON activation_history (created_at DESC);

CREATE TABLE IF NOT EXISTS license_audit_logs (
  id BIGSERIAL PRIMARY KEY,
  license_id BIGINT NULL REFERENCES licenses(id) ON DELETE SET NULL,
  admin_id TEXT NULL REFERENCES admins(admin_id) ON DELETE SET NULL,
  category TEXT NOT NULL DEFAULT 'Licensing',
  action TEXT NOT NULL,
  severity TEXT NOT NULL DEFAULT 'Info',
  details TEXT NOT NULL DEFAULT '',
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_license_audit_logs_created_desc ON license_audit_logs (created_at DESC);
CREATE INDEX IF NOT EXISTS idx_license_audit_logs_admin ON license_audit_logs (admin_id, created_at DESC);

CREATE TABLE IF NOT EXISTS authority_keys (
  id TEXT PRIMARY KEY,
  public_key_pem TEXT NOT NULL,
  private_key_pem TEXT NOT NULL,
  thumbprint TEXT NOT NULL,
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
