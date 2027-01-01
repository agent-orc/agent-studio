import assert from 'node:assert/strict';
import { after, before, test } from 'node:test';
import { spawn, execFile } from 'node:child_process';
import { once } from 'node:events';
import http from 'node:http';
import vm from 'node:vm';
import { mkdtemp, readdir, rm, symlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { promisify } from 'node:util';
import { binPath, createEphemeralCluster, pgHome } from '@serve-tools/postgres';
import { databasePool, loadMigrations, migrate } from '../db.mjs';

const run = promisify(execFile);
const cwd = new URL('../', import.meta.url);
let cluster, directory, urlFile, connectionString, pool, app, base;

async function startApp() {
  app = spawn(process.execPath, ['server.mjs'], {
    cwd, env: { ...process.env, PORT: '0', DATABASE_URL_FILE: urlFile, TRUST_EDGE_PROXY: 'true' },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  const port = await new Promise((resolve, reject) => {
    let output = '';
    app.stdout.on('data', chunk => {
      output += chunk;
      const line = output.split('\n').find(line => line.includes('Service started'));
      if (line) resolve(JSON.parse(line).port);
    });
    let diagnostics = '';
    app.stderr.on('data', chunk => {
      diagnostics += chunk;
      process.stderr.write(chunk);
    });
    app.once('exit', code => reject(new Error('Service exited before listening: ' + code + '\n' + diagnostics)));
    app.once('error', reject);
  });
  base = 'http://127.0.0.1:' + port;
}

async function stopApp() {
  if (app && app.exitCode === null && app.signalCode === null) {
    const exited = once(app, 'exit');
    app.kill('SIGTERM');
    await exited;
  }
}

before(async () => {
  // npm tarballs omit library symlinks. Recreate the libpq soname for the
  // Linux test distribution before the PostgreSQL tools run.
  if (process.platform === 'linux') {
    const lib = join(pgHome(), 'lib');
    const filename = (await readdir(lib)).find(name => /^libpq\.so\.5\.\d+$/.test(name));
    if (filename) {
      await symlink(filename, join(lib, 'libpq.so.5')).catch(error => {
        if (error.code !== 'EEXIST') throw error;
      });
    }
  }
  directory = await mkdtemp(join(tmpdir(), 'web-app-tests-'));
  cluster = await createEphemeralCluster({ user: 'app_test' });
  const { host, port, user, password, database } = cluster.connection;
  const url = new URL('postgresql://localhost/' + database);
  url.username = user;
  if (password) url.password = password;
  if (port) url.port = String(port);
  if (host.startsWith('/')) url.searchParams.set('host', host);
  else url.hostname = host;
  connectionString = url.toString();
  urlFile = join(directory, 'connection');
  await writeFile(urlFile, connectionString, { mode: 0o600 });
  pool = databasePool(connectionString);
  await startApp();
}, { timeout: 120000 });

after(async () => {
  try {
    await stopApp();
    await pool?.end();
  } finally {
    await cluster?.stop();
    if (directory) await rm(directory, { recursive: true, force: true });
  }
});

const account = { username: 'Alice', password: 'correct horse battery staple' };
function post(path, body, { client = '192.0.2.1', cookie, origin = base } = {}) {
  return fetch(base + path, { method: 'POST', headers: {
    origin, 'content-type': 'application/json', 'x-studio-client-ip': client, 'x-forwarded-for': '198.51.100.1',
    ...(cookie ? { cookie } : {}),
  }, body: JSON.stringify(body) });
}

test('normal startup applies migrations, reruns safely and reports readiness', async () => {
  const migrations = await loadMigrations();
  await Promise.all([migrate(pool, migrations), migrate(pool, migrations)]);
  const { rows } = await pool.query('SELECT name FROM schema_migrations');
  assert.deepEqual(rows.map(row => row.name), migrations.map(migration => migration.name));
  assert.equal((await fetch(base + '/healthz')).status, 200);
  assert.equal((await fetch(base + '/readyz')).status, 200);
  await assert.rejects(migrate(pool, [...migrations, { name: '0002_bad.sql', sql: 'CREATE TABLE failed_migration(id int); SELECT missing_column;' }]));
  assert.equal((await pool.query("SELECT to_regclass('failed_migration') AS name")).rows[0].name, null);
  await pool.query('DELETE FROM schema_migrations');
  try {
    assert.equal((await fetch(base + '/readyz')).status, 503);
    assert.equal((await fetch(base + '/healthz')).status, 200);
  } finally {
    await pool.query('INSERT INTO schema_migrations(name) VALUES ($1)', [migrations[0].name]);
  }
});

test('registration, login, persisted secure session and logout through HTTP', async () => {
  assert.equal((await post('/register', account)).status, 201);
  assert.equal((await post('/register', account)).status, 409);
  const { rows: [user] } = await pool.query('SELECT * FROM users');
  assert.match(user.password_hash, /^\$argon2id\$/);
  assert.equal(user.username, 'alice');
  const login = await post('/login', account);
  assert.equal(login.status, 200);
  const header = login.headers.get('set-cookie');
  assert.match(header, /^__Host-session=[a-zA-Z0-9_-]{43}; Path=\/; HttpOnly; Secure; SameSite=Lax; Max-Age=604800$/);
  const cookie = header.split(';')[0];
  const { rows: [session] } = await pool.query('SELECT token_hash FROM sessions');
  assert.equal(session.token_hash.length, 64);
  assert.ok(!header.includes(session.token_hash));
  await stopApp();
  await startApp();
  const current = () => fetch(base + '/session', { headers: { cookie } }).then(response => response.json());
  assert.deepEqual(await current(), { user: { username: 'alice' } });
  assert.equal((await post('/logout', {}, { cookie, origin: 'https://other.example' })).status, 403);
  assert.deepEqual(await current(), { user: { username: 'alice' } });
  const loggedOut = await post('/logout', {}, { cookie });
  assert.equal(loggedOut.status, 200);
  assert.match(loggedOut.headers.get('set-cookie'), /Max-Age=0$/);
  assert.deepEqual(await current(), { user: null });
});

test('unknown user and wrong password have the same response', async () => {
  const wrong = await post('/login', { ...account, password: 'wrong password' });
  const unknown = await post('/login', { username: 'nobody', password: 'wrong password' });
  assert.equal(wrong.status, 401);
  assert.equal(unknown.status, 401);
  assert.deepEqual(await wrong.json(), await unknown.json());
  assert.equal(wrong.headers.get('set-cookie'), null);
});

async function removeUsers(prefix) {
  await pool.query("DELETE FROM users WHERE username LIKE $1 || '%'", [prefix]);
}

test('people behind one address can all sign in, and one account can sign in repeatedly', async () => {
  const client = '192.0.2.40';
  try {
    for (let person = 0; person < 10; person++) {
      const member = { username: 'class' + person, password: 'class password ' + person };
      assert.equal((await post('/register', member, { client })).status, 201);
      assert.equal((await post('/login', member, { client })).status, 200);
    }
    for (let attempt = 0; attempt < 10; attempt++) {
      assert.equal((await post('/login', { username: 'class0', password: 'class password 0' }, { client })).status, 200);
    }
  } finally {
    await removeUsers('class');
  }
});

test('five failed sign-ins lock the account, not the address, for known and unknown names', async () => {
  const client = '192.0.2.41';
  const bob = { username: 'bob', password: 'bob password 1' };
  try {
    assert.equal((await post('/register', bob, { client: '192.0.2.42' })).status, 201);
    const answers = { bob: [], ghost: [] };
    for (const username of ['bob', 'ghost']) {
      for (let attempt = 0; attempt < 5; attempt++) {
        const response = await post('/login', { username, password: 'wrong password' }, { client });
        answers[username].push([response.status, await response.json()]);
      }
      const limited = await post('/login', { username, password: username === 'bob' ? bob.password : 'wrong password' }, { client });
      answers[username].push([limited.status, await limited.json()]);
      const retryAfter = Number(limited.headers.get('retry-after'));
      assert.ok(Number.isInteger(retryAfter) && retryAfter >= 1 && retryAfter <= 900, 'retry-after ' + retryAfter);
      assert.equal(limited.headers.get('set-cookie'), null);
    }
    assert.deepEqual(answers.bob.map(([status]) => status), [401, 401, 401, 401, 401, 429]);
    assert.deepEqual(answers.ghost, answers.bob);
    // The account limit holds on every address; another account on this address still signs in.
    assert.equal((await post('/login', bob, { client: '192.0.2.43' })).status, 429);
    assert.equal((await post('/login', account, { client })).status, 200);
    await stopApp();
    await startApp();
    assert.equal((await post('/login', { ...bob, username: 'BOB' }, { client: '192.0.2.44' })).status, 429);
    await pool.query("UPDATE login_attempts SET expires_at = now() - interval '1 second'");
    assert.equal((await post('/login', bob, { client })).status, 200);
  } finally {
    await removeUsers('bob');
  }
});

test('parallel wrong passwords for one account reach the password check at most five times', async () => {
  const carol = { username: 'carol', password: 'carol password 1' };
  try {
    assert.equal((await post('/register', carol, { client: '192.0.2.50' })).status, 201);
    const responses = await Promise.all(Array.from({ length: 20 }, (_, index) =>
      post('/login', { username: 'carol', password: 'wrong password' }, { client: '192.0.2.' + (60 + index) })));
    const statuses = responses.map(response => response.status).sort();
    assert.deepEqual(statuses, [...Array(5).fill(401), ...Array(15).fill(429)]);
    assert.equal((await post('/login', carol, { client: '192.0.2.50' })).status, 429);
  } finally {
    await removeUsers('carol');
  }
});

test('one address may fail 100 sign-ins and register 30 accounts in the window', async () => {
  const client = '192.0.2.90';
  const password = 'wrong password';
  try {
    for (let batch = 0; batch < 99; batch += 9) {
      const statuses = await Promise.all(Array.from({ length: 9 }, (_, index) =>
        post('/login', { username: 'guess' + (batch + index), password }, { client }).then(response => response.status)));
      assert.deepEqual(statuses, Array(9).fill(401));
    }
    // A success neither counts nor resets the failures of the address.
    assert.equal((await post('/login', account, { client })).status, 200);
    assert.equal((await post('/login', { username: 'guess-last', password }, { client })).status, 401);
    const limited = await post('/login', account, { client });
    assert.equal(limited.status, 429);
    assert.ok(Number(limited.headers.get('retry-after')) >= 1);
    assert.equal((await post('/login', account, { client: '192.0.2.91' })).status, 200);

    for (let batch = 0; batch < 30; batch += 10) {
      const statuses = await Promise.all(Array.from({ length: 10 }, (_, index) =>
        post('/register', { username: 'member' + (batch + index), password: 'member password' }, { client })
          .then(response => response.status)));
      assert.deepEqual(statuses, Array(10).fill(201));
    }
    assert.equal((await post('/register', { username: 'member30', password: 'member password' }, { client })).status, 429);
    assert.equal((await post('/register', { username: 'member30', password: 'member password' }, { client: '192.0.2.91' })).status, 201);
  } finally {
    await removeUsers('member');
  }
});

test('manifest has per-host identity, version, real icons and release worker', async () => {
  for (const host of ['web-app.omgai.dev', 'web-app-v1.omgai.dev', 'another.example.com']) {
    const manifest = await new Promise((resolve, reject) => {
      http.get(base + '/manifest.webmanifest', { headers: { host } }, async response => {
        try {
          assert.equal(response.statusCode, 200);
          const chunks = [];
          for await (const chunk of response) chunks.push(chunk);
          resolve(JSON.parse(Buffer.concat(chunks).toString()));
        } catch (error) { reject(error); }
      }).on('error', reject);
    });
    assert.equal(manifest.id, 'https://' + host + '/');
    assert.equal(manifest.scope, manifest.id);
    assert.match(manifest.name, /1\.0\.0/);
    for (const icon of manifest.icons) {
      const png = Buffer.from(await (await fetch(base + icon.src)).arrayBuffer());
      assert.equal(png.readUInt32BE(16), Number(icon.sizes.split('x')[0]));
      assert.equal(png.readUInt32BE(20), Number(icon.sizes.split('x')[1]));
    }
  }
  const worker = await (await fetch(base + '/sw.js')).text();
  assert.doesNotThrow(() => new vm.Script(worker));
  assert.match(worker, /1\.0\.0-[a-f0-9]{16}/);
  assert.doesNotMatch(worker, /OFFLINE_FILES|RELEASE|\/session|\/login/);
  assert.match(worker, /"\/app.js"/);
});

test('a sibling release hostname cannot submit mutations to the stage hostname', async () => {
  const logout = origin => new Promise((resolve, reject) => {
    const request = http.request(base + '/logout', {
      method: 'POST', headers: { host: 'web-app.omgai.dev', origin },
    }, response => {
      response.resume();
      resolve(response.statusCode);
    });
    request.on('error', reject);
    request.end();
  });
  assert.equal(await logout('https://web-app-v1.omgai.dev'), 403);
  assert.equal(await logout('https://web-app.omgai.dev'), 200);
});

test('restore check selects latest completed archive and exits nonzero after deletion', async () => {
  const backup = join(directory, '20261219T010000Z-scheduled.dump');
  // Create the same custom format as Studio's managed backups.
  const source = new URL(connectionString);
  const password = decodeURIComponent(source.password);
  source.password = '';
  await run(binPath('pg_dump'), ['--format=custom', '--file', backup, '--dbname', source.toString()], {
    env: { ...process.env, PGPASSWORD: password },
  });
  await writeFile(join(directory, '20261218T010000Z-manual.dump'), 'older');
  await writeFile(join(directory, '20261220T010000Z-manual.dump.partial'), 'incomplete');
  const check = () => run(process.execPath, ['scripts/restore-check.mjs', directory], {
    cwd, env: { ...process.env, DATABASE_URL_FILE: urlFile, PG_RESTORE: binPath('pg_restore') },
  });
  const equal = await check();
  assert.match(equal.stdout, /"public"\."users": live=1 restored=1/);
  assert.match(equal.stdout, /Row counts match/);
  await pool.query('DELETE FROM users');
  await assert.rejects(check(), error => {
    assert.equal(error.code, 1);
    assert.match(error.stdout, /"public"\."users": live=0 restored=1/);
    return true;
  });
  await writeFile(join(directory, '20261221T010000Z-manual.dump'), 'corrupt backup');
  await assert.rejects(check(), error => {
    assert.equal(error.code, 1);
    assert.match(error.stderr, /Restore check failed/);
    return true;
  });
  assert.equal((await pool.query("SELECT datname FROM pg_database WHERE datname LIKE 'restore_check_%'")).rowCount, 0);
});
