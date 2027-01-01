// Run: node --test tools/studio-op/test/studio.test.mjs
//
// AGT-4733: a token goes over plain HTTP only to a real loopback address, and
// only to the origin the credential belongs to.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { StudioClient, isLoopback } from '../src/studio.mjs';
import { fakeToken } from './fake-studio.mjs';

const credential = { token: fakeToken(), kind: 'api-token', name: 'operator-token' };
const client = (url, origin = new URL(url).origin) => new StudioClient({ url, credential, clientId: 'test', origin });

test('loopback is exactly localhost, ::1 and IPv4 literals in 127.0.0.0/8', () => {
  for (const host of ['localhost', '::1', '[::1]', '127.0.0.1', '127.0.0.2', '127.255.255.254'])
    assert.equal(isLoopback(host), true, host);
  for (const host of ['127.evil.example', '127.0.0.1.evil.example', '127.example.com', 'localhost.evil.example',
    '128.0.0.1', '10.0.0.1', '1.127.0.0', '[::ffff:7f00:1]', ''])
    assert.equal(isLoopback(host), false, host);
});

test('a token goes over plain HTTP to 127.0.0.2 but not to the DNS name 127.evil.example', () => {
  assert.equal(client('http://127.0.0.2:5031').base.origin, 'http://127.0.0.2:5031');
  // The URL parser turns other IPv4 notations into the dotted literal it checks.
  assert.equal(client('http://127.1:5031').base.hostname, '127.0.0.1');
  assert.throws(() => client('http://127.evil.example'), { code: 'token-requires-https' });
  assert.throws(() => client('http://127.0.0.1.evil.example'), { code: 'token-requires-https' });
});

test('a credential is refused for any origin but its own, naming both', () => {
  assert.throws(() => client('https://other.example', 'https://studio.example.test'), error =>
    error.code === 'origin-mismatch' && error.message.includes('https://studio.example.test') && error.message.includes('https://other.example'));
  // Scheme and port are part of the origin; a path prefix is not.
  assert.throws(() => client('http://studio.example.test', 'https://studio.example.test'), { code: 'origin-mismatch' });
  assert.throws(() => client('https://studio.example.test:8443', 'https://studio.example.test'), { code: 'origin-mismatch' });
  assert.equal(client('https://studio.example.test:443/studio/', 'https://studio.example.test').base.origin, 'https://studio.example.test');
});

// A changed or incomplete answer: a reverse proxy or an old Studio may answer with a body that is
// not JSON at all. studio-op reports it cleanly instead of crashing on a JSON.parse failure.
test('an answer that is not JSON is reported cleanly, both on refusal and on success', async t => {
  let status = 502;
  let body = '<html>Bad Gateway</html>';
  const server = http.createServer((req, res) => {
    res.writeHead(status, { 'Content-Type': 'text/html' });
    res.end(body);
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => server.close());
  const url = `http://127.0.0.1:${server.address().port}`;
  const target = client(url, url);

  await assert.rejects(target.request('GET', '/api/tasks'), error => {
    assert.equal(error.name, 'OperationError');
    assert.equal(error.code, 'http-502');
    assert.match(error.message, /Bad Gateway/);
    return true;
  });

  status = 200;
  body = 'ready';
  assert.deepEqual(await target.request('GET', '/api/tasks'), { message: 'ready' });
});
