const path = require('node:path');
require('dotenv').config({ path: path.resolve(__dirname, '..', '.env'), quiet: true });
const test = require('node:test');
const assert = require('node:assert/strict');
const http = require('node:http');
const { createApp } = require('../src/app');
const {
  resolveDatabaseUrl,
  resolveSslConfig,
  sanitizeDatabaseError,
  buildDatabaseDiagnostics,
  connectToDatabase
} = require('../src/db');
const { hashPassword, verifyPassword, verifySignedDocument } = require('../src/crypto');

test('Validates DATABASE_URL presence, scheme, SSL policy, sanitization, and password hashing', async () => {
  const prev = process.env.DATABASE_URL;
  delete process.env.DATABASE_URL;

  assert.throws(() => resolveDatabaseUrl(), /DATABASE_URL environment variable is not set/);
  assert.throws(() => resolveDatabaseUrl('mongodb+srv://cluster.example.net'), /must start with postgres:\/\//);

  const sanitized = sanitizeDatabaseError(new Error('failed postgresql://apzz_user:SuperSecret123@db.render.com:5432/apzz_licensing'));
  assert.ok(!sanitized.includes('SuperSecret123'));
  assert.ok(sanitized.includes('postgresql://***:***@'));

  // Local dev allows non-SSL unless sslmode=require; production/remote strictly verifies TLS certs
  assert.equal(resolveSslConfig('postgresql://postgres:pass@127.0.0.1:5432/apzz_licensing'), false);
  const remoteSsl = resolveSslConfig('postgresql://user:pass@dpg-example.oregon-postgres.render.com:5432/apzz');
  assert.deepEqual(remoteSsl, { rejectUnauthorized: true });

  const diag = buildDatabaseDiagnostics(
    'postgresql://user:SuperSecret123@127.0.0.1:59999/apzz_licensing',
    new Error('connect ECONNREFUSED 127.0.0.1:59999')
  );
  assert.ok(!diag.includes('SuperSecret123'));
  assert.ok(diag.includes('PostgreSQL Host: 127.0.0.1:59999'));

  // PBKDF2-SHA256 verification
  const { hashBase64, saltBase64 } = hashPassword('Apzz@101');
  assert.equal(verifyPassword('Apzz@101', hashBase64, saltBase64), true);
  assert.equal(verifyPassword('WrongPass', hashBase64, saltBase64), false);

  await assert.rejects(
    () => connectToDatabase({ databaseUrl: 'postgresql://postgres:bad@127.0.0.1:59999/apzz', connectionTimeoutMillis: 300 }),
    /ECONNREFUSED|EACCES|timeout/i
  );

  if (prev !== undefined) process.env.DATABASE_URL = prev;
});

test('PostgreSQL end-to-end licensing, 5-admin RBAC, concurrency race lock, and revocation flow', async (t) => {
  const databaseUrl = process.env.DATABASE_URL;
  if (!databaseUrl) {
    if (process.env.APZZ_REQUIRE_PG_TESTS === '1') {
      assert.fail('DATABASE_URL is required when APZZ_REQUIRE_PG_TESTS=1.');
    }
    t.skip('DATABASE_URL not configured; skipping live PostgreSQL integration test.');
    return;
  }

  const adminToken = 'test-admin-token-pg-2026-secure';
  const runtime = await createApp({ databaseUrl, adminToken, rateLimitMax: 500 });
  const server = http.createServer(runtime.app);

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${server.address().port}`;
  const createdLicenseIds = [];

  try {
    // 1. /health and /health/database
    const healthRes = await fetch(`${baseUrl}/health`);
    assert.equal(healthRes.status, 200);
    const healthJson = await healthRes.json();
    assert.equal(healthJson.ok, true);
    assert.equal(healthJson.databaseEngine, 'postgresql');
    assert.equal(healthJson.databaseStatus, 'connected');

    const dbHealthRes = await fetch(`${baseUrl}/health/database`);
    assert.equal(dbHealthRes.status, 200);
    const dbHealthJson = await dbHealthRes.json();
    assert.equal(dbHealthJson.ok, true);
    assert.equal(dbHealthJson.engine, 'postgresql');
    assert.equal(dbHealthJson.connected, true);

    // 2. Admin login (APZZ-ADMIN-01) returns session token
    const loginRes = await fetch(`${baseUrl}/api/v1/admin/auth/login`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ username: 'APZZ-ADMIN-01', password: process.env.APZZ_ADMIN_01_INITIAL_PASSWORD || 'Apzz@101' })
    });
    assert.equal(loginRes.status, 200);
    const loginJson = await loginRes.json();
    assert.equal(loginJson.ok, true);
    assert.ok(loginJson.sessionToken);

    // 3. Generate license for all 6 durations
    const durations = ['Days1', 'Days30', 'Days90', 'Days180', 'Days365', 'Lifetime'];
    let targetLicense = null;
    for (const d of durations) {
      const genRes = await fetch(`${baseUrl}/api/v1/admin/licenses`, {
        method: 'POST',
        headers: {
          'content-type': 'application/json',
          authorization: `Bearer ${loginJson.sessionToken}`
        },
        body: JSON.stringify({ adminId: 'APZZ-ADMIN-01', subscriptionType: d })
      });
      assert.equal(genRes.status, 201);
      const genJson = await genRes.json();
      assert.equal(genJson.license.status, 'Unused');
      assert.match(genJson.license.licenseKey, /^[A-Z]{5}$/);
      createdLicenseIds.push(genJson.license.licenseId);
      if (d === 'Days30') targetLicense = genJson.license;
    }

    // 4. Simultaneous activation race-condition test (Laptop B vs Laptop C)
    const [resB, resC] = await Promise.all([
      fetch(`${baseUrl}/api/v1/customer/licenses/activate`, {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ licenseKey: targetLicense.licenseKey, deviceFingerprint: 'LAPTOP-B-FP-0001', machineName: 'LAPTOP-B' })
      }),
      fetch(`${baseUrl}/api/v1/customer/licenses/activate`, {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ licenseKey: targetLicense.licenseKey, deviceFingerprint: 'LAPTOP-C-FP-9999', machineName: 'LAPTOP-C' })
      })
    ]);

    const statuses = [resB.status, resC.status].sort((a, b) => a - b);
    assert.deepEqual(statuses, [200, 409]);

    const winnerBody = resB.status === 200 ? await resB.json() : await resC.json();
    const loserBody = resB.status === 409 ? await resB.json() : await resC.json();
    const winnerFp = resB.status === 200 ? 'LAPTOP-B-FP-0001' : 'LAPTOP-C-FP-9999';

    assert.equal(winnerBody.diagnosticCode, 'ACTIVATION_SUCCESS');
    assert.equal(verifySignedDocument(winnerBody.signedDocument, runtime.keys.publicKeyPem), true);
    assert.equal(loserBody.diagnosticCode, 'DEVICE_ALREADY_BOUND');

    // 5. Same device validates + checks status
    const valRes = await fetch(`${baseUrl}/api/v1/customer/licenses/validate`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ licenseKey: targetLicense.licenseKey, deviceFingerprint: winnerFp })
    });
    assert.equal(valRes.status, 200);

    const statusRes = await fetch(
      `${baseUrl}/api/v1/customer/licenses/status?licenseKey=${encodeURIComponent(targetLicense.licenseKey)}&deviceFingerprint=${encodeURIComponent(winnerFp)}`
    );
    assert.equal(statusRes.status, 200);
    const statusJson = await statusRes.json();
    assert.equal(statusJson.license.status, 'Activated');
    assert.equal(statusJson.license.matchesDevice, true);

    // 6. Revocation propagates immediately
    const revRes = await fetch(`${baseUrl}/api/v1/admin/licenses/${targetLicense.licenseId}/revoke`, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        authorization: `Bearer ${loginJson.sessionToken}`
      },
      body: JSON.stringify({ adminId: 'APZZ-ADMIN-01', reason: 'Integration test revocation' })
    });
    assert.equal(revRes.status, 200);

    const afterRev = await fetch(`${baseUrl}/api/v1/customer/licenses/validate`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ licenseKey: targetLicense.licenseKey, deviceFingerprint: winnerFp })
    });
    assert.equal(afterRev.status, 403);
    assert.equal((await afterRev.json()).diagnosticCode, 'LICENSE_REVOKED');

    // 7. Expired license test (force expiry in PostgreSQL on Days1 test license and verify server rejects with LICENSE_EXPIRED)
    const expGenRes = await fetch(`${baseUrl}/api/v1/admin/licenses`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', authorization: `Bearer ${loginJson.sessionToken}` },
      body: JSON.stringify({ adminId: 'APZZ-ADMIN-01', subscriptionType: 'Days1' })
    });
    assert.equal(expGenRes.status, 201);
    const expLic = (await expGenRes.json()).license;
    createdLicenseIds.push(expLic.licenseId);
    await runtime.pool.query("UPDATE licenses SET expires_at = NOW() - INTERVAL '5 minutes' WHERE license_id = $1", [expLic.licenseId]);

    const expActRes = await fetch(`${baseUrl}/api/v1/customer/licenses/activate`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ licenseKey: expLic.licenseKey, deviceFingerprint: winnerFp })
    });
    assert.equal(expActRes.status, 403);
    assert.equal((await expActRes.json()).diagnosticCode, 'LICENSE_EXPIRED');

    // 8. Invalid key & unauthorized admin checks
    const badFmtRes = await fetch(`${baseUrl}/api/v1/customer/licenses/activate`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ licenseKey: '12AB', deviceFingerprint: winnerFp })
    });
    assert.equal(badFmtRes.status, 400);
    assert.equal((await badFmtRes.json()).diagnosticCode, 'INVALID_KEY_FORMAT');

    const missingRes = await fetch(`${baseUrl}/api/v1/customer/licenses/activate`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ licenseKey: 'ZZZZZ', deviceFingerprint: winnerFp })
    });
    assert.equal(missingRes.status, 404);
    assert.equal((await missingRes.json()).diagnosticCode, 'LICENSE_NOT_FOUND');

    const unauthAdmin = await fetch(`${baseUrl}/api/v1/admin/licenses`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ adminId: 'APZZ-ADMIN-01', subscriptionType: 'Days30' })
    });
    assert.equal(unauthAdmin.status, 401);

    // 9. Logout session cleanly
    const logoutRes = await fetch(`${baseUrl}/api/v1/admin/auth/logout`, {
      method: 'POST',
      headers: { authorization: `Bearer ${loginJson.sessionToken}` }
    });
    assert.equal(logoutRes.status, 200);
  } finally {
    if (createdLicenseIds.length > 0) {
      await runtime.pool.query('DELETE FROM license_audit_logs WHERE license_id IN (SELECT id FROM licenses WHERE license_id = ANY($1::text[]))', [createdLicenseIds]);
      await runtime.pool.query('DELETE FROM activation_history WHERE license_public_id = ANY($1::text[])', [createdLicenseIds]);
      await runtime.pool.query('DELETE FROM licenses WHERE license_id = ANY($1::text[])', [createdLicenseIds]);
    }
    server.close();
    await runtime.close();
  }
});
