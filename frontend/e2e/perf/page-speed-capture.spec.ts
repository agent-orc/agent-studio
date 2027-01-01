import { spawn } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import { createServer, request as forward, type IncomingMessage, type Server } from 'node:http';
import { connect, type AddressInfo } from 'node:net';
import { join, resolve } from 'node:path';
import { expect, test } from '@playwright/test';

/**
 * AGT-5639: the real `scripts/page-speed-capture.mjs` measures a Studio after a deploy and lets
 * only GET requests leave the browser. A recording server sees every request that arrives.
 */
const root = resolve(__dirname, '../../..');

interface Visit { id: string; route: string; width: number }
interface Values { readableSeconds: number; loadMainThreadSeconds: number; idleMainThreadSeconds: number; heapBytes: number;
  requests: number; dataBytes: number; largest: { path: string; bytes: number }[] }
interface Capture { id: string; runs: Values[]; error: string | null }

async function listen(server: Server): Promise<string> {
  await new Promise<void>(done => server.listen(0, '127.0.0.1', done));
  return `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
}

async function measure(baseUrl: string, pages: Visit[], output: string): Promise<Capture[]> {
  const child = spawn(process.execPath, ['scripts/page-speed-capture.mjs'], {
    cwd: root, stdio: ['ignore', 'ignore', 'pipe'],
    env: { ...process.env, PAGE_SPEED_PLAN: JSON.stringify({ baseUrl, pages, session: null }), PAGE_SPEED_OUTPUT: output },
  });
  let errors = '';
  child.stderr.on('data', chunk => { errors += chunk; });
  const code = await new Promise(done => child.on('close', done));
  expect(code, errors).toBe(0);
  return JSON.parse(await readFile(output, 'utf8')) as Capture[];
}

test.setTimeout(240_000);

test('a page that tries to write is measured and no write leaves the browser', async ({}, testInfo) => {
  const seen: string[] = [];
  const text = 'readable '.repeat(20);
  const server = createServer((req, res) => {
    seen.push(`${req.method} ${req.url}`);
    if (req.url === '/api/large') return void setTimeout(() => res.end('x'.repeat(300_000)), 700);
    res.setHeader('Content-Type', 'text/html');
    res.end(`<!doctype html><main id="studio-main"><p aria-busy="true">Loading</p></main><script>
      for (const method of ['POST', 'PUT', 'PATCH', 'DELETE']) fetch('/api/write', { method }).catch(() => undefined);
      navigator.sendBeacon('/api/write', 'beacon');
      fetch('/api/large').then(answer => answer.text()).then(() => { document.querySelector('main').textContent = '${text}'; });
      setInterval(() => { const end = performance.now() + 100; while (performance.now() < end); }, 1000);
    </script>`);
  });
  try {
    const [capture] = await measure(await listen(server), [{ id: 'writes', route: '#/overview', width: 390 }], testInfo.outputPath('writes.json'));

    expect(capture.error).toBeNull();
    expect(capture.runs).toHaveLength(2);
    expect(seen).toContain('GET /api/large');
    expect(seen.filter(line => !line.startsWith('GET '))).toEqual([]);
    for (const run of capture.runs) {
      expect(run.readableSeconds).toBeGreaterThan(0.6);
      expect(run.readableSeconds).toBeLessThan(5);
      // The page keeps its main thread busy for 100 ms in every second.
      expect(run.idleMainThreadSeconds).toBeGreaterThan(0.7);
      expect(run.idleMainThreadSeconds).toBeLessThan(2);
      expect(run.dataBytes).toBeGreaterThan(300_000);
      expect(run.dataBytes).toBeLessThan(310_000);
      expect(run.largest[0]).toEqual({ path: '/api/large', bytes: 300_000 });
    }
  } finally {
    server.closeAllConnections();
    server.close();
  }
});

test('the main pages of Studio are measured with GET requests only', async ({ baseURL, request }, testInfo) => {
  // The demo has no running card; the state of a card does not matter for the requests its page sends.
  const board = await (await request.get('/api/v1/studio/board')).json() as Record<string, { key: string }[]>;
  const cards = Object.values(board).flat().map(card => card.key);
  const policy = JSON.parse(await readFile(join(root, 'backend/Policies/page-speed.v1.json'), 'utf8')) as { pages: Visit[] };
  const pages = policy.pages.map(({ id, route, width }) => ({ id, width, route: route.replace('{project}', 'PROJ-001')
    .replace('{runningCard}', cards[0]).replace('{finishedCard}', cards.at(-1)!) }));
  const seen: string[] = [];
  const target = new URL(baseURL!);
  const options = (req: IncomingMessage) => ({ host: target.hostname, port: target.port, path: req.url, method: req.method,
    headers: { ...req.headers, host: target.host } });
  const proxy = createServer((req, res) => {
    seen.push(`${req.method} ${req.url}`);
    const upstream = forward(options(req), answer => { res.writeHead(answer.statusCode!, answer.headers); answer.pipe(res); });
    upstream.on('error', () => res.destroy());
    req.pipe(upstream);
  });
  const sockets = new Set<{ destroy(): unknown }>();
  proxy.on('upgrade', (req, socket, head) => {
    seen.push(`${req.method} ${req.url} upgrade`);
    const upstream = connect(Number(target.port), target.hostname, () => {
      const headers = Object.entries({ ...req.headers, host: target.host, origin: target.origin }).map(([name, value]) => `${name}: ${value}`);
      upstream.write(`${req.method} ${req.url} HTTP/1.1\r\n${headers.join('\r\n')}\r\n\r\n`);
      upstream.write(head);
      upstream.pipe(socket).pipe(upstream);
    });
    upstream.once('data', first => seen.push(`answer ${String(first).split('\r\n')[0]}`));
    for (const end of [upstream, socket]) { sockets.add(end); end.on('error', () => undefined); }
  });
  try {
    const proxied = await listen(proxy);
    // The product measures one page after the other. This test reads no timing, so four browsers share the pages.
    const captures = (await Promise.all([0, 1, 2, 3].map(part => measure(proxied, pages.filter((_, index) => index % 4 === part),
      testInfo.outputPath(`pages-${part}.json`))))).flat();
    await testInfo.attach('page-speed-demo.json', { body: JSON.stringify(captures, null, 2), contentType: 'application/json' });

    expect(seen.length).toBeGreaterThan(100);
    expect(seen.filter(line => !line.startsWith('GET ') && !line.startsWith('answer '))).toEqual([]);
    // The live connection of Studio opens without its usual POST, so the idle time includes live updates.
    expect(seen).toContain('answer HTTP/1.1 101 Switching Protocols');
    expect(captures.map(({ id, error }) => ({ id, error })).sort((a, b) => a.id.localeCompare(b.id)))
      .toEqual(pages.map(({ id }) => ({ id, error: null })).sort((a, b) => a.id.localeCompare(b.id)));
    for (const { runs } of captures) {
      expect(runs).toHaveLength(2);
      for (const run of runs) {
        expect(run.readableSeconds).toBeGreaterThan(0);
        expect(run.requests).toBeGreaterThan(5);
        expect(run.dataBytes).toBeGreaterThan(500_000);
        expect(run.heapBytes).toBeGreaterThan(1_000_000);
        expect(run.largest).toHaveLength(3);
      }
    }
  } finally {
    for (const socket of sockets) socket.destroy();
    proxy.closeAllConnections();
    proxy.close();
  }
});
