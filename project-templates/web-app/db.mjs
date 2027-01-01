import { readFile, readdir } from 'node:fs/promises';
import pg from 'pg';

export async function databaseUrl(env = process.env) {
  if (!env.DATABASE_URL_FILE) throw new Error('DATABASE_URL_FILE is required');
  const value = (await readFile(env.DATABASE_URL_FILE, 'utf8')).trim();
  if (!/^postgres(?:ql)?:\/\//.test(value)) throw new Error('Invalid database connection file');
  return value;
}

export function databasePool(connectionString) {
  return new pg.Pool({ connectionString, max: 10, connectionTimeoutMillis: 3000, statement_timeout: 5000 });
}

export async function loadMigrations(directory = new URL('./migrations/', import.meta.url)) {
  const names = (await readdir(directory)).filter(name => name.endsWith('.sql')).sort();
  const versions = new Set();
  const migrations = [];
  for (const name of names) {
    if (!/^\d{4}_[a-z0-9_]+\.sql$/.test(name) || versions.has(name.slice(0, 4))) {
      throw new Error('Migration filenames must have unique four-digit versions');
    }
    versions.add(name.slice(0, 4));
    migrations.push({ name, sql: await readFile(new URL(name, directory), 'utf8') });
  }
  return migrations;
}

export async function migrate(pool, migrations) {
  const client = await pool.connect();
  try {
    await client.query('BEGIN');
    // Both candidate and previous revisions can reach the same database.
    // Serialize migration startup across processes.
    await client.query('SELECT pg_advisory_xact_lock(4173001)');
    await client.query('CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())');
    const applied = new Set((await client.query('SELECT name FROM schema_migrations')).rows.map(row => row.name));
    for (const { name, sql } of migrations) {
      if (applied.has(name)) continue;
      await client.query(sql);
      await client.query('INSERT INTO schema_migrations(name) VALUES ($1)', [name]);
    }
    await client.query('COMMIT');
  } catch (error) {
    await client.query('ROLLBACK');
    throw error;
  } finally {
    client.release();
  }
}

export async function isReady(pool, migrations) {
  try {
    const { rows } = await pool.query('SELECT name FROM schema_migrations');
    const applied = new Set(rows.map(row => row.name));
    return migrations.every(({ name }) => applied.has(name));
  } catch {
    return false;
  }
}
