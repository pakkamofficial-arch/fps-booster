const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const PBKDF2_ITERATIONS = 310000;
const PBKDF2_KEY_LEN = 32;

function loadFromPrivatePem(privateKeyPem) {
  const normalized = privateKeyPem.trim().replace(/\\n/g, '\n');
  const privKey = crypto.createPrivateKey(normalized);
  const pubPem = crypto.createPublicKey(privKey).export({ type: 'spki', format: 'pem' }).toString().trim();
  return {
    privateKeyPem: normalized,
    publicKeyPem: pubPem,
    thumbprint: computeThumbprint(pubPem)
  };
}

async function loadOrProvisionSigningKeys(options = {}) {
  const envPrivate = process.env.APZZ_SIGNING_PRIVATE_KEY_PEM;
  if (envPrivate && envPrivate.includes('BEGIN PRIVATE KEY')) {
    return loadFromPrivatePem(envPrivate);
  }

  // Optional local key fallback for local server dev
  if (options.dataDir) {
    const privPath = path.join(options.dataDir, 'keys', 'apzz-signing.private.pem');
    if (fs.existsSync(privPath)) {
      return loadFromPrivatePem(fs.readFileSync(privPath, 'utf8'));
    }
  }

  // Persist authority keypair in PostgreSQL if available so stateless hosts keep consistent signatures across restarts
  if (options.pool) {
    const existing = await options.pool.query(
      'SELECT private_key_pem FROM authority_keys WHERE id = $1 LIMIT 1',
      ['primary-ecdsa-p256']
    );
    if (existing.rows[0]?.private_key_pem) {
      return loadFromPrivatePem(existing.rows[0].private_key_pem);
    }

    const { privateKey } = crypto.generateKeyPairSync('ec', {
      namedCurve: 'prime256v1',
      publicKeyEncoding: { type: 'spki', format: 'pem' },
      privateKeyEncoding: { type: 'pkcs8', format: 'pem' }
    });
    const keys = loadFromPrivatePem(privateKey);

    await options.pool.query(
      `INSERT INTO authority_keys (id, public_key_pem, private_key_pem, thumbprint, created_at)
       VALUES ($1, $2, $3, $4, NOW())
       ON CONFLICT (id) DO NOTHING`,
      ['primary-ecdsa-p256', keys.publicKeyPem, keys.privateKeyPem, keys.thumbprint]
    );

    const stored = await options.pool.query(
      'SELECT private_key_pem FROM authority_keys WHERE id = $1 LIMIT 1',
      ['primary-ecdsa-p256']
    );
    return loadFromPrivatePem(stored.rows[0].private_key_pem);
  }

  const { privateKey } = crypto.generateKeyPairSync('ec', {
    namedCurve: 'prime256v1',
    publicKeyEncoding: { type: 'spki', format: 'pem' },
    privateKeyEncoding: { type: 'pkcs8', format: 'pem' }
  });
  return loadFromPrivatePem(privateKey);
}

function computeThumbprint(publicKeyPem) {
  return crypto.createHash('sha256').update(publicKeyPem.trim(), 'utf8').digest('hex').toUpperCase().slice(0, 16);
}

function sha256Hex(value) {
  return crypto.createHash('sha256').update(String(value ?? ''), 'utf8').digest('hex').toUpperCase();
}

function hashPassword(password) {
  const saltBytes = crypto.randomBytes(32);
  const derived = crypto.pbkdf2Sync(String(password), saltBytes, PBKDF2_ITERATIONS, PBKDF2_KEY_LEN, 'sha256');
  return {
    hashBase64: derived.toString('base64'),
    saltBase64: saltBytes.toString('base64')
  };
}

function verifyPassword(password, expectedHashBase64, saltBase64) {
  if (!password || !expectedHashBase64 || !saltBase64) return false;
  try {
    const saltBytes = Buffer.from(saltBase64, 'base64');
    const expected = Buffer.from(expectedHashBase64, 'base64');
    const actual = crypto.pbkdf2Sync(String(password), saltBytes, PBKDF2_ITERATIONS, expected.length, 'sha256');
    return actual.length === expected.length && crypto.timingSafeEqual(actual, expected);
  } catch {
    return false;
  }
}

function deriveSealKey(secretMaterial) {
  const material = String(
    secretMaterial ||
      process.env.APZZ_KEY_ENCRYPTION_SECRET ||
      process.env.APZZ_ADMIN_API_TOKEN ||
      'apzz-default-key-seal'
  );
  return crypto.createHash('sha256').update(`APZZ-AES256-GCM-V1:${material}`, 'utf8').digest();
}

function sealSecretText(plaintext, secretMaterial) {
  const key = deriveSealKey(secretMaterial);
  const iv = crypto.randomBytes(12);
  const cipher = crypto.createCipheriv('aes-256-gcm', key, iv);
  const encrypted = Buffer.concat([cipher.update(String(plaintext), 'utf8'), cipher.final()]);
  const tag = cipher.getAuthTag();
  return `${iv.toString('base64')}.${tag.toString('base64')}.${encrypted.toString('base64')}`;
}

function unsealSecretText(sealed, secretMaterial) {
  if (!sealed || !sealed.includes('.')) return '';
  try {
    const [ivB64, tagB64, dataB64] = sealed.split('.');
    const key = deriveSealKey(secretMaterial);
    const decipher = crypto.createDecipheriv('aes-256-gcm', key, Buffer.from(ivB64, 'base64'));
    decipher.setAuthTag(Buffer.from(tagB64, 'base64'));
    const decrypted = Buffer.concat([decipher.update(Buffer.from(dataB64, 'base64')), decipher.final()]);
    return decrypted.toString('utf8');
  } catch {
    return '';
  }
}

function canonicalizeLicensePayload(payload) {
  const ordered = {
    LicenseId: payload.LicenseId,
    LicenseKey: payload.LicenseKey,
    CustomerIdentifier: payload.CustomerIdentifier,
    DeviceFingerprint: payload.DeviceFingerprint,
    IssuedAtUtc: payload.IssuedAtUtc,
    ExpiresAtUtc: payload.ExpiresAtUtc ?? null,
    SubscriptionType: payload.SubscriptionType,
    Status: payload.Status,
    IssuedByAdminId: payload.IssuedByAdminId,
    IssuerKeyThumbprint: payload.IssuerKeyThumbprint
  };
  return JSON.stringify(ordered);
}

function signLicensePayload(payload, keys) {
  const enriched = {
    ...payload,
    IssuerKeyThumbprint: keys.thumbprint
  };
  const canonicalJson = canonicalizeLicensePayload(enriched);
  const signatureBase64 = crypto
    .sign('sha256', Buffer.from(canonicalJson, 'utf8'), {
      key: keys.privateKeyPem,
      dsaEncoding: 'ieee-p1363'
    })
    .toString('base64');

  return {
    Payload: enriched,
    CanonicalPayloadJson: canonicalJson,
    SignatureBase64: signatureBase64
  };
}

function verifySignedDocument(doc, publicKeyPem) {
  if (!doc || !doc.Payload || !doc.SignatureBase64) return false;
  const canonical = doc.CanonicalPayloadJson || canonicalizeLicensePayload(doc.Payload);
  return crypto.verify(
    'sha256',
    Buffer.from(canonical, 'utf8'),
    {
      key: publicKeyPem,
      dsaEncoding: 'ieee-p1363'
    },
    Buffer.from(doc.SignatureBase64, 'base64')
  );
}

module.exports = {
  loadOrProvisionSigningKeys,
  computeThumbprint,
  sha256Hex,
  hashPassword,
  verifyPassword,
  sealSecretText,
  unsealSecretText,
  canonicalizeLicensePayload,
  signLicensePayload,
  verifySignedDocument
};
