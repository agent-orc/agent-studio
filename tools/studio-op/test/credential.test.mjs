// Run: node --test tools/studio-op/test/credential.test.mjs
//
// Guardrail "Tokens live only in files" (Dossier operator-agent-level): the
// token comes only from a file with owner-only permissions, and every output
// is redacted.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { CredentialError, inspectCredential, readCredential, redact, refuseTokenCarriers } from '../src/credential.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { grantReadToOthers } from './credential-fixtures.mjs';
import { fakeToken } from './fake-studio.mjs';

const posix = process.platform !== 'win32';
const homes = [];
after(() => {
  for (const dir of homes) fs.rmSync(dir, { recursive: true, force: true });
});

function home() {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-credential-'));
  homes.push(dir);
  return dir;
}

function writeToken(dir, name, value, mode = 0o600) {
  const folder = path.join(dir, '.config', 'agent-studio');
  fs.mkdirSync(folder, { recursive: true });
  const file = path.join(folder, name);
  writePrivateFile(file, value + '\n');
  if (posix) fs.chmodSync(file, mode);
  return file;
}

test('reads the operator token file by default', () => {
  const dir = home();
  const token = fakeToken();
  writeToken(dir, 'operator-token', token);
  const credential = readCredential({ home: dir, config: {} });
  assert.equal(credential.token, token);
  assert.equal(credential.kind, 'api-token');
  assert.match(credential.file, /operator-token$/);
});

test('reads only the operator session file when the config names it, with no fallback', () => {
  const dir = home();
  writeToken(dir, 'operator-token', fakeToken());
  assert.throws(() => readCredential({ home: dir, config: { credential: 'operator-session' } }),
    error => error instanceof CredentialError && error.code === 'token-file-missing');
  const session = fakeToken('oas');
  writeToken(dir, 'operator-session', session);
  const credential = readCredential({ home: dir, config: { credential: 'operator-session' } });
  assert.equal(credential.token, session);
  assert.equal(credential.kind, 'operator-session');
});

test('refuses a credential name outside the two known files', () => {
  assert.throws(() => readCredential({ home: home(), config: { credential: '../../etc/passwd' } }),
    error => error.code === 'credential-name-invalid');
});

test('returns null when the file does not exist', () => {
  assert.equal(readCredential({ home: home(), config: {} }), null);
});

test('refuses a file readable by group or others', { skip: !posix && 'POSIX only: checks Unix mode bits' }, () => {
  const dir = home();
  writeToken(dir, 'operator-token', fakeToken(), 0o640);
  assert.throws(() => readCredential({ home: dir, config: {} }),
    error => error.code === 'token-file-permissions' && /chmod 600/.test(error.message));
});

test('Windows ACL inspection accepts a private file and detects extra read grants', {
  skip: posix && 'Windows only: checks Windows file ACLs',
}, () => {
  const script = fileURLToPath(new URL('../native/credential-acl.ps1', import.meta.url));
  const inspect = file => JSON.parse(execFileSync('powershell.exe',
    ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script, 'Inspect', file],
    { encoding: 'utf8', windowsHide: true, timeout: 5000 }));

  const privateHome = home();
  const token = fakeToken();
  const privateFile = writeToken(privateHome, 'operator-token', token);
  const privateAcl = inspect(privateFile);
  assert.equal(privateAcl.ownedByUser, true);
  assert.deepEqual(privateAcl.untrusted, []);
  assert.equal(inspectCredential(privateHome, {}).ownerOnly, true);
  assert.equal(readCredential({ home: privateHome, config: {} }).token, token);

  for (const sid of ['S-1-5-32-545', 'S-1-5-11']) {
    const dir = home();
    const file = writeToken(dir, 'operator-token', fakeToken());
    grantReadToOthers(file, sid);
    const acl = inspect(file);
    assert.equal(acl.ownedByUser, true);
    assert.deepEqual(acl.untrusted, [sid]);
    const info = inspectCredential(dir, {});
    assert.equal(info.mode, null);
    assert.equal(info.ownedByUser, true);
    assert.equal(info.ownerOnly, false);
    assert.throws(() => readCredential({ home: dir, config: {} }), error => {
      assert.equal(error.code, 'token-file-permissions');
      assert.match(error.message, /icacls .* \/inheritance:r \/grant:r /);
      assert.ok(error.message.includes(` /remove:g '*${sid}'`));
      return true;
    });
  }
});

test('refuses a symbolic link', { skip: !posix && 'POSIX only: creating a Windows symlink can require special privileges' }, () => {
  const dir = home();
  const target = writeToken(dir, 'elsewhere', fakeToken());
  fs.symlinkSync(target, path.join(dir, '.config', 'agent-studio', 'operator-token'));
  assert.throws(() => readCredential({ home: dir, config: {} }), error => error.code === 'token-file-not-regular');
});

test('refuses a directory in place of a token file', () => {
  const dir = home();
  fs.mkdirSync(path.join(dir, '.config', 'agent-studio', 'operator-token'), { recursive: true });
  assert.throws(() => readCredential({ home: dir, config: {} }), { code: 'token-file-not-regular' });
});

test('refuses an empty file and a file with more than one value', () => {
  const dir = home();
  writeToken(dir, 'operator-token', '');
  assert.throws(() => readCredential({ home: dir, config: {} }), error => error.code === 'token-file-empty');
  writeToken(dir, 'operator-token', `${fakeToken()} ${fakeToken()}`);
  assert.throws(() => readCredential({ home: dir, config: {} }), error => error.code === 'token-file-invalid');
});

test('the token error messages never contain the token', () => {
  const dir = home();
  const token = fakeToken();
  grantReadToOthers(writeToken(dir, 'operator-token', token));
  assert.throws(() => readCredential({ home: dir, config: {} }),
    error => error.code === 'token-file-permissions' && !error.message.includes(token));
});

test('permits named credential variables and refuses other token-shaped environment values', () => {
  const retired = ['AGENT', 'STUDIO', 'API', 'TOKEN'].join('_');
  assert.doesNotThrow(() => refuseTokenCarriers({ env: { [retired]: fakeToken() }, argv: [] }));
  assert.doesNotThrow(() => refuseTokenCarriers({ env: { STUDIO_OP_TOKEN: fakeToken() }, argv: [] }));
  assert.throws(() => refuseTokenCarriers({ env: { SOME_VARIABLE: fakeToken() }, argv: [] }),
    error => error.code === 'token-environment-refused' && /SOME_VARIABLE/.test(error.message));
  assert.doesNotThrow(() => refuseTokenCarriers({ env: { HOME: '/home/demo' }, argv: ['triage'] }));
});

test('refuses a token option and a token-shaped argument', () => {
  assert.throws(() => refuseTokenCarriers({ env: {}, argv: ['triage', '--token', 'x'] }),
    error => error.code === 'token-argument-refused');
  assert.throws(() => refuseTokenCarriers({ env: {}, argv: ['triage', '--token=x'] }),
    error => error.code === 'token-argument-refused');
  assert.throws(() => refuseTokenCarriers({ env: {}, argv: ['log', 'append', '--text', `see ${fakeToken('sat')}`] }),
    error => error.code === 'token-argument-refused');
});

test('redacts the exact token, token-shaped values and bearer headers', () => {
  const token = fakeToken();
  const other = fakeToken('oas');
  const text = `token ${token} other ${other} header Authorization: Bearer abc.def and {"echo":"Bearer ${token}"}`;
  const redacted = redact(text, token);
  assert.ok(!redacted.includes(token));
  assert.ok(!redacted.includes(other));
  assert.ok(!redacted.includes('Bearer abc.def'));
  assert.match(redacted, /\[redacted-token\]/);
});

test('redaction leaves ordinary text, cursors and lease ids intact', () => {
  const text = 'api.example host, lease-3, cursor 42, refs/heads/agent-studio/results/run_x/fence-1/abc';
  assert.equal(redact(text, null), text);
});
