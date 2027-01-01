import http from 'node:http';
import { isIP } from 'node:net';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { createAuth, credentials } from './auth.mjs';
import { databasePool, databaseUrl, isReady, loadMigrations, migrate } from './db.mjs';
import { loadPwa } from './pwa.mjs';

function reply(response, status, body, headers = {}) {
  response.writeHead(status, { 'content-type': 'application/json; charset=utf-8', ...headers });
  response.end(JSON.stringify(body));
}

function originOf(request) {
  const host = request.headers.host;
  if (!host || !/^(?:[a-z0-9.-]+|\[[a-f0-9:]+\])(?::\d+)?$/i.test(host)) return null;
  const local = /^(localhost|127\.0\.0\.1|\[::1\])(?::\d+)?$/i.test(host);
  try { return new URL(`${local ? 'http' : 'https'}://${host}`).origin; }
  catch { return null; }
}

function clientOf(request, trustEdge) {
  // The run-target edge overwrites this header with its verified client IP.
  const forwarded = trustEdge && request.headers['x-studio-client-ip'];
  return forwarded && isIP(forwarded) ? forwarded : request.socket.remoteAddress ?? 'unknown';
}

async function jsonBody(request) {
  if (request.headers['content-type']?.split(';')[0].trim() !== 'application/json') return null;
  const chunks = [];
  let size = 0;
  for await (const chunk of request) {
    size += chunk.length;
    if (size > 4096) return null;
    chunks.push(chunk);
  }
  try { return JSON.parse(Buffer.concat(chunks).toString('utf8')); }
  catch { return null; }
}

export async function createHandler(pool, migrations, { version, trustEdge = false } = {}) {
  const auth = await createAuth(pool);
  const pwa = await loadPwa(version);
  return async (request, response) => {
    response.setHeader('cache-control', 'no-store');
    response.setHeader('x-content-type-options', 'nosniff');
    response.setHeader('referrer-policy', 'no-referrer');
    response.setHeader('content-security-policy', "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'");
    const origin = originOf(request);
    if (!origin) return reply(response, 400, { error: 'Invalid host.' });
    const route = request.url.split('?')[0];
    try {
      if (request.method === 'GET') {
        if (route === '/healthz') return reply(response, 200, { status: 'ok' });
        if (route === '/readyz') {
          const ready = await isReady(pool, migrations);
          return reply(response, ready ? 200 : 503, { status: ready ? 'ready' : 'unavailable' });
        }
        if (route === '/manifest.webmanifest') {
          return reply(response, 200, pwa.manifest(origin), { 'content-type': 'application/manifest+json' });
        }
        if (route === '/session') return reply(response, 200, { user: await auth.currentUser(request) });
        const asset = pwa.assets.get(route);
        if (asset) {
          response.writeHead(200, { 'content-type': asset.type });
          return response.end(asset.body);
        }
      }
      if (request.method === 'POST' && ['/login', '/register', '/logout'].includes(route)) {
        if (request.headers.origin !== origin) return reply(response, 403, { error: 'Request origin is invalid.' });
        if (route === '/logout') return reply(response, 200, { status: 'ok' }, { 'set-cookie': await auth.logout(request) });
        const input = credentials(await jsonBody(request));
        if (!input) return reply(response, 400, { error: 'Use a valid username and a password of 8 to 128 characters.' });
        const client = clientOf(request, trustEdge);
        const result = route === '/register' ? await auth.register(input, client) : await auth.login(input, client);
        if (result.status === 'limited') {
          return reply(response, 429, { error: 'Too many attempts. Try again later.' }, { 'retry-after': String(result.retryAfter) });
        }
        if (route === '/register') {
          const created = result.status === 'created';
          return reply(response, created ? 201 : 409, created ? { status: 'ok' } : { error: 'Username unavailable.' });
        }
        return result.status === 'ok'
          ? reply(response, 200, { status: 'ok' }, { 'set-cookie': result.cookie })
          : reply(response, 401, { error: 'Invalid username or password.' });
      }
      return reply(response, 404, { error: 'Not found.' });
    } catch (error) {
      // Log the operation and SQLSTATE or system code without request data, SQL or connection details.
      const operation = ['/login', '/register', '/logout', '/session'].includes(route) ? route : 'other';
      const code = /^[A-Z0-9_]{3,48}$/.test(error.code) ? error.code : undefined;
      const source = error.stack?.match(/\b(?:auth|db|server)\.mjs:\d+:\d+/)?.[0];
      console.error(JSON.stringify({ level: 'error', message: 'Request failed', operation, type: error.name, code, source }));
      if (!response.headersSent) reply(response, 500, { error: 'Internal error.' });
      else response.destroy();
    }
  };
}

export async function start() {
  const pool = databasePool(await databaseUrl());
  pool.on('error', () => console.error('Idle database connection failed'));
  try {
    const migrations = await loadMigrations();
    await migrate(pool, migrations);
    const { version } = JSON.parse(await readFile(new URL('./package.json', import.meta.url), 'utf8'));
    const handler = await createHandler(pool, migrations, { version, trustEdge: process.env.TRUST_EDGE_PROXY === 'true' });
    const server = http.createServer({ requestTimeout: 15000, headersTimeout: 10000 }, handler);
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(Number(process.env.PORT ?? 3000), '0.0.0.0', resolve);
    });
    for (const signal of ['SIGINT', 'SIGTERM']) {
      process.once(signal, () => server.close(() => pool.end()));
    }
    console.log(JSON.stringify({ level: 'info', message: 'Service started', port: server.address().port, version }));
  } catch (error) {
    await pool.end();
    throw error;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  start().catch(error => {
    console.error(JSON.stringify({ level: 'error', message: 'Startup failed', type: error.name }));
    process.exitCode = 1;
  });
}
