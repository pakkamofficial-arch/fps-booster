const crypto = require('node:crypto');
const { hashPassword, verifyPassword, sha256Hex } = require('./crypto');

const AdminPermission = {
  None: 0,
  ViewLicenses: 1 << 0,
  IssueLicense: 1 << 1,
  SuspendOrRevokeLicense: 1 << 2,
  ExportImportLicense: 1 << 3,
  ViewAuditLogs: 1 << 4,
  ManageAdmins: 1 << 5,
  ControlledRecovery: 1 << 6,
  ManageExpiry: 1 << 7,
  All: (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5) | (1 << 6) | (1 << 7)
};

const DEFAULT_FIVE_ADMINS = [
  {
    adminId: 'APZZ-ADMIN-01',
    title: 'Primary Administrator',
    role: 'Administrator',
    permissions: AdminPermission.All,
    isPrimaryAdmin: true,
    defaultSecret: process.env.APZZ_ADMIN_01_INITIAL_PASSWORD || 'Apzz@101'
  },
  {
    adminId: 'APZZ-ADMIN-02',
    title: 'License Operations Administrator',
    role: 'Administrator',
    permissions:
      AdminPermission.ViewLicenses |
      AdminPermission.IssueLicense |
      AdminPermission.SuspendOrRevokeLicense |
      AdminPermission.ExportImportLicense |
      AdminPermission.ViewAuditLogs |
      AdminPermission.ControlledRecovery |
      AdminPermission.ManageExpiry,
    isPrimaryAdmin: false,
    defaultSecret: process.env.APZZ_ADMIN_02_INITIAL_PASSWORD || 'Apzz@102'
  },
  {
    adminId: 'APZZ-ADMIN-03',
    title: 'Customer Activation Administrator',
    role: 'Administrator',
    permissions:
      AdminPermission.ViewLicenses |
      AdminPermission.IssueLicense |
      AdminPermission.SuspendOrRevokeLicense |
      AdminPermission.ExportImportLicense |
      AdminPermission.ViewAuditLogs |
      AdminPermission.ControlledRecovery |
      AdminPermission.ManageExpiry,
    isPrimaryAdmin: false,
    defaultSecret: process.env.APZZ_ADMIN_03_INITIAL_PASSWORD || 'Apzz@103'
  },
  {
    adminId: 'APZZ-ADMIN-04',
    title: 'Revocation & Support Administrator',
    role: 'Administrator',
    permissions:
      AdminPermission.ViewLicenses |
      AdminPermission.IssueLicense |
      AdminPermission.SuspendOrRevokeLicense |
      AdminPermission.ExportImportLicense |
      AdminPermission.ViewAuditLogs |
      AdminPermission.ControlledRecovery |
      AdminPermission.ManageExpiry,
    isPrimaryAdmin: false,
    defaultSecret: process.env.APZZ_ADMIN_04_INITIAL_PASSWORD || 'Apzz@104'
  },
  {
    adminId: 'APZZ-ADMIN-05',
    title: 'Device Audit & License Administrator',
    role: 'Administrator',
    permissions:
      AdminPermission.ViewLicenses |
      AdminPermission.IssueLicense |
      AdminPermission.SuspendOrRevokeLicense |
      AdminPermission.ExportImportLicense |
      AdminPermission.ViewAuditLogs |
      AdminPermission.ManageExpiry,
    isPrimaryAdmin: false,
    defaultSecret: process.env.APZZ_ADMIN_05_INITIAL_PASSWORD || 'Apzz@105'
  }
];

const MAX_FAILED_LOGIN_ATTEMPTS = 5;
const LOCKOUT_MINUTES = 15;
const DEFAULT_SESSION_HOURS = 24 * 7;

function validatePasswordComplexity(password) {
  if (!password || String(password).length < 8) {
    return { ok: false, message: 'Password must be at least 8 characters long.' };
  }
  const s = String(password);
  if (/[\x00-\x1f\x7f]/.test(s)) {
    return { ok: false, message: 'Password cannot contain control characters.' };
  }
  const missing = [];
  if (!/[A-Z]/.test(s)) missing.push('an uppercase letter');
  if (!/[a-z]/.test(s)) missing.push('a lowercase letter');
  if (!/[0-9]/.test(s)) missing.push('a number');
  if (!/[^A-Za-z0-9\s]/.test(s)) missing.push('a special character');
  if (missing.length > 0) {
    return { ok: false, message: `Password must include ${missing.join(', ')}.` };
  }
  return { ok: true, message: '' };
}

function validateUsername(username) {
  const trimmed = String(username ?? '').trim();
  if (trimmed.length < 3 || trimmed.length > 32) {
    return { ok: false, message: 'Username must be between 3 and 32 characters.' };
  }
  if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(trimmed)) {
    return { ok: false, message: 'Username may contain only letters, numbers, ".", "_", or "-".' };
  }
  return { ok: true, message: '' };
}

function mapAdminRow(row) {
  if (!row) return null;
  return {
    id: Number(row.id),
    adminId: row.admin_id,
    username: row.admin_id,
    title: row.title,
    role: row.role,
    permissions: Number(row.permissions),
    isPrimaryAdmin: Boolean(row.is_primary_admin),
    mustChangePassword: Boolean(row.must_change_password),
    isActive: Boolean(row.is_active),
    failedLoginCount: Number(row.failed_login_count || 0),
    lockedUntilUtc: row.locked_until ? new Date(row.locked_until).toISOString() : null,
    createdAtUtc: new Date(row.created_at).toISOString(),
    lastLoginAtUtc: row.last_login_at ? new Date(row.last_login_at).toISOString() : null
  };
}

class AdminAuthService {
  constructor(pool) {
    this.pool = pool;
  }

  async ensureDefaultFiveAdminsProvisioned() {
    // Preserve any existing admin accounts and passwords (ON CONFLICT DO NOTHING)
    for (const def of DEFAULT_FIVE_ADMINS) {
      const { hashBase64, saltBase64 } = hashPassword(def.defaultSecret);
      await this.pool.query(
        `INSERT INTO admins (
           admin_id, title, password_hash, password_salt, role, permissions,
           is_primary_admin, must_change_password, is_active, created_at, updated_at
         )
         VALUES ($1, $2, $3, $4, $5, $6, $7, FALSE, TRUE, NOW(), NOW())
         ON CONFLICT (admin_id) DO NOTHING`,
        [def.adminId, def.title, hashBase64, saltBase64, def.role, def.permissions, def.isPrimaryAdmin]
      );
    }
  }

  async writeAuditLog({ licenseId = null, adminId = null, category = 'Security', action, severity = 'Info', details = '' }) {
    await this.pool.query(
      `INSERT INTO license_audit_logs (license_id, admin_id, category, action, severity, details, created_at)
       VALUES ($1, $2, $3, $4, $5, $6, NOW())`,
      [licenseId, adminId, category, action, severity, details]
    );
  }

  async getAdminByIdOrUsername(idOrUsername) {
    const raw = String(idOrUsername ?? '').trim();
    if (!raw) return null;
    const isNumeric = /^\d+$/.test(raw);
    const res = isNumeric
      ? await this.pool.query('SELECT * FROM admins WHERE id = $1 LIMIT 1', [Number(raw)])
      : await this.pool.query('SELECT * FROM admins WHERE LOWER(admin_id) = LOWER($1) LIMIT 1', [raw]);
    return res.rows[0] || null;
  }

  async listAdmins() {
    const res = await this.pool.query(
      'SELECT * FROM admins ORDER BY is_primary_admin DESC, id ASC'
    );
    return res.rows.map(mapAdminRow);
  }

  async login({ username, password, ipAddress = '', userAgent = '', sessionHours = DEFAULT_SESSION_HOURS }) {
    const cleanUser = String(username ?? '').trim();
    if (!cleanUser || !password) {
      return { ok: false, statusCode: 400, message: 'Username and password are required.' };
    }

    const row = await this.getAdminByIdOrUsername(cleanUser);
    if (!row) {
      await this.writeAuditLog({
        category: 'Security',
        action: 'LoginFailed',
        severity: 'Warning',
        details: `Unknown administrator login attempt for '${cleanUser}'.`
      });
      return { ok: false, statusCode: 401, message: 'Invalid administrator credentials.' };
    }

    if (!row.is_active) {
      await this.writeAuditLog({
        adminId: row.admin_id,
        category: 'Security',
        action: 'LoginBlockedInactive',
        severity: 'Warning',
        details: `Disabled administrator '${row.admin_id}' attempted sign-in.`
      });
      return { ok: false, statusCode: 403, message: 'This administrator account is disabled.' };
    }

    const now = new Date();
    if (row.locked_until && new Date(row.locked_until) > now) {
      const minsLeft = Math.max(1, Math.ceil((new Date(row.locked_until).getTime() - now.getTime()) / 60000));
      return {
        ok: false,
        statusCode: 423,
        message: `Account temporarily locked after repeated failures. Try again in ${minsLeft} minute(s).`
      };
    }

    if (!verifyPassword(password, row.password_hash, row.password_salt)) {
      const nextFailed = Number(row.failed_login_count || 0) + 1;
      const shouldLock = nextFailed >= MAX_FAILED_LOGIN_ATTEMPTS;
      const lockUntil = shouldLock ? new Date(now.getTime() + LOCKOUT_MINUTES * 60000) : null;

      await this.pool.query(
        'UPDATE admins SET failed_login_count = $1, locked_until = $2, updated_at = NOW() WHERE id = $3',
        [nextFailed, lockUntil ? lockUntil.toISOString() : null, row.id]
      );

      await this.writeAuditLog({
        adminId: row.admin_id,
        category: 'Security',
        action: 'LoginFailed',
        severity: shouldLock ? 'Error' : 'Warning',
        details: shouldLock
          ? `Account locked for ${LOCKOUT_MINUTES} minutes after ${nextFailed} failed attempts.`
          : `Failed login attempt ${nextFailed}/${MAX_FAILED_LOGIN_ATTEMPTS}.`
      });

      return {
        ok: false,
        statusCode: shouldLock ? 423 : 401,
        message: shouldLock
          ? `Account locked for ${LOCKOUT_MINUTES} minutes due to too many failed attempts.`
          : 'Invalid administrator credentials.'
      };
    }

    const rawToken = crypto.randomBytes(32).toString('hex');
    const tokenHash = sha256Hex(rawToken);
    const ttlHours = Math.min(24 * 30, Math.max(1, Number(sessionHours) || DEFAULT_SESSION_HOURS));
    const expiresAt = new Date(now.getTime() + ttlHours * 3600 * 1000);

    await this.pool.query('BEGIN');
    try {
      await this.pool.query(
        'UPDATE admins SET failed_login_count = 0, locked_until = NULL, last_login_at = NOW(), updated_at = NOW() WHERE id = $1',
        [row.id]
      );

      await this.pool.query(
        `INSERT INTO admin_sessions (session_token_hash, admin_pk, admin_id, issued_at, expires_at, last_used_at, ip_address, user_agent)
         VALUES ($1, $2, $3, NOW(), $4, NOW(), $5, $6)`,
        [tokenHash, row.id, row.admin_id, expiresAt.toISOString(), String(ipAddress || ''), String(userAgent || '').slice(0, 256)]
      );
      await this.pool.query('COMMIT');
    } catch (err) {
      await this.pool.query('ROLLBACK');
      throw err;
    }

    const updated = await this.getAdminByIdOrUsername(row.id);
    await this.writeAuditLog({
      adminId: row.admin_id,
      category: 'Security',
      action: 'AdminLoggedIn',
      severity: 'Info',
      details: `Administrator '${row.admin_id}' signed in.`
    });

    return {
      ok: true,
      statusCode: 200,
      message: `Signed in as ${row.admin_id}.`,
      sessionToken: rawToken,
      expiresAtUtc: expiresAt.toISOString(),
      admin: mapAdminRow(updated)
    };
  }

  async verifySessionToken(rawToken) {
    if (!rawToken) return null;
    const tokenHash = sha256Hex(rawToken);
    const res = await this.pool.query(
      `SELECT s.id AS session_id, s.expires_at, s.revoked_at, a.*
       FROM admin_sessions s
       JOIN admins a ON a.id = s.admin_pk
       WHERE s.session_token_hash = $1
       LIMIT 1`,
      [tokenHash]
    );
    const row = res.rows[0];
    if (!row) return null;
    if (row.revoked_at) return null;
    if (new Date(row.expires_at) <= new Date()) return null;
    if (!row.is_active) return null;

    await this.pool.query('UPDATE admin_sessions SET last_used_at = NOW() WHERE id = $1', [row.session_id]);
    return mapAdminRow(row);
  }

  async revokeSessionToken(rawToken) {
    if (!rawToken) return;
    const tokenHash = sha256Hex(rawToken);
    await this.pool.query(
      'UPDATE admin_sessions SET revoked_at = NOW() WHERE session_token_hash = $1 AND revoked_at IS NULL',
      [tokenHash]
    );
  }

  async createAdditionalAdmin({ username, password, confirmPassword, role, permissions, actor }) {
    if (!actor?.isPrimaryAdmin) {
      await this.writeAuditLog({
        adminId: actor?.adminId || null,
        category: 'Security',
        action: 'UnauthorizedOperationBlocked',
        severity: 'Warning',
        details: `Non-primary admin '${actor?.adminId || 'unknown'}' attempted to create admin '${username}'.`
      });
      return { ok: false, statusCode: 403, message: 'Only the Primary Administrator can create administrator accounts.' };
    }

    const uCheck = validateUsername(username);
    if (!uCheck.ok) return { ok: false, statusCode: 400, message: uCheck.message };

    if (password !== confirmPassword) {
      return { ok: false, statusCode: 400, message: 'Password and confirmation do not match.' };
    }

    const pCheck = validatePasswordComplexity(password);
    if (!pCheck.ok) return { ok: false, statusCode: 400, message: pCheck.message };

    const cleanUsername = String(username).trim();
    const existing = await this.getAdminByIdOrUsername(cleanUsername);
    if (existing) {
      return { ok: false, statusCode: 409, message: `Administrator '${cleanUsername}' already exists.` };
    }

    const normalizedRole = role === 'Operator' ? 'Operator' : 'Administrator';
    const permMask = Number.isFinite(Number(permissions)) ? Number(permissions) : AdminPermission.ViewLicenses;
    const { hashBase64, saltBase64 } = hashPassword(password);

    const ins = await this.pool.query(
      `INSERT INTO admins (admin_id, title, password_hash, password_salt, role, permissions, is_primary_admin, must_change_password, is_active, created_at, updated_at)
       VALUES ($1, $2, $3, $4, $5, $6, FALSE, FALSE, TRUE, NOW(), NOW())
       RETURNING *`,
      [cleanUsername, `${normalizedRole} Account`, hashBase64, saltBase64, normalizedRole, permMask]
    );

    const created = mapAdminRow(ins.rows[0]);
    await this.writeAuditLog({
      adminId: actor.adminId,
      category: 'Security',
      action: 'AdminCreated',
      severity: 'Info',
      details: `Primary Admin '${actor.adminId}' created admin '${created.adminId}' (${created.role}).`
    });
    return { ok: true, statusCode: 201, message: `Created administrator '${created.adminId}'.`, admin: created };
  }

  async changeOwnPassword({ actor, currentPassword, newPassword, confirmPassword }) {
    if (!actor) return { ok: false, statusCode: 401, message: 'Authentication required.' };
    if (newPassword !== confirmPassword) {
      return { ok: false, statusCode: 400, message: 'New password and confirmation do not match.' };
    }
    const pCheck = validatePasswordComplexity(newPassword);
    if (!pCheck.ok) return { ok: false, statusCode: 400, message: pCheck.message };

    const row = await this.getAdminByIdOrUsername(actor.adminId);
    if (!row) return { ok: false, statusCode: 404, message: 'Administrator account not found.' };

    if (!verifyPassword(currentPassword, row.password_hash, row.password_salt)) {
      return { ok: false, statusCode: 401, message: 'Current password is incorrect.' };
    }

    const { hashBase64, saltBase64 } = hashPassword(newPassword);
    await this.pool.query(
      'UPDATE admins SET password_hash = $1, password_salt = $2, must_change_password = FALSE, updated_at = NOW() WHERE id = $3',
      [hashBase64, saltBase64, row.id]
    );
    await this.writeAuditLog({
      adminId: row.admin_id,
      category: 'Security',
      action: 'PasswordChanged',
      severity: 'Info',
      details: `Administrator '${row.admin_id}' updated their password.`
    });
    return { ok: true, statusCode: 200, message: 'Password updated successfully.' };
  }

  async resetAdminPassword({ targetId, newPassword, actor }) {
    if (!actor?.isPrimaryAdmin) {
      await this.writeAuditLog({
        adminId: actor?.adminId || null,
        category: 'Security',
        action: 'UnauthorizedOperationBlocked',
        severity: 'Warning',
        details: `Non-primary admin '${actor?.adminId || 'unknown'}' attempted password reset on '${targetId}'.`
      });
      return { ok: false, statusCode: 403, message: 'Unauthorized: Only Primary Administrator can reset admin passwords.' };
    }

    const target = await this.getAdminByIdOrUsername(targetId);
    if (!target) return { ok: false, statusCode: 404, message: 'Target administrator not found.' };
    if (target.is_primary_admin && target.admin_id !== actor.adminId) {
      return { ok: false, statusCode: 403, message: 'Primary Administrator cannot be reset by another account.' };
    }

    const pCheck = validatePasswordComplexity(newPassword);
    if (!pCheck.ok) return { ok: false, statusCode: 400, message: pCheck.message };

    const { hashBase64, saltBase64 } = hashPassword(newPassword);
    await this.pool.query(
      'UPDATE admins SET password_hash = $1, password_salt = $2, failed_login_count = 0, locked_until = NULL, updated_at = NOW() WHERE id = $3',
      [hashBase64, saltBase64, target.id]
    );
    await this.writeAuditLog({
      adminId: actor.adminId,
      category: 'Security',
      action: 'AdminPasswordReset',
      severity: 'Warning',
      details: `Primary Admin '${actor.adminId}' reset password for '${target.admin_id}'.`
    });
    return { ok: true, statusCode: 200, message: `Password reset for '${target.admin_id}'.` };
  }

  async setAdminActive({ targetId, isActive, actor }) {
    if (!actor?.isPrimaryAdmin) {
      await this.writeAuditLog({
        adminId: actor?.adminId || null,
        category: 'Security',
        action: 'UnauthorizedOperationBlocked',
        severity: 'Warning',
        details: `Non-primary admin '${actor?.adminId || 'unknown'}' attempted status change on '${targetId}'.`
      });
      return { ok: false, statusCode: 403, message: 'Unauthorized: Only Primary Administrator can activate or disable accounts.' };
    }

    const target = await this.getAdminByIdOrUsername(targetId);
    if (!target) return { ok: false, statusCode: 404, message: 'Target administrator not found.' };
    if (target.is_primary_admin) {
      return { ok: false, statusCode: 403, message: 'Primary Administrator account cannot be disabled.' };
    }

    await this.pool.query(
      'UPDATE admins SET is_active = $1, updated_at = NOW() WHERE id = $2',
      [Boolean(isActive), target.id]
    );
    if (!isActive) {
      await this.pool.query('UPDATE admin_sessions SET revoked_at = NOW() WHERE admin_pk = $1 AND revoked_at IS NULL', [target.id]);
    }
    await this.writeAuditLog({
      adminId: actor.adminId,
      category: 'Security',
      action: isActive ? 'AdminEnabled' : 'AdminDisabled',
      severity: 'Warning',
      details: `Primary Admin '${actor.adminId}' ${isActive ? 'enabled' : 'disabled'} '${target.admin_id}'.`
    });
    return { ok: true, statusCode: 200, message: `Administrator '${target.admin_id}' is now ${isActive ? 'Active' : 'Disabled'}.` };
  }

  async updateAdminPermissions({ targetId, role, permissions, actor }) {
    if (!actor?.isPrimaryAdmin) {
      return { ok: false, statusCode: 403, message: 'Unauthorized: Only Primary Administrator can modify permissions.' };
    }
    const target = await this.getAdminByIdOrUsername(targetId);
    if (!target) return { ok: false, statusCode: 404, message: 'Target administrator not found.' };
    if (target.is_primary_admin) {
      return { ok: false, statusCode: 403, message: 'Primary Administrator permissions cannot be downgraded.' };
    }

    const normalizedRole = role === 'Operator' ? 'Operator' : 'Administrator';
    const permMask = Number(permissions) || 0;
    await this.pool.query(
      'UPDATE admins SET role = $1, permissions = $2, updated_at = NOW() WHERE id = $3',
      [normalizedRole, permMask, target.id]
    );
    await this.writeAuditLog({
      adminId: actor.adminId,
      category: 'Security',
      action: 'AdminPermissionsUpdated',
      severity: 'Info',
      details: `Primary Admin '${actor.adminId}' updated role/permissions for '${target.admin_id}'.`
    });
    return { ok: true, statusCode: 200, message: `Updated permissions for '${target.admin_id}'.` };
  }
}

module.exports = {
  AdminAuthService,
  AdminPermission,
  DEFAULT_FIVE_ADMINS
};
