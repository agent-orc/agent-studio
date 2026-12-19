import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import { createSocketPath } from './agent-socket.mjs';
import path from 'node:path';
import { fork, spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import readline from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { CredentialError } from './credential.mjs';

const moduleFile = fileURLToPath(import.meta.url);
export const AGENT_FILE = 'operator-session-agent.json';
export const digest = value => crypto.createHash('sha256').update(value).digest('base64url');
export const keyThumbprint = jwk => digest(JSON.stringify({ crv: jwk.crv, kty: jwk.kty, x: jwk.x, y: jwk.y }));

export function proofFor(key, publicJwk, method, address, token) {
  const uri = new URL(address);
  uri.search = ''; uri.hash = '';
  const header = Buffer.from(JSON.stringify({ typ: 'dpop+jwt', alg: 'ES256', jwk: publicJwk })).toString('base64url');
  const payload = Buffer.from(JSON.stringify({ htm: method, htu: uri.href, iat: Math.floor(Date.now() / 1000),
    jti: crypto.randomUUID(), ath: digest(token) })).toString('base64url');
  const input = `${header}.${payload}`;
  return `${input}.${crypto.sign('sha256', Buffer.from(input), { key, dsaEncoding: 'ieee-p1363' }).toString('base64url')}`;
}

function exchange(endpoint, request) {
  return new Promise((resolve, reject) => {
    const socket = net.createConnection(endpoint);
    const timer = setTimeout(() => socket.destroy(new Error('Signer timed out.')), 3000);
    let text = '';
    socket.setEncoding('utf8');
    socket.on('connect', () => socket.write(`${JSON.stringify(request)}\n`));
    socket.on('data', chunk => {
      text += chunk;
      if (text.length > 16_384) return socket.destroy(new Error('Signer response too large.'));
      if (!text.includes('\n')) return;
      try {
        const answer = JSON.parse(text.split('\n')[0]);
        if (answer.error) reject(new Error(answer.error)); else resolve(answer);
      } catch (error) { reject(error); }
      socket.destroy();
    });
    socket.on('error', reject);
    socket.on('close', () => { clearTimeout(timer); if (!text.includes('\n')) reject(new Error('Signer closed.')); });
  });
}

/** A bounded one-message protocol. Only public keys and signed proofs leave the resident process. */
export async function agentCall(endpoint, request) {
  const retryUntil = performance.now() + 750;
  for (;;) {
    try { return await exchange(endpoint, request); }
    catch (error) {
      if (process.platform !== 'win32' || error.syscall !== 'connect'
        || !['ENOENT', 'EBUSY', 'EAGAIN', 'ETIMEDOUT'].includes(error.code) || performance.now() >= retryUntil) throw error;
      await delay(25);
    }
  }
}

export function startAgent(configDir) {
  return new Promise((resolve, reject) => {
    const child = fork(moduleFile, [configDir], { detached: true, stdio: ['ignore', 'ignore', 'ignore', 'ipc'], windowsHide: true });
    const timer = setTimeout(() => { child.kill(); reject(new Error('Signer did not start.')); }, 10_000);
    child.once('error', error => { clearTimeout(timer); reject(error); });
    child.once('exit', code => { clearTimeout(timer); reject(new Error(`Signer exited (${code}).`)); });
    child.once('message', answer => {
      clearTimeout(timer);
      if (answer.error) { child.kill(); reject(new Error(answer.error)); return; }
      child.disconnect(); child.unref();
      resolve(answer);
    });
  });
}

function readAgentMetadata(configDir) {
  try { return JSON.parse(fs.readFileSync(path.join(configDir, AGENT_FILE), 'utf8')); }
  catch { return null; }
}

function matchingAgent(metadata, tokenHash) {
  if (metadata?.tokenHash === tokenHash) return metadata;
  if (metadata?.previous?.tokenHash === tokenHash) return metadata.previous;
  return null;
}

export function activeAgent(configDir) {
  const metadata = readAgentMetadata(configDir);
  if (!metadata?.previous) return metadata;
  try {
    const token = fs.readFileSync(path.join(configDir, 'operator-session'), 'utf8').trim();
    return matchingAgent(metadata, digest(token)) ?? metadata;
  } catch { return metadata; }
}

/** Missing agent metadata is intentional for unbound Settings sessions and copied session files. */
export async function signFromAgent(configDir, token, method, url) {
  const tokenHash = digest(token);
  const metadata = matchingAgent(readAgentMetadata(configDir), tokenHash);
  if (!metadata) return null;
  try {
    const { proof } = await agentCall(metadata.endpoint, { operation: 'sign', tokenHash, method, url: String(url) });
    if (typeof proof === 'string' && proof) return proof;
  } catch { /* a bound session requires a proof */ }
  throw new CredentialError('signer-unavailable', 'The resident signer could not provide a proof. Restart the signer or run studio-op login.');
}

export async function stopAgent(configDir) {
  try {
    const metadata = activeAgent(configDir);
    if (metadata) await agentCall(metadata.endpoint, { operation: 'stop' });
  } catch { /* already ended */ }
}

export async function serveAgent(configDir, ready = () => {}, {
  now = () => Date.now(), fetchImpl = fetch, monitorIntervalMs = 5000, openHardwareDeviceKey,
} = {}) {
  // The private KeyObject is never exported, serialized or persisted.
  let { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
  let publicJwk = publicKey.export({ format: 'jwk' });
  const thumbprint = keyThumbprint(publicJwk);
  const { openDeviceKey, certifySession } = await import('./device-key.mjs');
  let config = {};
  try { config = JSON.parse(fs.readFileSync(path.join(configDir, 'studio-op.json'), 'utf8')); } catch { /* defaults */ }
  const devicePrivateKey = privateKey;
  const memoryProvider = { bindingKind: 'memory', publicJwk,
    sign: data => crypto.sign('sha256', data, { key: devicePrivateKey, dsaEncoding: 'ieee-p1363' }) };
  let { provider, note } = config.hardwareDeviceKeys?.[process.platform] === true
    ? (openHardwareDeviceKey ?? openDeviceKey)(configDir, { hardwareDeviceKeys: config.hardwareDeviceKeys })
    : { provider: memoryProvider, note: 'Device binding: memory. Hardware keys are off by default and not yet verified on real hardware.' };
  // On a memory host the initial session key is also the device key. It stays resident across rotations.
  if (provider.bindingKind === 'memory') provider = memoryProvider;
  const endpoint = process.platform === 'win32' ? `\\\\.\\pipe\\studio-op-${crypto.randomUUID()}` : createSocketPath(configDir);
  let session = null;
  let ended = false;
  let server;
  let bridge;
  let checking = false;
  // The next key of a renewal whose answer did not arrive (AGT-4734). Studio may already hold it,
  // so the resident retries with this same key; Studio accepts the previous key for that renewal retry only (AGT-4813).
  let pendingKey = null;
  const sessionFile = path.join(configDir, 'operator-session');
  const hasSessionFile = token => {
    try { return fs.readFileSync(sessionFile, 'utf8').trim() === token; }
    catch { return false; }
  };
  const close = () => {
    if (ended) return;
    ended = true;
    privateKey = null; provider = null;
    clearInterval(monitor); clearTimeout(pendingEnd);
    server?.close(); bridge?.kill();
    process.off('SIGTERM', close); process.off('SIGINT', close);
    if (process.platform !== 'win32') fs.rmSync(path.dirname(endpoint), { recursive: true, force: true });
  };
  const handle = message => {
    if (ended) throw new Error('Session ended.');
    if (message.operation === 'stop') return { stopped: true };
    if (message.operation === 'certify') {
      if (session) throw new Error('Sign-in finished.');
      try { return { certification: certifySession(provider, thumbprint, message.signInId), note }; }
      catch { provider = memoryProvider; return { certification: null, note: 'Device binding: memory. Hardware signing failed; using the resident session key.' }; }
    }
    if (message.operation === 'attach') {
      if (session) throw new Error('Session already attached.');
      const expires = Date.parse(message.expiresAt);
      const origin = new URL(message.baseUrl);
      if (!Number.isFinite(expires) || expires <= now() || !message.token?.startsWith('oas.')) throw new Error('Invalid session.');
      if (message.bindingKind === 'memory') provider = memoryProvider;
      session = { token: message.token, expires, baseUrl: origin.href, sessionId: message.sessionId,
        keyExpires: Date.parse(message.keyExpiresAt) || expires,
        fileObserved: hasSessionFile(message.token), publishDeadline: now() + 15_000 };
      clearTimeout(pendingEnd);
      return { attached: true };
    }
    if (message.operation === 'poll') {
      if (session) throw new Error('Sign-in finished.');
      const uri = new URL(message.url);
      if (!uri.pathname.endsWith('/api/auth/operator-sign-in/poll')) throw new Error('Only sign-in polling is allowed.');
      return { proof: proofFor(privateKey, publicJwk, 'POST', uri.href, message.pollHandle) };
    }
    if (message.operation !== 'sign' || !session || session.expires <= now()
      || message.tokenHash !== digest(session.token)) throw new Error('No active session.');
    const uri = new URL(message.url);
    if (uri.origin !== new URL(session.baseUrl).origin) throw new Error('Different Studio origin.');
    if (!/^[A-Z]+$/.test(message.method)) throw new Error('Invalid method.');
    return { proof: proofFor(privateKey, publicJwk, message.method, uri.href, session.token) };
  };
  const answer = line => {
    try { return JSON.stringify(handle(JSON.parse(line))); }
    catch { return JSON.stringify({ error: 'Signer refused the request.' }); }
  };
  // An abandoned or denied login leaves no resident key behind.
  const pendingEnd = setTimeout(close, 11 * 60_000);
  const monitor = setInterval(async () => {
    if (!session || checking) return;
    checking = true;
    try {
      if (session.expires <= now() || session.keyExpires <= now()) return close();
      if (!hasSessionFile(session.token)) {
        if (session.fileObserved || now() >= session.publishDeadline) close();
        return;
      }
      session.fileObserved = true;
      const root = session.baseUrl.endsWith('/') ? session.baseUrl : session.baseUrl + '/';
      const statusUrl = new URL('api/auth/operator-session/status', root);
      const statusWith = (key, jwk) => fetchImpl(statusUrl, { headers: { Authorization: `Bearer ${session.token}`,
        DPoP: proofFor(key, jwk, 'GET', statusUrl.href, session.token) }, redirect: 'manual', signal: AbortSignal.timeout(5000) });
      if (session.sessionId && session.keyExpires - now() <= 10 * 60_000) {
        const next = pendingKey ??= crypto.generateKeyPairSync('ec', { namedCurve: 'P-256' });
        const nextJwk = next.publicKey.export({ format: 'jwk' });
        const adopt = keyExpiresAt => {
          privateKey = next.privateKey; publicJwk = nextJwk; pendingKey = null;
          session.keyExpires = Date.parse(keyExpiresAt) || session.keyExpires;
        };
        const issuedAt = Math.floor(now() / 1000);
        const statement = `studio-op-session-renewal-v1\n${session.sessionId}\n${keyThumbprint(nextJwk)}\n${issuedAt}`;
        const renewalUrl = new URL('api/auth/operator-session/renew', root);
        const renewed = await fetchImpl(renewalUrl, { method: 'POST', headers: { Authorization: `Bearer ${session.token}`,
          'Content-Type': 'application/json', DPoP: proofFor(privateKey, publicJwk, 'POST', renewalUrl.href, session.token) },
        body: JSON.stringify({ sessionId: session.sessionId, newPublicKey: nextJwk, issuedAt,
          signature: provider.sign(Buffer.from(statement)).toString('base64url') }), redirect: 'manual', signal: AbortSignal.timeout(5000) });
        if (!renewed.ok) {
          await renewed.body?.cancel();
          if (renewed.status === 401 || renewed.status === 403) {
            // A retry after the grace period: Studio may hold the next key already. If it proves the status, keep it.
            const held = await statusWith(next.privateKey, nextJwk).catch(() => null);
            if (held?.status === 200) return adopt((await held.json().catch(() => ({}))).keyExpiresAt);
            await held?.body?.cancel();
            fs.writeFileSync(path.join(configDir, 'operator-session-ended'), 'Session renewal refused. Run studio-op login.\n', { mode: 0o600 });
            return close();
          }
          // A 5xx answer: retry on the next check with the same next key.
          return;
        }
        adopt((await renewed.json()).keyExpiresAt);
      }
      const response = await statusWith(privateKey, publicJwk);
      await response.body?.cancel();
      if (response.status === 401) close();
    } catch { /* transport loss grants no authority; the server still enforces expiry and revocation */ }
    finally { checking = false; }
  }, monitorIntervalMs);
  process.once('SIGTERM', close); process.once('SIGINT', close);
  if (process.platform === 'win32') {
    // Windows PowerShell provides an explicit user-only pipe ACL; Node's default pipe ACL is insufficient.
    bridge = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
      fileURLToPath(new URL('./agent-pipe.ps1', import.meta.url)), endpoint.split('\\').at(-1), String(process.pid)],
    { stdio: ['pipe', 'pipe', 'ignore'], windowsHide: true });
    const lines = readline.createInterface({ input: bridge.stdout });
    try {
      await new Promise((resolve, reject) => {
        bridge.once('error', reject);
        bridge.once('close', () => { close(); reject(new Error('Pipe bridge exited.')); });
        bridge.stdin.on('error', error => { close(); reject(error); });
        lines.on('line', line => {
          if (line === 'READY') resolve();
          else if (!ended) bridge.stdin.write(answer(line) + '\n');
        });
      });
    } catch (error) { close(); throw error; }
  } else {
    server = net.createServer(socket => {
      socket.setTimeout(3000, () => socket.destroy());
      let buffer = '';
      socket.on('error', () => {});
      socket.on('data', chunk => {
        buffer += chunk;
        if (buffer.length > 8192) return socket.destroy();
        if (buffer.includes('\n')) {
          const response = answer(buffer.split('\n')[0]);
          socket.end(response + '\n', response === '{"stopped":true}' ? close : undefined);
        }
      });
    });
    try {
      await new Promise((resolve, reject) => { server.once('error', reject); server.listen(endpoint, resolve); });
      fs.chmodSync(endpoint, 0o600);
    } catch (error) { close(); throw error; }
  }
  ready({ endpoint, publicJwk, thumbprint });
  return { close, endpoint, publicJwk, thumbprint };
}

if (process.argv[1] && path.resolve(process.argv[1]) === moduleFile) {
  serveAgent(process.argv[2], info => process.send?.(info)).catch(error => {
    if (process.send) process.send({ error: error.message }, () => process.exit(1));
    else { console.error(error.message); process.exit(1); }
  });
}
