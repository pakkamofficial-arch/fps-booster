const crypto = require('node:crypto');
const express = require('express');
const helmet = require('helmet');
const rateLimit = require('express-rate-limit');
const { connectToDatabase, pingDatabase, sanitizeDatabaseError } = require('./db');
const { runMigrations } = require('./migrate');
const { loadOrProvisionSigningKeys } = require('./crypto');
const { AdminAuthService, AdminPermission } = require('./adminAuthService');
const { LicensingService } = require('./licensingService');

function safeBearerMatch(provided, expected) {
  if (!provided || !expected) return false;
  const a = Buffer.from(String(provided), 'utf8');
  const b = Buffer.from(String(expected), 'utf8');
  return a.length === b.length && crypto.timingSafeEqual(a, b);
}

async function createApp(options = {}) {
  const adminToken = options.adminToken ?? process.env.APZZ_ADMIN_API_TOKEN ?? '';
  const offlineGraceHours = Number(options.offlineGraceHours ?? process.env.OFFLINE_GRACE_HOURS ?? 72);

  const { pool, dbName, sslEnabled } = await connectToDatabase({
    databaseUrl: options.databaseUrl,
    ssl: options.ssl
  });

  const migrationResult = await runMigrations(pool);
  const authService = new AdminAuthService(pool);
  await authService.ensureDefaultFiveAdminsProvisioned();

  const keys = await loadOrProvisionSigningKeys({
    pool,
    dataDir: options.dataDir
  });

  const service = new LicensingService(pool, keys, offlineGraceHours);

  const app = express();
  app.disable('x-powered-by');
  app.set('trust proxy', 1);
  app.use(helmet());
  app.use(express.json({ limit: '64kb' }));

  const customerLimiter = rateLimit({
    windowMs: 60 * 1000,
    limit: options.rateLimitMax ?? 60,
    standardHeaders: true,
    legacyHeaders: false,
    message: {
      ok: false,
      diagnosticCode: 'RATE_LIMITED',
      message: 'Too many licensing requests. Please wait a minute before trying again.'
    }
  });

  const adminLoginLimiter = rateLimit({
    windowMs: 60 * 1000,
    limit: options.adminRateLimitMax ?? 30,
    standardHeaders: true,
    legacyHeaders: false,
    message: {
      ok: false,
      diagnosticCode: 'RATE_LIMITED',
      message: 'Too many login requests. Wait a minute before trying again.'
    }
  });

  async function requireAdminAuth(req, res, next) {
    const authHeader = req.get('authorization') || '';
    const token = authHeader.startsWith('Bearer ') ? authHeader.slice(7).trim() : '';

    if (!token) {
      return res.status(401).json({
        ok: false,
        diagnosticCode: 'UNAUTHORIZED_ADMIN',
        message: 'Administrator authentication failed.'
      });
    }

    // 1. Check PostgreSQL admin session token
    try {
      const sessionAdmin = await authService.verifySessionToken(token);
      if (sessionAdmin) {
        req.adminUser = sessionAdmin;
        req.sessionToken = token;
        return next();
      }
    } catch (err) {
      console.error('[APZZ Licensing] Session check error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Authentication check failed.' });
    }

    // 2. Check configured static Admin API Bearer token
    if (adminToken && safeBearerMatch(token, adminToken)) {
      const claimedAdminId = String(req.body?.adminId || req.get('x-apzz-admin-id') || 'APZZ-ADMIN-01').trim();
      const row = await authService.getAdminByIdOrUsername(claimedAdminId);
      req.adminUser = row
        ? {
            id: Number(row.id),
            adminId: row.admin_id,
            username: row.admin_id,
            role: row.role,
            permissions: Number(row.permissions),
            isPrimaryAdmin: Boolean(row.is_primary_admin),
            isActive: Boolean(row.is_active)
          }
        : {
            id: 0,
            adminId: claimedAdminId,
            username: claimedAdminId,
            role: 'Administrator',
            permissions: 0,
            isPrimaryAdmin: false,
            isActive: false
          };
      return next();
    }

    return res.status(401).json({
      ok: false,
      diagnosticCode: 'UNAUTHORIZED_ADMIN',
      message: 'Administrator authentication failed.'
    });
  }

  async function healthHandler(req, res) {
    const db = await pingDatabase(pool);
    if (!db.connected) {
      return res.status(503).json({
        ok: false,
        diagnosticCode: 'DATABASE_ERROR',
        service: 'APZZ ULTIMATE Central Licensing API',
        databaseEngine: 'postgresql',
        databaseStatus: 'disconnected',
        serverUtc: new Date().toISOString()
      });
    }

    return res.json({
      ok: true,
      service: 'APZZ ULTIMATE Central Licensing API',
      databaseEngine: 'postgresql',
      databaseStatus: 'connected',
      database: db.database || dbName,
      sslVerified: sslEnabled,
      latencyMs: db.latencyMs,
      serverUtc: db.serverUtc || new Date().toISOString(),
      publicKeyThumbprint: keys.thumbprint,
      publicKeyPem: keys.publicKeyPem,
      offlineGraceHours
    });
  }

  async function databaseHealthHandler(req, res) {
    const db = await pingDatabase(pool);
    if (!db.connected) {
      return res.status(503).json({
        ok: false,
        diagnosticCode: 'DATABASE_ERROR',
        engine: 'postgresql',
        connected: false,
        serverUtc: new Date().toISOString()
      });
    }

    return res.json({
      ok: true,
      engine: 'postgresql',
      connected: true,
      database: db.database || dbName,
      sslVerified: sslEnabled,
      latencyMs: db.latencyMs,
      migrationsApplied: migrationResult.allApplied.length,
      serverUtc: db.serverUtc || new Date().toISOString()
    });
  }

  // Health endpoints
  app.get('/health', healthHandler);
  app.get('/health/database', databaseHealthHandler);
  app.get('/api/v1/health', healthHandler);

  // Admin Authentication & RBAC Management endpoints
  app.post('/api/v1/admin/auth/login', adminLoginLimiter, async (req, res) => {
    try {
      const result = await authService.login({
        username: req.body?.username,
        password: req.body?.password,
        ipAddress: req.ip,
        userAgent: req.get('user-agent') || '',
        sessionHours: req.body?.sessionHours
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] login error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Authentication service error.' });
    }
  });

  app.post('/api/v1/admin/auth/logout', requireAdminAuth, async (req, res) => {
    try {
      if (req.sessionToken) {
        await authService.revokeSessionToken(req.sessionToken);
      }
      return res.json({ ok: true, message: 'Signed out successfully.' });
    } catch (err) {
      console.error('[APZZ Licensing] logout error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Logout failed.' });
    }
  });

  app.get('/api/v1/admin/auth/me', requireAdminAuth, (req, res) => {
    res.json({ ok: true, admin: req.adminUser });
  });

  app.post('/api/v1/admin/auth/change-password', requireAdminAuth, async (req, res) => {
    try {
      const result = await authService.changeOwnPassword({
        actor: req.adminUser,
        currentPassword: req.body?.currentPassword,
        newPassword: req.body?.newPassword,
        confirmPassword: req.body?.confirmPassword
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] change-password error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Password change failed.' });
    }
  });

  app.get('/api/v1/admin/admins', requireAdminAuth, async (req, res) => {
    try {
      const admins = await authService.listAdmins();
      return res.json({ ok: true, items: admins });
    } catch (err) {
      console.error('[APZZ Licensing] list-admins error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Unable to list administrators.' });
    }
  });

  app.post('/api/v1/admin/admins', requireAdminAuth, async (req, res) => {
    try {
      const result = await authService.createAdditionalAdmin({
        username: req.body?.username,
        password: req.body?.password,
        confirmPassword: req.body?.confirmPassword,
        role: req.body?.role,
        permissions: req.body?.permissions,
        actor: req.adminUser
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] create-admin error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Unable to create administrator.' });
    }
  });

  app.post('/api/v1/admin/admins/:adminId/reset-password', requireAdminAuth, async (req, res) => {
    try {
      const result = await authService.resetAdminPassword({
        targetId: req.params.adminId,
        newPassword: req.body?.newPassword,
        actor: req.adminUser
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] reset-password error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Unable to reset password.' });
    }
  });

  app.post('/api/v1/admin/admins/:adminId/status', requireAdminAuth, async (req, res) => {
    try {
      const result = await authService.setAdminActive({
        targetId: req.params.adminId,
        isActive: req.body?.isActive,
        actor: req.adminUser
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] admin-status error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Unable to update administrator status.' });
    }
  });

  app.post('/api/v1/admin/admins/:adminId/permissions', requireAdminAuth, async (req, res) => {
    try {
      const result = await authService.updateAdminPermissions({
        targetId: req.params.adminId,
        role: req.body?.role,
        permissions: req.body?.permissions,
        actor: req.adminUser
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] admin-perms error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Unable to update administrator permissions.' });
    }
  });

  // Customer endpoints (canonical Phase 4 routes + aliases)
  async function handleCustomerActivate(req, res) {
    try {
      const result = await service.activateLicense(req.body || {});
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] activate error:', sanitizeDatabaseError(err));
      return res.status(500).json({
        ok: false,
        diagnosticCode: 'DATABASE_ERROR',
        message: 'Internal licensing database error.',
        serverUtc: new Date().toISOString()
      });
    }
  }

  async function handleCustomerValidate(req, res) {
    try {
      const result = await service.validateLicense(req.body || {});
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] validate error:', sanitizeDatabaseError(err));
      return res.status(500).json({
        ok: false,
        diagnosticCode: 'DATABASE_ERROR',
        message: 'Internal licensing database error.',
        serverUtc: new Date().toISOString()
      });
    }
  }

  app.post('/api/v1/customer/licenses/activate', customerLimiter, handleCustomerActivate);
  app.post('/api/v1/licenses/activate', customerLimiter, handleCustomerActivate);

  app.post('/api/v1/customer/licenses/validate', customerLimiter, handleCustomerValidate);
  app.post('/api/v1/licenses/validate', customerLimiter, handleCustomerValidate);

  app.get('/api/v1/customer/licenses/status', customerLimiter, async (req, res) => {
    try {
      const result = await service.getLicenseStatus({
        licenseKey: req.query.licenseKey,
        licenseId: req.query.licenseId,
        deviceFingerprint: req.query.deviceFingerprint
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] status error:', sanitizeDatabaseError(err));
      return res.status(500).json({
        ok: false,
        diagnosticCode: 'DATABASE_ERROR',
        message: 'Internal licensing database error.',
        serverUtc: new Date().toISOString()
      });
    }
  });

  // Admin Console Licensing endpoints
  app.get('/api/v1/admin/public-key', requireAdminAuth, (req, res) => {
    res.json({ ok: true, publicKeyThumbprint: keys.thumbprint, publicKeyPem: keys.publicKeyPem });
  });

  async function handleAdminGenerate(req, res) {
    try {
      const result = await service.generateLicense({
        adminId: req.body?.adminId || req.adminUser?.adminId,
        subscriptionType: req.body?.subscriptionType || req.body?.duration,
        customerIdentifier: req.body?.customerIdentifier
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] generate error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  }

  app.post('/api/v1/admin/licenses', requireAdminAuth, handleAdminGenerate);
  app.post('/api/v1/admin/licenses/generate', requireAdminAuth, handleAdminGenerate);

  app.get('/api/v1/admin/licenses', requireAdminAuth, async (req, res) => {
    try {
      if ((Number(req.adminUser?.permissions) & AdminPermission.ViewLicenses) === 0) {
        return res.status(403).json({ ok: false, diagnosticCode: 'UNAUTHORIZED_ADMIN', message: 'Missing ViewLicenses permission.' });
      }
      const data = await service.listLicenses(req.query);
      return res.json({ ok: true, ...data, serverUtc: new Date().toISOString() });
    } catch (err) {
      console.error('[APZZ Licensing] list error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  });

  app.get('/api/v1/admin/licenses/:id', requireAdminAuth, async (req, res) => {
    try {
      if ((Number(req.adminUser?.permissions) & AdminPermission.ViewLicenses) === 0) {
        return res.status(403).json({ ok: false, diagnosticCode: 'UNAUTHORIZED_ADMIN', message: 'Missing ViewLicenses permission.' });
      }
      const details = await service.getLicenseDetails(req.params.id);
      if (!details) {
        return res.status(404).json({ ok: false, diagnosticCode: 'LICENSE_NOT_FOUND', message: 'License record not found.' });
      }
      return res.json({ ok: true, ...details });
    } catch (err) {
      console.error('[APZZ Licensing] details error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  });

  app.post('/api/v1/admin/licenses/:id/revoke', requireAdminAuth, async (req, res) => {
    try {
      if ((Number(req.adminUser?.permissions) & AdminPermission.SuspendOrRevokeLicense) === 0) {
        return res.status(403).json({ ok: false, diagnosticCode: 'UNAUTHORIZED_ADMIN', message: 'Missing SuspendOrRevokeLicense permission.' });
      }
      const result = await service.revokeLicense({
        licenseId: req.params.id,
        adminId: req.body?.adminId || req.adminUser?.adminId,
        reason: req.body?.reason
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] revoke error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  });

  app.post('/api/v1/admin/licenses/:id/reset-device', requireAdminAuth, async (req, res) => {
    try {
      if ((Number(req.adminUser?.permissions) & AdminPermission.ControlledRecovery) === 0) {
        return res.status(403).json({ ok: false, diagnosticCode: 'UNAUTHORIZED_ADMIN', message: 'Missing ControlledRecovery permission.' });
      }
      const result = await service.resetDeviceBinding({
        licenseId: req.params.id,
        adminId: req.body?.adminId || req.adminUser?.adminId
      });
      return res.status(result.statusCode).json(result);
    } catch (err) {
      console.error('[APZZ Licensing] reset-device error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  });

  app.get('/api/v1/admin/history', requireAdminAuth, async (req, res) => {
    try {
      if ((Number(req.adminUser?.permissions) & AdminPermission.ViewAuditLogs) === 0) {
        return res.status(403).json({ ok: false, diagnosticCode: 'UNAUTHORIZED_ADMIN', message: 'Missing ViewAuditLogs permission.' });
      }
      return res.json({ ok: true, items: await service.getActivationHistory(req.query.limit) });
    } catch (err) {
      console.error('[APZZ Licensing] history error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  });

  app.get('/api/v1/admin/audit-logs', requireAdminAuth, async (req, res) => {
    try {
      if ((Number(req.adminUser?.permissions) & AdminPermission.ViewAuditLogs) === 0) {
        return res.status(403).json({ ok: false, diagnosticCode: 'UNAUTHORIZED_ADMIN', message: 'Missing ViewAuditLogs permission.' });
      }
      return res.json({ ok: true, items: await service.getAuditLogs(req.query.limit) });
    } catch (err) {
      console.error('[APZZ Licensing] audit-logs error:', sanitizeDatabaseError(err));
      return res.status(500).json({ ok: false, diagnosticCode: 'DATABASE_ERROR', message: 'Licensing database error.' });
    }
  });

  return {
    app,
    pool,
    dbName,
    keys,
    authService,
    service,
    close: async () => {
      await pool.end();
    }
  };
}

module.exports = { createApp };
