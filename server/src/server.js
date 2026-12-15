const path = require('node:path');
require('dotenv').config({ path: path.resolve(__dirname, '..', '.env'), quiet: true });
const fs = require('node:fs');
const http = require('node:http');
const https = require('node:https');
const crypto = require('node:crypto');
const { createApp } = require('./app');
const { sanitizeDatabaseError } = require('./db');

async function startServer() {
  const dataDir = process.env.APZZ_DATA_DIR || path.join(__dirname, '..', 'data');
  let adminToken = process.env.APZZ_ADMIN_API_TOKEN || '';

  if (!adminToken) {
    const tokenFile = path.join(dataDir, 'keys', 'admin-api-token.secret');
    fs.mkdirSync(path.dirname(tokenFile), { recursive: true });
    if (fs.existsSync(tokenFile)) {
      adminToken = fs.readFileSync(tokenFile, 'utf8').trim();
    } else {
      adminToken = crypto.randomBytes(32).toString('hex');
      fs.writeFileSync(tokenFile, adminToken, { mode: 0o600 });
      console.log(`[APZZ Licensing] Generated initial local admin API token at ${tokenFile}`);
    }
  }

  const runtime = await createApp({ dataDir, adminToken });
  const { app, keys, dbName, close } = runtime;

  const port = Number(process.env.PORT || 3000);
  const host = process.env.HOST || '0.0.0.0';
  const certPath = process.env.SSL_CERT_PATH;
  const keyPath = process.env.SSL_KEY_PATH;

  let server;
  if (certPath && keyPath && fs.existsSync(certPath) && fs.existsSync(keyPath)) {
    server = https.createServer(
      {
        cert: fs.readFileSync(certPath),
        key: fs.readFileSync(keyPath)
      },
      app
    );
    server.listen(port, host, () => {
      console.log(`[APZZ Licensing] HTTPS API listening on https://${host}:${port} | PostgreSQL=${dbName} | Key=${keys.thumbprint}`);
    });
  } else {
    server = http.createServer(app);
    server.listen(port, host, () => {
      console.log(`[APZZ Licensing] API listening on http://${host}:${port} | PostgreSQL=${dbName} | Key=${keys.thumbprint}`);
    });
  }

  const shutdown = async () => {
    try {
      if (server) {
        await new Promise((resolve) => server.close(resolve));
      }
      await close();
    } catch {
      // ignore
    }
    process.exit(0);
  };

  process.on('SIGINT', shutdown);
  process.on('SIGTERM', shutdown);
}

startServer().catch((err) => {
  console.error('[APZZ Licensing] Startup failed:');
  if (err?.diagnosticSummary) {
    console.error(err.diagnosticSummary);
  } else {
    console.error(sanitizeDatabaseError(err));
  }
  process.exit(1);
});
