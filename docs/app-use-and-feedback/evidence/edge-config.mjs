// Checks two facts about the edge with a real Caddy: what the filtered log line of card UF-1 contains,
// and which client address Caddy logs behind a trusted and an untrusted proxy.
// node edge-config.mjs <caddy binary>
import { spawn } from 'node:child_process';
import http from 'node:http';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const caddy = process.argv[2], work = mkdtempSync(join(tmpdir(), 'edge-config-')), PORT = 18095;
const wait = ms => new Promise(r => setTimeout(r, ms));
const FILTER = `  format filter {
   request>uri regexp \\?.* ""
   request>remote_ip delete
   request>remote_port delete
   request>headers>Referer delete
   request>headers>Cookie delete
   request>headers>Authorization delete
   request>headers>Accept delete
   request>headers>Accept-Language delete
   request>headers>Accept-Encoding delete
   request>headers>X-Forwarded-For delete
   request>headers>Cf-Connecting-Ip delete
   request>headers>Connection delete
   resp_headers delete
  }`;

async function line(name, trusted, filter) {
  const log = join(work, name + '.log'), config = join(work, name + '.caddy');
  writeFileSync(config, `{\n admin off\n auto_https off\n servers {\n  trusted_proxies static ${trusted}\n  trusted_proxies_strict\n }\n}\nhttp://localhost:${PORT} {\n log {\n  output file ${log} {\n   mode 0600\n   roll_size 10MiB\n   roll_interval 1h\n   roll_keep 1\n   roll_keep_for 2h\n   roll_uncompressed\n  }\n${filter}\n }\n respond "ok"\n}\n`);
  const child = spawn(caddy, ['run', '--config', config, '--adapter', 'caddyfile'], { stdio: 'ignore' });
  try {
    const ask = () => new Promise(r => http.get({ host: '127.0.0.1', port: PORT, path: '/order?mail=person@example.test', headers: {
      host: `localhost:${PORT}`, 'x-forwarded-for': '203.0.113.77', cookie: 'a=b', referer: 'https://example.test/private',
      accept: 'text/html', 'accept-language': 'de', 'user-agent': 'Mozilla/5.0 (X11; Linux x86_64) Chrome/140.0' } }, x => { x.resume(); x.on('end', () => r(true)); }).on('error', () => r(false)));
    for (let i = 0; !(await ask()); i++) { if (i > 60) throw new Error('caddy did not start'); await wait(50); }
    await wait(200);
    return readFileSync(log, 'utf8').trim().split('\n').at(-1);
  } finally { await new Promise(r => { child.once('exit', r); child.kill('SIGTERM'); }); }
}

try {
  const plain = await line('plain', '127.0.0.1/32', ''), filtered = await line('filtered', '127.0.0.1/32', FILTER);
  const hidden = await line('hidden', '10.99.0.1/32', FILTER);
  const result = { measuredAt: new Date().toISOString(), plainBytes: Buffer.byteLength(plain), filteredBytes: Buffer.byteLength(filtered),
    filteredLine: JSON.parse(filtered), leaks: ['person@example.test', 'private', 'a=b'].filter(x => filtered.includes(x)),
    clientAddress: { trustedProxy: JSON.parse(filtered).request.client_ip, untrustedProxy: JSON.parse(hidden).request.client_ip } };
  writeFileSync(new URL('./edge-config.json', import.meta.url), JSON.stringify(result, null, 2) + '\n');
  console.log(JSON.stringify(result));
} finally { rmSync(work, { recursive: true, force: true }); }
