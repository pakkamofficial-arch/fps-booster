const crypto = require('node:crypto');
const {
  sha256Hex,
  sealSecretText,
  unsealSecretText,
  signLicensePayload
} = require('./crypto');
const { AdminPermission } = require('./adminAuthService');

const ALPHABET = 'ABCDEFGHJKLMNPQRSTUVWXYZ';

const DURATION_DAYS = {
  Days1: 1,
  Days30: 30,
  Days90: 90,
  Days180: 180,
  Days365: 365,
  Lifetime: null
};

function generateFiveLetterKey() {
  let out = '';
  for (let i = 0; i < 5; i++) {
    out += ALPHABET[crypto.randomInt(0, ALPHABET.length)];
  }
  return out;
}

function normalizeFiveLetterKey(key) {
  return String(key ?? '').trim().toUpperCase();
}

function isValidFiveLetterFormat(key) {
  return /^[A-Z]{5}$/.test(normalizeFiveLetterKey(key));
}

function normalizeDuration(input) {
  const raw = String(input ?? '').trim();
  const map = {
    '1': 'Days1',
    '1d': 'Days1',
    '1 day': 'Days1',
    'days1': 'Days1',
    '30': 'Days30',
    '30d': 'Days30',
    '30 days': 'Days30',
    'days30': 'Days30',
    '90': 'Days90',
    '90d': 'Days90',
    '90 days': 'Days90',
    'days90': 'Days90',
    '180': 'Days180',
    '180d': 'Days180',
    '180 days': 'Days180',
    'days180': 'Days180',
    '365': 'Days365',
    '365d': 'Days365',
    '365 days': 'Days365',
    'days365': 'Days365',
    'lifetime': 'Lifetime'
  };
  return map[raw.toLowerCase()] ?? null;
}

function computeExpiryDate(issuedAt, subscriptionType) {
  const days = DURATION_DAYS[subscriptionType];
  if (days === undefined || days === null) return null;
  return new Date(issuedAt.getTime() + days * 24 * 60 * 60 * 1000);
}

function mapStatusToDisplayEnum(dbStatus) {
  switch (String(dbStatus || '').toUpperCase()) {
    case 'UNUSED':
      return 'Unused';
    case 'ACTIVATED':
      return 'Activated';
    case 'EXPIRED':
      return 'Expired';
    case 'REVOKED':
      return 'Revoked';
    default:
      return 'Unused';
  }
}

class LicensingService {
  constructor(pool, keys, offlineGraceHours = 72) {
    this.pool = pool;
    this.keys = keys;
    this.offlineGraceHours = offlineGraceHours;
  }

  sealSecret() {
    return process.env.APZZ_KEY_ENCRYPTION_SECRET || process.env.APZZ_ADMIN_API_TOKEN || this.keys.thumbprint;
  }

  decryptLicenseKey(row) {
    return unsealSecretText(row.license_key_encrypted, this.sealSecret()) || row.license_key_hint || '';
  }

  mapRow(row, options = {}) {
    const nowMs = Date.now();
    const expiresAtIso = row.expires_at ? new Date(row.expires_at).toISOString() : null;
    const isExpired = expiresAtIso && nowMs >= Date.parse(expiresAtIso);
    const rawStatus = mapStatusToDisplayEnum(row.license_status);
    const effectiveStatus = rawStatus === 'Revoked' ? 'Revoked' : isExpired ? 'Expired' : rawStatus;
    const fpHash = row.bound_device_fingerprint_hash || '';
    const includeKey = options.includeLicenseKey !== false;
    const plainKey = includeKey ? this.decryptLicenseKey(row) : undefined;

    return {
      id: Number(row.id),
      licenseId: row.license_id,
      ...(includeKey ? { licenseKey: plainKey } : { licenseKeyHint: row.license_key_hint }),
      subscriptionType: row.subscription_type,
      durationDays: row.duration_days === null ? null : Number(row.duration_days),
      status: rawStatus,
      licenseStatus: row.license_status,
      effectiveStatus,
      deviceFingerprint: fpHash ? `SHA256:${fpHash.slice(0, 16)}` : '',
      boundDeviceFingerprintHash: fpHash,
      machineName: row.machine_name || '',
      customerIdentifier: row.customer_identifier || 'Pending Activation',
      issuedByAdminId: row.created_by_admin,
      createdByAdmin: row.created_by_admin,
      issuedAtUtc: new Date(row.created_at).toISOString(),
      createdAtUtc: new Date(row.created_at).toISOString(),
      expiresAtUtc: expiresAtIso,
      activatedAtUtc: row.activated_at ? new Date(row.activated_at).toISOString() : null,
      lastValidatedUtc: row.last_validated_at ? new Date(row.last_validated_at).toISOString() : null,
      revokedAtUtc: row.revoked_at ? new Date(row.revoked_at).toISOString() : null,
      revokedBy: row.revoked_by_admin || '',
      revocationReason: row.revocation_reason || '',
      signedDocumentJson: options.includeSignedDoc ? row.signed_document_json || '' : '',
      updatedAtUtc: new Date(row.updated_at).toISOString()
    };
  }

  async insertHistory(client, { licenseDbId = null, licensePublicId = '', licenseKeyHash = '', eventType, deviceFingerprintHash = '', machineName = '', diagnosticCode = '', actor = 'System', details = '' }) {
    const db = client || this.pool;
    await db.query(
      `INSERT INTO activation_history (
         license_id, license_public_id, license_key_hash, event_type,
         device_fingerprint_hash, machine_name, diagnostic_code, actor, details, created_at
       )
       VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, NOW())`,
      [licenseDbId, licensePublicId, licenseKeyHash, eventType, deviceFingerprintHash, machineName, diagnosticCode, actor, details]
    );
  }

  async insertAudit(client, { licenseDbId = null, adminId = null, category = 'AdminLicensing', action, severity = 'Info', details = '' }) {
    const db = client || this.pool;
    await db.query(
      `INSERT INTO license_audit_logs (license_id, admin_id, category, action, severity, details, created_at)
       VALUES ($1, $2, $3, $4, $5, $6, NOW())`,
      [licenseDbId, adminId, category, action, severity, details]
    );
  }

  async generateLicense({ adminId, subscriptionType, customerIdentifier }) {
    const cleanAdmin = String(adminId ?? '').trim();
    if (!cleanAdmin) {
      return {
        ok: false,
        statusCode: 403,
        diagnosticCode: 'UNAUTHORIZED_ADMIN',
        message: 'Only authorized APZZ administrators can generate licenses.'
      };
    }

    const adminRes = await this.pool.query(
      'SELECT admin_id, permissions, is_active FROM admins WHERE LOWER(admin_id) = LOWER($1) LIMIT 1',
      [cleanAdmin]
    );
    const adminRow = adminRes.rows[0];
    if (!adminRow || !adminRow.is_active || (Number(adminRow.permissions) & AdminPermission.IssueLicense) === 0) {
      await this.insertAudit(null, {
        adminId: adminRow?.admin_id || null,
        category: 'Security',
        action: 'UnauthorizedLicenseGeneration',
        severity: 'Warning',
        details: `Rejected license generation for '${cleanAdmin}'.`
      });
      return {
        ok: false,
        statusCode: 403,
        diagnosticCode: 'UNAUTHORIZED_ADMIN',
        message: 'Only authorized active administrators with IssueLicense permission can generate licenses.'
      };
    }

    const duration = normalizeDuration(subscriptionType);
    if (!duration) {
      return {
        ok: false,
        statusCode: 400,
        diagnosticCode: 'INVALID_DURATION',
        message: 'Select 1 Day, 30 Days, 90 Days, 180 Days, 365 Days, or Lifetime.'
      };
    }

    const durationDays = DURATION_DAYS[duration];
    const now = new Date();
    const nowIso = now.toISOString();
    const expiresDate = computeExpiryDate(now, duration);
    const expiresIso = expiresDate ? expiresDate.toISOString() : null;
    const cust = String(customerIdentifier ?? '').trim() || 'Pending Activation';

    for (let attempt = 0; attempt < 64; attempt++) {
      const candidate = generateFiveLetterKey();
      const keyHash = sha256Hex(candidate);
      const ymd = nowIso.slice(0, 10).replace(/-/g, '');
      const licenseId = `LIC-${ymd}-${crypto.randomBytes(3).toString('hex').toUpperCase()}`;

      // Admin generation NEVER binds the license to Admin's laptop
      const payload = {
        LicenseId: licenseId,
        LicenseKey: candidate,
        CustomerIdentifier: cust,
        DeviceFingerprint: '',
        IssuedAtUtc: nowIso,
        ExpiresAtUtc: expiresIso,
        SubscriptionType: duration,
        Status: 'Unused',
        IssuedByAdminId: adminRow.admin_id
      };

      const signedDoc = signLicensePayload(payload, this.keys);
      const signedJson = JSON.stringify(signedDoc);
      const encryptedKey = sealSecretText(candidate, this.sealSecret());
      const hint = `${candidate[0]}***${candidate[4]}`;

      const client = await this.pool.connect();
      try {
        await client.query('BEGIN');
        const ins = await client.query(
          `INSERT INTO licenses (
             license_id, license_key_hash, license_key_encrypted, license_key_hint,
             subscription_type, license_status, duration_days, created_at, expires_at,
             created_by_admin, customer_identifier, signed_document_json, updated_at
           )
           VALUES ($1, $2, $3, $4, $5, 'UNUSED', $6, $7, $8, $9, $10, $11, $7)
           RETURNING *`,
          [
            licenseId,
            keyHash,
            encryptedKey,
            hint,
            duration,
            durationDays,
            nowIso,
            expiresIso,
            adminRow.admin_id,
            cust,
            signedJson
          ]
        );
        const insertedRow = ins.rows[0];

        await this.insertHistory(client, {
          licenseDbId: insertedRow.id,
          licensePublicId: licenseId,
          licenseKeyHash: keyHash,
          eventType: 'LicenseGenerated',
          diagnosticCode: 'UNUSED',
          actor: adminRow.admin_id,
          details: `Generated ${duration} UNUSED license (${licenseId}). Device binding deferred to first customer activation.`
        });

        await this.insertAudit(client, {
          licenseDbId: insertedRow.id,
          adminId: adminRow.admin_id,
          category: 'AdminLicensing',
          action: 'LicenseGenerated',
          severity: 'Info',
          details: `Generated ${duration} UNUSED license (${licenseId}).`
        });

        await client.query('COMMIT');

        return {
          ok: true,
          statusCode: 201,
          diagnosticCode: 'ACTIVATION_SUCCESS',
          message: `Generated ${duration} license key: ${candidate}`,
          licenseKey: candidate,
          license: this.mapRow(insertedRow, { includeLicenseKey: true, includeSignedDoc: true })
        };
      } catch (err) {
        await client.query('ROLLBACK');
        if (err?.code === '23505') {
          continue; // Unique key hash collision — retry
        }
        throw err;
      } finally {
        client.release();
      }
    }

    return {
      ok: false,
      statusCode: 500,
      diagnosticCode: 'DATABASE_ERROR',
      message: 'Unable to allocate unique five-letter key.'
    };
  }

  async activateLicense({ licenseKey, deviceFingerprint, machineName }) {
    const key = normalizeFiveLetterKey(licenseKey);
    const fp = String(deviceFingerprint ?? '').trim();
    const host = String(machineName ?? '').trim();

    if (!isValidFiveLetterFormat(key)) {
      return {
        ok: false,
        statusCode: 400,
        diagnosticCode: 'INVALID_KEY_FORMAT',
        message: 'Enter a valid 5-letter uppercase license key (e.g. QWERT).'
      };
    }

    if (!fp || fp.length < 8) {
      return {
        ok: false,
        statusCode: 400,
        diagnosticCode: 'DEVICE_FINGERPRINT_MISMATCH',
        message: 'Valid workstation device fingerprint is required.'
      };
    }

    const keyHash = sha256Hex(key);
    const fpHash = sha256Hex(fp.toUpperCase());
    const client = await this.pool.connect();

    try {
      await client.query('BEGIN');

      // Row-level exclusive lock prevents race conditions during simultaneous activation
      const res = await client.query(
        'SELECT * FROM licenses WHERE license_key_hash = $1 FOR UPDATE',
        [keyHash]
      );
      const row = res.rows[0];
      const now = new Date();
      const nowIso = now.toISOString();

      if (!row) {
        await this.insertHistory(client, {
          licenseKeyHash: keyHash,
          eventType: 'ActivationRejected',
          deviceFingerprintHash: fpHash,
          machineName: host,
          diagnosticCode: 'LICENSE_NOT_FOUND',
          actor: host || fpHash.slice(0, 12),
          details: 'Unknown license key activation attempt.'
        });
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 404,
          diagnosticCode: 'LICENSE_NOT_FOUND',
          message: 'License key was not found on the licensing server.',
          serverUtc: nowIso
        };
      }

      if (row.license_status === 'REVOKED' || row.revoked_at) {
        await this.insertHistory(client, {
          licenseDbId: row.id,
          licensePublicId: row.license_id,
          licenseKeyHash: keyHash,
          eventType: 'ActivationRejected',
          deviceFingerprintHash: fpHash,
          machineName: host,
          diagnosticCode: 'LICENSE_REVOKED',
          actor: host || fpHash.slice(0, 12),
          details: 'Attempted activation of revoked license.'
        });
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 403,
          diagnosticCode: 'LICENSE_REVOKED',
          message: 'This license has been revoked by an administrator.',
          serverUtc: nowIso
        };
      }

      if (row.expires_at && now.getTime() >= new Date(row.expires_at).getTime()) {
        if (row.license_status !== 'EXPIRED') {
          await client.query(
            "UPDATE licenses SET license_status = 'EXPIRED', updated_at = $1 WHERE id = $2",
            [nowIso, row.id]
          );
        }
        await this.insertHistory(client, {
          licenseDbId: row.id,
          licensePublicId: row.license_id,
          licenseKeyHash: keyHash,
          eventType: 'ActivationRejected',
          deviceFingerprintHash: fpHash,
          machineName: host,
          diagnosticCode: 'LICENSE_EXPIRED',
          actor: host || fpHash.slice(0, 12),
          details: 'License expired prior to activation check.'
        });
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 403,
          diagnosticCode: 'LICENSE_EXPIRED',
          message: 'This license has expired.',
          serverUtc: nowIso
        };
      }

      const existingFpHash = row.bound_device_fingerprint_hash || '';
      if (existingFpHash && existingFpHash !== fpHash) {
        await this.insertHistory(client, {
          licenseDbId: row.id,
          licensePublicId: row.license_id,
          licenseKeyHash: keyHash,
          eventType: 'DeviceMismatchRejected',
          deviceFingerprintHash: fpHash,
          machineName: host,
          diagnosticCode: 'DEVICE_ALREADY_BOUND',
          actor: host || fpHash.slice(0, 12),
          details: 'Rejected activation on second workstation; license already bound.'
        });
        await this.insertAudit(client, {
          licenseDbId: row.id,
          category: 'Security',
          action: 'DeviceBindingConflict',
          severity: 'Warning',
          details: `Blocked second-device activation on license ${row.license_id}.`
        });
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 409,
          diagnosticCode: 'DEVICE_ALREADY_BOUND',
          message: 'This license key is already activated on another computer.',
          serverUtc: nowIso
        };
      }

      const isFirstActivation = !existingFpHash;
      const activatedIso = row.activated_at ? new Date(row.activated_at).toISOString() : nowIso;
      const resolvedHost = host || row.machine_name || 'Customer PC';
      const resolvedCustomer =
        !row.customer_identifier || row.customer_identifier === 'Pending Activation'
          ? resolvedHost
          : row.customer_identifier;

      const boundPayload = {
        LicenseId: row.license_id,
        LicenseKey: key,
        CustomerIdentifier: resolvedCustomer,
        DeviceFingerprint: fp,
        IssuedAtUtc: new Date(row.created_at).toISOString(),
        ExpiresAtUtc: row.expires_at ? new Date(row.expires_at).toISOString() : null,
        SubscriptionType: row.subscription_type,
        Status: 'Activated',
        IssuedByAdminId: row.created_by_admin
      };

      const signedDoc = signLicensePayload(boundPayload, this.keys);
      const signedJson = JSON.stringify(signedDoc);

      const updRes = await client.query(
        `UPDATE licenses
         SET license_status = 'ACTIVATED',
             bound_device_fingerprint_hash = $1,
             machine_name = $2,
             customer_identifier = $3,
             activated_at = $4,
             last_validated_at = $5,
             signed_document_json = $6,
             updated_at = $5
         WHERE id = $7
         RETURNING *`,
        [fpHash, resolvedHost, resolvedCustomer, activatedIso, nowIso, signedJson, row.id]
      );
      const updatedRow = updRes.rows[0];

      await client.query(
        `INSERT INTO device_activations (license_id, device_fingerprint_hash, machine_name, activation_status, activated_at, last_validated_at, created_at)
         VALUES ($1, $2, $3, 'ACTIVATED', $4, $5, NOW())
         ON CONFLICT (license_id, device_fingerprint_hash)
         DO UPDATE SET machine_name = EXCLUDED.machine_name, activation_status = 'ACTIVATED', last_validated_at = EXCLUDED.last_validated_at`,
        [row.id, fpHash, resolvedHost, activatedIso, nowIso]
      );

      await this.insertHistory(client, {
        licenseDbId: row.id,
        licensePublicId: row.license_id,
        licenseKeyHash: keyHash,
        eventType: isFirstActivation ? 'ActivatedFirstDevice' : 'RevalidatedSameDevice',
        deviceFingerprintHash: fpHash,
        machineName: resolvedHost,
        diagnosticCode: 'ACTIVATION_SUCCESS',
        actor: resolvedHost,
        details: isFirstActivation
          ? `Bound license ${row.license_id} to first workstation (${resolvedHost}).`
          : `Re-activated license ${row.license_id} on bound workstation (${resolvedHost}).`
      });

      await this.insertAudit(client, {
        licenseDbId: row.id,
        category: 'CustomerLicensing',
        action: isFirstActivation ? 'FirstDeviceBound' : 'SameDeviceReactivated',
        severity: 'Info',
        details: `License ${row.license_id} ${isFirstActivation ? 'bound' : 'revalidated'} on ${resolvedHost}.`
      });

      await client.query('COMMIT');

      return {
        ok: true,
        statusCode: 200,
        diagnosticCode: 'ACTIVATION_SUCCESS',
        message: 'License Activated Successfully',
        serverUtc: nowIso,
        offlineGraceHours: this.offlineGraceHours,
        signedDocument: signedDoc,
        license: this.mapRow(updatedRow, { includeLicenseKey: false, includeSignedDoc: false })
      };
    } catch (err) {
      await client.query('ROLLBACK');
      throw err;
    } finally {
      client.release();
    }
  }

  async validateLicense({ licenseKey, licenseId, deviceFingerprint }) {
    const key = normalizeFiveLetterKey(licenseKey);
    const id = String(licenseId ?? '').trim();
    const fp = String(deviceFingerprint ?? '').trim();
    const fpHash = fp ? sha256Hex(fp.toUpperCase()) : '';
    const keyHash = isValidFiveLetterFormat(key) ? sha256Hex(key) : '';

    if (!id && !keyHash) {
      return {
        ok: false,
        statusCode: 400,
        diagnosticCode: 'INVALID_KEY_FORMAT',
        message: 'License ID or valid 5-letter license key is required.',
        serverUtc: new Date().toISOString()
      };
    }

    const client = await this.pool.connect();
    try {
      await client.query('BEGIN');
      const res = id
        ? await client.query('SELECT * FROM licenses WHERE license_id = $1 FOR UPDATE', [id])
        : await client.query('SELECT * FROM licenses WHERE license_key_hash = $1 FOR UPDATE', [keyHash]);

      const row = res.rows[0];
      const now = new Date();
      const nowIso = now.toISOString();

      if (!row) {
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 404,
          diagnosticCode: 'LICENSE_NOT_FOUND',
          message: 'License record was not found on the licensing server.',
          serverUtc: nowIso
        };
      }

      if (row.license_status === 'REVOKED' || row.revoked_at) {
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 403,
          diagnosticCode: 'LICENSE_REVOKED',
          message: 'This license has been revoked by an administrator.',
          serverUtc: nowIso
        };
      }

      if (row.expires_at && now.getTime() >= new Date(row.expires_at).getTime()) {
        if (row.license_status !== 'EXPIRED') {
          await client.query("UPDATE licenses SET license_status = 'EXPIRED', updated_at = $1 WHERE id = $2", [nowIso, row.id]);
        }
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 403,
          diagnosticCode: 'LICENSE_EXPIRED',
          message: 'This license has expired.',
          serverUtc: nowIso
        };
      }

      const existingFpHash = row.bound_device_fingerprint_hash || '';
      if (!existingFpHash) {
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 403,
          diagnosticCode: 'DEVICE_FINGERPRINT_MISMATCH',
          message: 'License device binding was reset or not activated yet. Activate again to bind this PC.',
          serverUtc: nowIso
        };
      }

      if (!fpHash || existingFpHash !== fpHash) {
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 409,
          diagnosticCode: 'DEVICE_ALREADY_BOUND',
          message: 'This license key is bound to another computer.',
          serverUtc: nowIso
        };
      }

      const plainKey = this.decryptLicenseKey(row) || key;
      const signedPayload = {
        LicenseId: row.license_id,
        LicenseKey: plainKey,
        CustomerIdentifier: row.customer_identifier,
        DeviceFingerprint: fp,
        IssuedAtUtc: new Date(row.created_at).toISOString(),
        ExpiresAtUtc: row.expires_at ? new Date(row.expires_at).toISOString() : null,
        SubscriptionType: row.subscription_type,
        Status: 'Activated',
        IssuedByAdminId: row.created_by_admin
      };
      const signedDoc = signLicensePayload(signedPayload, this.keys);
      const signedJson = JSON.stringify(signedDoc);

      const updRes = await client.query(
        'UPDATE licenses SET last_validated_at = $1, signed_document_json = $2, updated_at = $1 WHERE id = $3 RETURNING *',
        [nowIso, signedJson, row.id]
      );
      await client.query(
        'UPDATE device_activations SET last_validated_at = $1 WHERE license_id = $2 AND device_fingerprint_hash = $3',
        [nowIso, row.id, existingFpHash]
      );

      await client.query('COMMIT');
      return {
        ok: true,
        statusCode: 200,
        diagnosticCode: 'ACTIVATION_SUCCESS',
        message: 'License verified with licensing server.',
        serverUtc: nowIso,
        offlineGraceHours: this.offlineGraceHours,
        signedDocument: signedDoc,
        license: this.mapRow(updRes.rows[0], { includeLicenseKey: false, includeSignedDoc: false })
      };
    } catch (err) {
      await client.query('ROLLBACK');
      throw err;
    } finally {
      client.release();
    }
  }

  async getLicenseStatus({ licenseKey, licenseId, deviceFingerprint }) {
    const key = normalizeFiveLetterKey(licenseKey);
    const id = String(licenseId ?? '').trim();
    const fp = String(deviceFingerprint ?? '').trim();
    const fpHash = fp ? sha256Hex(fp.toUpperCase()) : '';
    const keyHash = isValidFiveLetterFormat(key) ? sha256Hex(key) : '';
    const now = new Date();
    const nowIso = now.toISOString();

    if (!id && !keyHash) {
      return {
        ok: false,
        statusCode: 400,
        diagnosticCode: 'INVALID_KEY_FORMAT',
        message: 'Provide licenseId or a valid 5-letter licenseKey query parameter.',
        serverUtc: nowIso
      };
    }

    const res = id
      ? await this.pool.query('SELECT * FROM licenses WHERE license_id = $1 LIMIT 1', [id])
      : await this.pool.query('SELECT * FROM licenses WHERE license_key_hash = $1 LIMIT 1', [keyHash]);

    const row = res.rows[0];
    if (!row) {
      return {
        ok: false,
        statusCode: 404,
        diagnosticCode: 'LICENSE_NOT_FOUND',
        message: 'License record was not found.',
        serverUtc: nowIso
      };
    }

    const isRevoked = row.license_status === 'REVOKED' || Boolean(row.revoked_at);
    const isExpired = Boolean(row.expires_at && now.getTime() >= new Date(row.expires_at).getTime());
    const effectiveStatus = isRevoked ? 'Revoked' : isExpired ? 'Expired' : mapStatusToDisplayEnum(row.license_status);
    const isBound = Boolean(row.bound_device_fingerprint_hash);
    const matchesDevice = Boolean(fpHash && row.bound_device_fingerprint_hash === fpHash);

    return {
      ok: true,
      statusCode: 200,
      serverUtc: nowIso,
      offlineGraceHours: this.offlineGraceHours,
      license: {
        licenseId: row.license_id,
        subscriptionType: row.subscription_type,
        durationDays: row.duration_days === null ? null : Number(row.duration_days),
        status: effectiveStatus,
        licenseStatus: isRevoked ? 'REVOKED' : isExpired ? 'EXPIRED' : row.license_status,
        deviceBound: isBound,
        ...(fpHash ? { matchesDevice } : {}),
        createdAtUtc: new Date(row.created_at).toISOString(),
        activatedAtUtc: row.activated_at ? new Date(row.activated_at).toISOString() : null,
        expiresAtUtc: row.expires_at ? new Date(row.expires_at).toISOString() : null,
        lastValidatedUtc: row.last_validated_at ? new Date(row.last_validated_at).toISOString() : null,
        revokedAtUtc: row.revoked_at ? new Date(row.revoked_at).toISOString() : null
      }
    };
  }

  async findLicenseForUpdate(client, identifier) {
    const raw = String(identifier ?? '').trim();
    if (!raw) return null;
    if (/^\d+$/.test(raw)) {
      const r = await client.query('SELECT * FROM licenses WHERE id = $1 FOR UPDATE', [Number(raw)]);
      if (r.rows[0]) return r.rows[0];
    }
    const rId = await client.query('SELECT * FROM licenses WHERE license_id = $1 FOR UPDATE', [raw]);
    if (rId.rows[0]) return rId.rows[0];

    const key = normalizeFiveLetterKey(raw);
    if (isValidFiveLetterFormat(key)) {
      const rKey = await client.query('SELECT * FROM licenses WHERE license_key_hash = $1 FOR UPDATE', [sha256Hex(key)]);
      if (rKey.rows[0]) return rKey.rows[0];
    }
    return null;
  }

  async revokeLicense({ licenseId, adminId, reason }) {
    const cleanAdmin = String(adminId ?? '').trim().toUpperCase() || 'APZZ-ADMIN-01';
    const cleanReason = String(reason ?? '').trim() || 'Revoked by administrator';
    const nowIso = new Date().toISOString();
    const client = await this.pool.connect();

    try {
      await client.query('BEGIN');
      const row = await this.findLicenseForUpdate(client, licenseId);
      if (!row) {
        await client.query('COMMIT');
        return { ok: false, statusCode: 404, diagnosticCode: 'LICENSE_NOT_FOUND', message: 'License record not found.' };
      }

      if (row.license_status === 'REVOKED') {
        await client.query('COMMIT');
        return {
          ok: false,
          statusCode: 409,
          diagnosticCode: 'LICENSE_REVOKED',
          message: 'License is already revoked.',
          license: this.mapRow(row, { includeLicenseKey: true, includeSignedDoc: false })
        };
      }

      const plainKey = this.decryptLicenseKey(row);
      const revokedPayload = {
        LicenseId: row.license_id,
        LicenseKey: plainKey,
        CustomerIdentifier: row.customer_identifier,
        DeviceFingerprint: row.bound_device_fingerprint_hash || '',
        IssuedAtUtc: new Date(row.created_at).toISOString(),
        ExpiresAtUtc: row.expires_at ? new Date(row.expires_at).toISOString() : null,
        SubscriptionType: row.subscription_type,
        Status: 'Revoked',
        IssuedByAdminId: cleanAdmin
      };
      const signedDoc = signLicensePayload(revokedPayload, this.keys);

      const upd = await client.query(
        `UPDATE licenses
         SET license_status = 'REVOKED',
             revoked_at = $1,
             revoked_by_admin = $2,
             revocation_reason = $3,
             signed_document_json = $4,
             updated_at = $1
         WHERE id = $5
         RETURNING *`,
        [nowIso, cleanAdmin, cleanReason, JSON.stringify(signedDoc), row.id]
      );

      await client.query(
        "UPDATE device_activations SET activation_status = 'REVOKED' WHERE license_id = $1",
        [row.id]
      );

      await this.insertHistory(client, {
        licenseDbId: row.id,
        licensePublicId: row.license_id,
        licenseKeyHash: row.license_key_hash,
        eventType: 'LicenseRevoked',
        deviceFingerprintHash: row.bound_device_fingerprint_hash || '',
        machineName: row.machine_name || '',
        diagnosticCode: 'LICENSE_REVOKED',
        actor: cleanAdmin,
        details: `Revoked by ${cleanAdmin}: ${cleanReason}`
      });

      await this.insertAudit(client, {
        licenseDbId: row.id,
        adminId: cleanAdmin,
        category: 'AdminLicensing',
        action: 'LicenseRevoked',
        severity: 'Warning',
        details: `Revoked license ${row.license_id}. Reason: ${cleanReason}`
      });

      await client.query('COMMIT');
      return {
        ok: true,
        statusCode: 200,
        diagnosticCode: 'LICENSE_REVOKED',
        message: `Revoked license key ${plainKey || row.license_id}.`,
        license: this.mapRow(upd.rows[0], { includeLicenseKey: true, includeSignedDoc: false })
      };
    } catch (err) {
      await client.query('ROLLBACK');
      throw err;
    } finally {
      client.release();
    }
  }

  async resetDeviceBinding({ licenseId, adminId }) {
    const cleanAdmin = String(adminId ?? '').trim().toUpperCase() || 'APZZ-ADMIN-01';
    const nowIso = new Date().toISOString();
    const client = await this.pool.connect();

    try {
      await client.query('BEGIN');
      const row = await this.findLicenseForUpdate(client, licenseId);
      if (!row) {
        await client.query('COMMIT');
        return { ok: false, statusCode: 404, diagnosticCode: 'LICENSE_NOT_FOUND', message: 'License record not found.' };
      }
      if (row.license_status === 'REVOKED') {
        await client.query('COMMIT');
        return { ok: false, statusCode: 409, diagnosticCode: 'LICENSE_REVOKED', message: 'Revoked licenses cannot be reset or reactivated.' };
      }

      const plainKey = this.decryptLicenseKey(row);
      const prevFpHash = row.bound_device_fingerprint_hash || '';
      const unboundPayload = {
        LicenseId: row.license_id,
        LicenseKey: plainKey,
        CustomerIdentifier: 'Pending Activation',
        DeviceFingerprint: '',
        IssuedAtUtc: new Date(row.created_at).toISOString(),
        ExpiresAtUtc: row.expires_at ? new Date(row.expires_at).toISOString() : null,
        SubscriptionType: row.subscription_type,
        Status: 'Unused',
        IssuedByAdminId: row.created_by_admin
      };
      const signedDoc = signLicensePayload(unboundPayload, this.keys);

      const upd = await client.query(
        `UPDATE licenses
         SET license_status = 'UNUSED',
             bound_device_fingerprint_hash = NULL,
             machine_name = '',
             customer_identifier = 'Pending Activation',
             activated_at = NULL,
             signed_document_json = $1,
             updated_at = $2
         WHERE id = $3
         RETURNING *`,
        [JSON.stringify(signedDoc), nowIso, row.id]
      );

      await client.query(
        "UPDATE device_activations SET activation_status = 'RESET' WHERE license_id = $1",
        [row.id]
      );

      await this.insertHistory(client, {
        licenseDbId: row.id,
        licensePublicId: row.license_id,
        licenseKeyHash: row.license_key_hash,
        eventType: 'LicenseDeviceReset',
        deviceFingerprintHash: prevFpHash,
        machineName: row.machine_name || '',
        diagnosticCode: 'UNUSED',
        actor: cleanAdmin,
        details: `Cleared device binding on ${row.license_id} by ${cleanAdmin}.`
      });

      await this.insertAudit(client, {
        licenseDbId: row.id,
        adminId: cleanAdmin,
        category: 'AdminLicensing',
        action: 'DeviceBindingReset',
        severity: 'Warning',
        details: `Cleared 1-PC binding on ${row.license_id} by ${cleanAdmin}.`
      });

      await client.query('COMMIT');
      return {
        ok: true,
        statusCode: 200,
        diagnosticCode: 'ACTIVATION_SUCCESS',
        message: `Device binding cleared for ${plainKey || row.license_id}. Ready for 1-PC reactivation.`,
        license: this.mapRow(upd.rows[0], { includeLicenseKey: true, includeSignedDoc: false })
      };
    } catch (err) {
      await client.query('ROLLBACK');
      throw err;
    } finally {
      client.release();
    }
  }

  async listLicenses({ status, duration, search } = {}) {
    await this.pool.query(
      `UPDATE licenses
       SET license_status = 'EXPIRED', updated_at = NOW()
       WHERE license_status IN ('UNUSED', 'ACTIVATED')
         AND expires_at IS NOT NULL
         AND expires_at <= NOW()`
    );

    const res = await this.pool.query('SELECT * FROM licenses ORDER BY created_at DESC LIMIT 500');
    const allMapped = res.rows.map((r) => this.mapRow(r, { includeLicenseKey: true, includeSignedDoc: true }));
    let items = [...allMapped];

    if (status && status !== 'All') {
      const targetStatus = status.toLowerCase();
      items = items.filter((i) => i.effectiveStatus.toLowerCase() === targetStatus);
    }
    if (duration && duration !== 'All') {
      const targetDur = normalizeDuration(duration) ?? duration;
      items = items.filter((i) => i.subscriptionType.toLowerCase() === targetDur.toLowerCase());
    }
    if (search && search.trim()) {
      const q = search.trim().toLowerCase();
      items = items.filter(
        (i) =>
          (i.licenseKey || '').toLowerCase().includes(q) ||
          (i.licenseId || '').toLowerCase().includes(q) ||
          (i.issuedByAdminId || '').toLowerCase().includes(q) ||
          (i.deviceFingerprint || '').toLowerCase().includes(q) ||
          (i.machineName || '').toLowerCase().includes(q)
      );
    }

    const metrics = {
      totalLicenses: allMapped.length,
      activeLicenses: allMapped.filter((l) => l.effectiveStatus === 'Activated').length,
      unusedLicenses: allMapped.filter((l) => l.effectiveStatus === 'Unused').length,
      expiredLicenses: allMapped.filter((l) => l.effectiveStatus === 'Expired').length,
      revokedLicenses: allMapped.filter((l) => l.effectiveStatus === 'Revoked').length,
      totalActivatedDevices: new Set(allMapped.filter((l) => l.boundDeviceFingerprintHash).map((l) => l.boundDeviceFingerprintHash)).size
    };

    return { items, metrics };
  }

  async getLicenseDetails(identifier) {
    const raw = String(identifier ?? '').trim();
    if (!raw) return null;

    let row = null;
    if (/^\d+$/.test(raw)) {
      const r = await this.pool.query('SELECT * FROM licenses WHERE id = $1 LIMIT 1', [Number(raw)]);
      row = r.rows[0] || null;
    }
    if (!row) {
      const rId = await this.pool.query('SELECT * FROM licenses WHERE license_id = $1 LIMIT 1', [raw]);
      row = rId.rows[0] || null;
    }
    if (!row) {
      const key = normalizeFiveLetterKey(raw);
      if (isValidFiveLetterFormat(key)) {
        const rKey = await this.pool.query('SELECT * FROM licenses WHERE license_key_hash = $1 LIMIT 1', [sha256Hex(key)]);
        row = rKey.rows[0] || null;
      }
    }
    if (!row) return null;

    const [histRes, devRes] = await Promise.all([
      this.pool.query('SELECT * FROM activation_history WHERE license_id = $1 ORDER BY created_at DESC LIMIT 50', [row.id]),
      this.pool.query('SELECT id, device_fingerprint_hash, machine_name, activation_status, activated_at, last_validated_at FROM device_activations WHERE license_id = $1 ORDER BY last_validated_at DESC', [row.id])
    ]);

    return {
      license: this.mapRow(row, { includeLicenseKey: true, includeSignedDoc: true }),
      deviceActivations: devRes.rows,
      history: histRes.rows
    };
  }

  async getActivationHistory(limit = 100) {
    const capped = Math.min(500, Math.max(1, Number(limit) || 100));
    const res = await this.pool.query(
      'SELECT * FROM activation_history ORDER BY created_at DESC LIMIT $1',
      [capped]
    );
    return res.rows;
  }

  async getAuditLogs(limit = 200) {
    const capped = Math.min(500, Math.max(1, Number(limit) || 200));
    const res = await this.pool.query(
      'SELECT id, license_id, admin_id, category, action, severity, details, created_at FROM license_audit_logs ORDER BY created_at DESC LIMIT $1',
      [capped]
    );
    return res.rows.map((r) => ({
      id: Number(r.id),
      category: r.category,
      actor: r.admin_id || 'System',
      action: r.action,
      severity: r.severity,
      details: r.details,
      timestampUtc: new Date(r.created_at).toISOString()
    }));
  }
}

module.exports = {
  LicensingService,
  generateFiveLetterKey,
  normalizeFiveLetterKey,
  isValidFiveLetterFormat,
  normalizeDuration
};
