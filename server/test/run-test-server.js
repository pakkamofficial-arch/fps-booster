const path = require('node:path');
require('dotenv').config({ path: path.resolve(__dirname, '..', '.env'), quiet: true });
const http = require('node:http');
const { createApp } = require('../src/app');
const { sanitizeDatabaseError } = require('../src/db');

async function main() {
  const databaseUrl = process.env.DATABASE_URL;
  if (!databaseUrl) {
    throw new Error('DATABASE_URL must be configured to run the PostgreSQL test server.');
  }

  const runtime = await createApp({
    databaseUrl,
    adminToken: process.env.APZZ_ADMIN_API_TOKEN || 'test-admin-token-apzz-2026-secure',
    rateLimitMax: 500
  });

  const port = Number(process.env.PORT || 0);
  const host = process.env.HOST || '127.0.0.1';
  const server = http.createServer(runtime.app);

  server.listen(port, host, () => {
    const addr = server.address();
    console.log(`[APZZ Test Server] Listening on http://${host}:${addr.port} (PostgreSQL=${runtime.dbName})`);
  });

  const shutdown = async () => {
    try { server.close(); } catch {}
    try { await runtime.close(); } catch {}
    process.exit(0);
  };

  process.on('SIGINT', shutdown);
  process.on('SIGTERM', shutdown);
}

main().catch((err) => {
  console.error(err?.diagnosticSummary || sanitizeDatabaseError(err));
  process.exit(1);
});
