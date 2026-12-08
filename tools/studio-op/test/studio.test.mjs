// Run: node --test tools/studio-op/test/studio.test.mjs
//
// AGT-4733: a token goes over plain HTTP only to a real loopback address, and
// only to the origin the credential belongs to.
import { test } from 'node:test';
import assert from 'node:assert/strict';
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
