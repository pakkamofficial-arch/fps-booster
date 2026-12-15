const fs = require('node:fs');
const { Pool } = require('pg');

const LOCAL_HOSTS = new Set(['localhost', '127.0.0.1', '::1']);

function resolveDatabaseUrl(explicitUrl) {
  const url = String(explicitUrl ?? process.env.DATABASE_URL ?? '').trim();
  if (!url) {
    throw new Error(
      'DATABASE_URL environment variable is not set. Configure your PostgreSQL connection string in .env or Render Environment Variables.'
    );
  }
  if (!url.startsWith('postgres://') && !url.startsWith('postgresql://')) {
    throw new Error('DATABASE_URL must start with postgres:// or postgresql://');
  }

  let parsed;
  try {
    parsed = new URL(url);
  } catch (err) {
    throw new Error(
      `DATABASE_URL is malformed (${err.message}). Percent-encode reserved password characters (@, :, /, ?, #, %, [ or ]) with encodeURIComponent().`
    );
  }

  if (!parsed.hostname) {
    throw new Error('DATABASE_URL must include a PostgreSQL hostname.');
  }

  return url;
}

function sanitizeDatabaseError(err) {
  const msg = String(err?.message ?? err ?? 'Unknown PostgreSQL error');
  return msg
    .replace(/postgres(?:ql)?:\/\/[^@\s]+@/gi, 'postgresql://***:***@')
    .replace(/(password\s*=\s*)([^\s;]+)/gi, '$1***');
}

function getSafeDatabaseSummary(url) {
  try {
    const parsed = new URL(url);
    const dbName = (parsed.pathname || '').replace(/^\/+/, '') || 'postgres';
    const sslMode = parsed.searchParams.get('sslmode') || '';
    return {
      protocol: parsed.protocol,
      host: parsed.hostname,
      port: parsed.port || '5432',
      dbName,
      sslMode,
      isLocal: LOCAL_HOSTS.has(parsed.hostname.toLowerCase())
    };
  } catch {
    return {
      protocol: 'invalid',
      host: 'unknown',
      port: '5432',
      dbName: 'unknown',
      sslMode: '',
      isLocal: false
    };
  }
}

function resolveSslConfig(url) {
  const summary = getSafeDatabaseSummary(url);
  const sslMode = (summary.sslMode || process.env.PGSSLMODE || '').trim().toLowerCase();

  if (sslMode === 'disable') {
    return false;
  }

  // Local PostgreSQL development without explicit sslmode=require
  if (summary.isLocal && !['require', 'verify-ca', 'verify-full'].includes(sslMode)) {
    return false;
  }

  // Production / hosted PostgreSQL: strictly verify TLS certificates (never rejectUnauthorized: false)
  if (process.env.NODE_ENV === 'production' || !summary.isLocal || ['require', 'verify-ca', 'verify-full'].includes(sslMode)) {
    const caPath = process.env.PGSSLROOTCERT;
    if (caPath && fs.existsSync(caPath)) {
      return {
        rejectUnauthorized: true,
        ca: fs.readFileSync(caPath, 'utf8')
      };
    }
    return {
      rejectUnauthorized: true
    };
  }

  return false;
}

function buildDatabaseDiagnostics(url, err) {
  const safeErr = sanitizeDatabaseError(err);
  const summary = getSafeDatabaseSummary(url);
  const sslEnabled = resolveSslConfig(url) !== false;
  const lines = [
    `PostgreSQL Host: ${summary.host}:${summary.port} | Database: ${summary.dbName} | SSL: ${sslEnabled ? 'verified' : 'disabled (local)'} | Node: ${process.version}`,
    `Root Error: ${safeErr}`
  ];

  if (/ECONNREFUSED|ENOTFOUND|ETIMEDOUT|timeout/i.test(safeErr)) {
    lines.push(
      'Diagnosis: Cannot reach the PostgreSQL server.',
      'Action Required:',
      '  1. Ensure PostgreSQL is running (local service on port 5432 or hosted Render/Neon/Supabase instance).',
      '  2. Verify DATABASE_URL host, port, and database name in server/.env or Render Environment Variables.'
    );
  } else if (/28P01|password authentication failed/i.test(safeErr)) {
    lines.push(
      'Diagnosis: PostgreSQL authentication failed. Verify username/password in DATABASE_URL and percent-encode special characters.'
    );
  } else if (/3D000|does not exist/i.test(safeErr)) {
    lines.push(
      `Diagnosis: Target database '${summary.dbName}' does not exist on PostgreSQL server. Create the database first or update DATABASE_URL.`
    );
  } else if (/certificate|self-signed|SSL|TLS/i.test(safeErr)) {
    lines.push(
      'Diagnosis: PostgreSQL TLS certificate verification failed. Provide PGSSLROOTCERT if your provider uses a custom CA, or use sslmode=disable only for local loopback.'
    );
  }

  return lines.join('\n');
}

function createPool(options = {}) {
  const databaseUrl = resolveDatabaseUrl(options.databaseUrl);
  const ssl = options.ssl !== undefined ? options.ssl : resolveSslConfig(databaseUrl);

  const pool = new Pool({
    connectionString: databaseUrl,
    ssl,
    max: Number(options.max ?? process.env.PGPOOL_MAX ?? 20),
    idleTimeoutMillis: Number(options.idleTimeoutMillis ?? 30000),
    connectionTimeoutMillis: Number(options.connectionTimeoutMillis ?? 20000),
    keepAlive: true,
    application_name: 'apzz-licensing-server'
  });

  pool.on('error', (err) => {
    console.error('[APZZ Licensing] Unexpected PostgreSQL pool error:', sanitizeDatabaseError(err));
  });

  return { pool, databaseUrl, summary: getSafeDatabaseSummary(databaseUrl), sslEnabled: ssl !== false };
}

async function connectToDatabase(options = {}) {
  const { pool, databaseUrl, summary, sslEnabled } = createPool(options);
  try {
    const res = await pool.query("SELECT current_database() AS db_name, NOW() AT TIME ZONE 'UTC' AS server_utc");
    const dbName = res.rows[0]?.db_name || summary.dbName;
    return { pool, databaseUrl, dbName, summary, sslEnabled };
  } catch (err) {
    try { await pool.end(); } catch {}
    err.diagnosticSummary = buildDatabaseDiagnostics(databaseUrl, err);
    throw err;
  }
}

async function pingDatabase(pool) {
  const started = Date.now();
  try {
    if (!pool) {
      return { connected: false, error: 'Database pool not initialized' };
    }
    const res = await pool.query("SELECT current_database() AS db_name, NOW() AT TIME ZONE 'UTC' AS server_utc");
    return {
      connected: true,
      database: res.rows[0]?.db_name || '',
      latencyMs: Date.now() - started,
      serverUtc: res.rows[0]?.server_utc ? new Date(res.rows[0].server_utc).toISOString() : new Date().toISOString()
    };
  } catch (err) {
    return {
      connected: false,
      database: '',
      latencyMs: Date.now() - started,
      error: sanitizeDatabaseError(err)
    };
  }
}

module.exports = {
  resolveDatabaseUrl,
  resolveSslConfig,
  sanitizeDatabaseError,
  getSafeDatabaseSummary,
  buildDatabaseDiagnostics,
  createPool,
  connectToDatabase,
  pingDatabase
};
