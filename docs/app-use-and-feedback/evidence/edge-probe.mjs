// Measures the edge way with a real Caddy and the shipped web-app template.
// node edge-probe.mjs <caddy binary> <installed copy of project-templates/web-app> <playwright module>
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import http from 'node:http';
import net from 'node:net';
import { closeSync, mkdtempSync, openSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { UseCounter, visit } from './counter.mjs';

const [caddy, template, playwright] = process.argv.slice(2);
const work = mkdtempSync(join(tmpdir(), 'edge-probe-'));
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const EDGE = 18080, APP = 18081;
const children = new Set();
const REQUESTS = 15000;

async function edge(name, log) {
  const file = join(work, name + '.caddy'), err = join(work, name + '.err');
  writeFileSync(file, `{\n admin off\n auto_https off\n}\nhttp://localhost:${EDGE} {\n${log}\n encode zstd gzip\n reverse_proxy 127.0.0.1:${APP}\n}\n`);
  const fd = openSync(err, 'w');
  const child = spawn(caddy, ['run', '--config', file, '--adapter', 'caddyfile'], { stdio: ['ignore', 'ignore', fd] });
  closeSync(fd);
  children.add(child);
  for (let i = 0; ; i++) {
    const up = await new Promise(r => http.get({ port: EDGE, path: '/healthz', headers: { host: `localhost:${EDGE}` } }, x => { x.resume(); r(true); }).on('error', () => r(false)));
    if (up) break;
    if (i > 100) throw new Error('caddy did not start: ' + readFileSync(err, 'utf8').slice(-500));
    await wait(50);
  }
  return { child, err, stop: () => new Promise(r => { child.once('exit', () => { children.delete(child); r(); }); child.kill('SIGTERM'); }) };
}
const cpuMs = pid => { const f = readFileSync(`/proc/${pid}/stat`, 'utf8').split(') ')[1].split(' '); return (Number(f[11]) + Number(f[12])) * 10; };

async function load(count, onDone) {
  const agent = new http.Agent({ keepAlive: true, maxSockets: 32 });
  const times = []; let next = 0, failed = 0;
  await Promise.all(Array.from({ length: 32 }, async () => {
    while (next < count) {
      const i = next++; const start = performance.now();
      await new Promise(resolve => http.get({ agent, port: EDGE, path: '/session', timeout: 20000,
        headers: { host: `localhost:${EDGE}`, 'user-agent': `Probe ${i % 200}` } }, r => { r.resume(); r.on('end', resolve); if (r.statusCode !== 200) failed++; })
        .on('error', () => { failed++; resolve(); }));
      times.push(performance.now() - start);
      onDone?.(i);
    }
  }));
  agent.destroy();
  times.sort((a, b) => a - b);
  return { p50: +times[count >> 1].toFixed(2), p95: +times[Math.floor(count * 0.95)].toFixed(2), max: +times.at(-1).toFixed(1), failed };
}
const median = v => [...v].sort((a, b) => a - b)[v.length >> 1];

try {
  const { createHandler } = await import(pathToFileURL(join(template, 'server.mjs')));
  const handler = await createHandler({ query: async () => ({ rows: [] }) }, [], { version: '1.0.0', trustEdge: true });
  const app = http.createServer(handler).listen(APP, '127.0.0.1');
  const socket = join(work, 'log.sock'), accessLog = join(work, 'access.log');
  const listen = async () => {
    const got = { lines: 0, connections: new Set() };
    const server = net.createServer(c => { got.connections.add(c); c.on('error', () => {}); c.on('data', b => { for (const x of b) if (x === 10) got.lines++; }); });
    await new Promise(r => server.listen(socket, r));
    return { got, close: () => new Promise(r => { got.connections.forEach(c => c.destroy()); server.close(() => { rmSync(socket, { force: true }); r(); }); }) };
  };
  const LOG = {
    none: '',
    file: ` log {\n  output file ${accessLog} {\n   mode 0600\n   roll_size 10MiB\n   roll_keep 1\n   roll_keep_for 24h\n   roll_uncompressed\n  }\n }`,
    socket: ` log {\n  output net unix/${socket} {\n   dial_timeout 1s\n   soft_start\n  }\n }`,
  };

  // 1. CPU of Caddy per request, three alternating rounds. CPU time is used because the host is shared.
  const cpu = { none: [], file: [], socket: [] }, latency = { none: [], file: [], socket: [] };
  for (let round = 0; round < 3; round++) for (const name of ['none', 'file', 'socket']) {
    const sink = name === 'socket' ? await listen() : null;
    const e = await edge(name, LOG[name]);
    await load(1000);
    const before = cpuMs(e.child.pid);
    latency[name].push(await load(REQUESTS));
    cpu[name].push((cpuMs(e.child.pid) - before) * 1000 / REQUESTS);
    await e.stop(); await sink?.close();
  }
  const cost = Object.fromEntries(Object.keys(cpu).map(k => [k, { cpuMicrosPerRequest: cpu[k].map(v => +v.toFixed(1)), median: +median(cpu[k]).toFixed(1),
    p95Ms: latency[k].map(v => v.p95), failed: latency[k].reduce((n, v) => n + v.failed, 0) }]));

  // 2. The counter goes away while the socket way runs: delay, errors, and where the lines go.
  const sink = await listen();
  const down = await edge('down', LOG.socket);
  let closed = false;
  const outage = await load(4000, i => { if (!closed && i >= 1000) { closed = true; sink.close(); } });
  await wait(300); await down.stop();
  const spilled = readFileSync(down.err, 'utf8').split('\n').filter(l => l.includes('"client_ip"')).length;

  // 3. What the edge sees when a person opens the installed app, and what a log line contains.
  rmSync(accessLog, { force: true });
  const e = await edge('browser', LOG.file);
  const { chromium } = await import(pathToFileURL(playwright)).then(m => m.default ?? m);
  const browser = await chromium.launch();
  const page = await (await browser.newContext()).newPage();
  const lines = () => { try { return readFileSync(accessLog, 'utf8').trim().split('\n').filter(l => l && !l.includes('"/healthz"')); } catch { return []; } };
  const open = async () => { const n = lines().length; await page.goto(`http://localhost:${EDGE}/`); await page.waitForLoadState('networkidle'); await wait(500); return lines().slice(n).map(l => { const x = JSON.parse(l); return `${x.request.method} ${x.request.uri}`; }); };
  const first = await open();
  await page.evaluate(async () => { await navigator.serviceWorker.ready; });
  const second = await open(), third = await open();
  const stored = await page.evaluate(() => ({ cookies: document.cookie, local: localStorage.length, session: sessionStorage.length }));
  await new Promise(r => http.get({ port: EDGE, path: '/session', headers: { host: `localhost:${EDGE}`, cookie: 'session=probe', 'user-agent': 'Probe' } }, x => { x.resume(); x.on('end', r); }));
  await wait(200);
  const all = lines(); const sample = JSON.parse(all.at(-1));
  const counter = new UseCounter();
  let counted = 0;
  for (const l of all) { const v = visit(l, { allowHeadless: true }); if (v) { counted++; counter.add(0, 'web-app', v); counter.add(1, 'web-app', v); } }
  for (let d = 2; d < 7; d++) counter.add(d, 'web-app', visit(all[0], { allowHeadless: true }));
  const state = counter.state();
  const result = {
    measuredAt: new Date().toISOString(), caddy: (await new Promise(r => { const c = spawn(caddy, ['version']); let o = ''; c.stdout.on('data', b => o += b); c.on('close', () => r(o.trim())); })).split(' ')[0],
    requestsPerRound: REQUESTS, cost,
    outage: { ...outage, linesWithAddressOnStderr: spilled },
    opens: { first, second, third, stored },
    line: { bytes: Buffer.byteLength(all.at(-1)), requestFields: Object.keys(sample.request), cookieHeader: sample.request.headers.Cookie, mode: (statSync(accessLog).mode & 0o777).toString(8) },
    counter: { requestsCounted: counted, value: counter.read(6), addressInState: state.includes('127.0.0.1') || state.includes('::1') },
    // Caddy documents its `hash` filter as the first 4 bytes of SHA-256 without a key.
    caddyHashReversed: (() => { const target = createHash('sha256').update('203.0.113.77').digest('hex').slice(0, 8); const t = performance.now(); let tried = 0, hit = null;
      for (let c = 0; c < 256 && !hit; c++) for (let d = 0; d < 256; d++) { tried++; const ip = `203.0.${c}.${d}`; if (createHash('sha256').update(ip).digest('hex').slice(0, 8) === target) { hit = ip; break; } }
      const ms = performance.now() - t; return { found: hit, tried, hashesPerSecond: Math.round(tried / ms * 1000) }; })(),
  };
  await browser.close(); await e.stop(); app.close(); app.closeAllConnections();
  writeFileSync(new URL('./measurement.json', import.meta.url), JSON.stringify(result, null, 2) + '\n');
  console.log(JSON.stringify(result, null, 1));
} finally {
  children.forEach(c => c.kill('SIGKILL'));
  rmSync(work, { recursive: true, force: true });
}
