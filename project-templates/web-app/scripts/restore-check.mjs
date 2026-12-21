import { randomBytes } from 'node:crypto';
import { execFile } from 'node:child_process';
import { readdir } from 'node:fs/promises';
import { resolve } from 'node:path';
import { promisify } from 'node:util';
import pg from 'pg';
import { databaseUrl } from '../db.mjs';

const run = promisify(execFile);
const identifier = value => '"' + value.replaceAll('"', '""') + '"';

async function tableCounts(client) {
  await client.query('BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY');
  try {
    const { rows } = await client.query(`
      SELECT n.nspname AS schema, c.relname AS name
      FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
      WHERE c.relkind IN ('r', 'p') AND left(n.nspname, 3) <> 'pg_'
        AND n.nspname <> 'information_schema'
      ORDER BY n.nspname, c.relname
    `);
    const counts = new Map();
    for (const { schema, name } of rows) {
      const table = identifier(schema) + '.' + identifier(name);
      const result = await client.query(`SELECT count(*)::text AS count FROM ${table}`);
      counts.set(table, result.rows[0].count);
    }
    await client.query('COMMIT');
    return counts;
  } catch (error) {
    await client.query('ROLLBACK');
    throw error;
  }
}

async function latestBackup(directory) {
  const entries = await readdir(directory, { withFileTypes: true });
  const names = entries.filter(entry => entry.isFile() && /^\d{8}T\d{6}Z-(scheduled|manual|pre-restore)\.dump$/.test(entry.name))
    .map(entry => entry.name).sort();
  if (!names.length) {
    console.error('No completed managed backup found.');
    throw new Error('Missing backup');
  }
  return resolve(directory, names.at(-1));
}

async function restoreCheck(connectionString, backup, restoreProgram) {
  const scratch = 'restore_check_' + randomBytes(12).toString('hex');
  const source = new pg.Client({ connectionString, connectionTimeoutMillis: 5000, statement_timeout: 600000 });
  await source.connect();
  try {
    await source.query(`CREATE DATABASE ${identifier(scratch)} TEMPLATE template0`);
    try {
      const scratchUrl = new URL(connectionString);
      scratchUrl.pathname = '/' + scratch;
      const restoredConnection = scratchUrl.toString();
      const password = decodeURIComponent(scratchUrl.password);
      scratchUrl.password = '';
      await run(restoreProgram, ['--exit-on-error', '--single-transaction', '--no-owner', '--no-acl',
        '--dbname', scratchUrl.toString(), backup], {
        env: { ...process.env, PGPASSWORD: password }, timeout: 600000,
      });
      const restored = new pg.Client({ connectionString: restoredConnection, connectionTimeoutMillis: 5000, statement_timeout: 600000 });
      await restored.connect();
      try {
        const liveCounts = await tableCounts(source);
        const restoredCounts = await tableCounts(restored);
        const tables = [...new Set([...liveCounts.keys(), ...restoredCounts.keys()])].sort();
        let same = true;
        for (const table of tables) {
          const live = liveCounts.get(table) ?? 'missing';
          const copy = restoredCounts.get(table) ?? 'missing';
          console.log(`${table}: live=${live} restored=${copy}`);
          if (live !== copy) same = false;
        }
        return same;
      } finally {
        await restored.end();
      }
    } finally {
      await source.query(`DROP DATABASE ${identifier(scratch)} WITH (FORCE)`);
    }
  } finally {
    await source.end();
  }
}

try {
  const directory = process.argv[2];
  if (!directory) {
    console.error('Usage: node scripts/restore-check.mjs BACKUP_DIRECTORY');
    throw new Error('Missing backup directory');
  }
  const backup = await latestBackup(directory);
  console.log('Checking backup ' + backup);
  const same = await restoreCheck(await databaseUrl(), backup, process.env.PG_RESTORE ?? 'pg_restore');
  console.log(same ? 'Row counts match.' : 'Row counts differ.');
  process.exitCode = same ? 0 : 1;
} catch (error) {
  // Child-process errors can include connection details. Report only the kind.
  console.error('Restore check failed: ' + (error.name ?? 'Error'));
  process.exitCode = 1;
}
