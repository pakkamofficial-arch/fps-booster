const path = require('node:path');
require('dotenv').config({ path: path.resolve(__dirname, '..', '.env'), quiet: true });
const fs = require('node:fs');
const { connectToDatabase, sanitizeDatabaseError } = require('./db');

const MIGRATION_LOCK_KEY = 8443001;

async function runMigrations(pool) {
  const migrationsDir = path.join(__dirname, 'migrations');
  const files = fs
    .readdirSync(migrationsDir)
    .filter((f) => /^\d+_.*\.sql$/i.test(f))
    .sort();

  const client = await pool.connect();
  const appliedNow = [];

  try {
    await client.query('SELECT pg_advisory_lock($1)', [MIGRATION_LOCK_KEY]);

    await client.query(`
      CREATE TABLE IF NOT EXISTS schema_migrations (
        version INTEGER PRIMARY KEY,
        name TEXT NOT NULL,
        applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
      );
    `);

    const existingRes = await client.query('SELECT version FROM schema_migrations');
    const appliedSet = new Set(existingRes.rows.map((r) => Number(r.version)));

    for (const file of files) {
      const match = file.match(/^(\d+)_(.+)\.sql$/i);
      if (!match) continue;
      const version = Number(match[1]);
      const name = match[2];
      if (appliedSet.has(version)) continue;

      const sql = fs.readFileSync(path.join(migrationsDir, file), 'utf8');
      await client.query('BEGIN');
      try {
        await client.query(sql);
        await client.query(
          'INSERT INTO schema_migrations (version, name, applied_at) VALUES ($1, $2, NOW())',
          [version, name]
        );
        await client.query('COMMIT');
        appliedNow.push({ version, name });
      } catch (err) {
        await client.query('ROLLBACK');
        throw err;
      }
    }

    const finalRes = await client.query('SELECT version, name, applied_at FROM schema_migrations ORDER BY version ASC');
    return {
      appliedNow,
      allApplied: finalRes.rows
    };
  } finally {
    try {
      await client.query('SELECT pg_advisory_unlock($1)', [MIGRATION_LOCK_KEY]);
    } catch {}
    client.release();
  }
}

if (require.main === module) {
  (async () => {
    const { pool, dbName } = await connectToDatabase();
    try {
      const result = await runMigrations(pool);
      console.log(`[APZZ Licensing] PostgreSQL migrations verified on database '${dbName}'.`);
      if (result.appliedNow.length > 0) {
        console.log(`[APZZ Licensing] Applied ${result.appliedNow.length} new migration(s): ${result.appliedNow.map((m) => `${m.version}_${m.name}`).join(', ')}`);
      } else {
        console.log(`[APZZ Licensing] Schema up to date (${result.allApplied.length} migration(s) recorded).`);
      }
    } finally {
      await pool.end();
    }
  })().catch((err) => {
    console.error('[APZZ Licensing] Migration failed:');
    console.error(err?.diagnosticSummary || sanitizeDatabaseError(err));
    process.exit(1);
  });
}

module.exports = { runMigrations };
