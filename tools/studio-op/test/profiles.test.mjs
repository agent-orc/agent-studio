// Run: node --test tools/studio-op/test/profiles.test.mjs
//
// AGT-5031 (AGT-4893 D8): two explicit studio-op profiles, AGT-DEV and
// AGT-PROD, resolve to distinct origins, client ids and owner-only token
// files. A profile refuses every ambient credential or origin override. The
// token files hold runtime-built placeholders; each fake Studio stands in for
// one installation and records which bearer and client id reached it.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { fakeToken, startFakeStudio } from './fake-studio.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { EXIT } from '../src/exit-codes.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const bin = path.join(here, '..', 'studio-op.mjs');
const examples = path.join(here, '..', '..', '..', 'deploy', 'identities', 'studio-op');
const folders = [];
let dev;
let prod;

before(async () => {
  dev = await startFakeStudio({});
  prod = await startFakeStudio({});
});

after(async () => {
  await dev?.close();
  await prod?.close();
  for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true });
});

function example(name) {
  return JSON.parse(fs.readFileSync(path.join(examples, `${name}.studio-op.json`), 'utf8'));
}

/** One home with both profiles, each in its own folder with its own placeholder token file. */
function homeWithProfiles(overrides = {}) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-profiles-'));
  folders.push(home);
  const profiles = {};
  for (const [name, studio] of [['agt-dev', dev], ['agt-prod', prod]]) {
    const folder = path.join(home, '.config', 'agent-studio', 'profiles', name);
    fs.mkdirSync(folder, { recursive: true, mode: 0o700 });
    // The checked-in example with only the origin replaced by the stand-in Studio.
    const config = { ...example(name), url: studio.url, ...(overrides[name] ?? {}) };
    const configFile = path.join(folder, 'studio-op.json');
    fs.writeFileSync(configFile, JSON.stringify(config));
    const token = fakeToken();
    writePrivateFile(path.join(folder, 'operator-token'), token + '\n');
    profiles[name] = { configFile, token, config, tokenFile: path.join(folder, 'operator-token') };
  }
  return { home, profiles };
}

function run(args, { home, env = {} }) {
  const environment = { PATH: process.env.PATH, HOME: home, USERPROFILE: home, ...env };
  if (process.env.SystemRoot) environment.SystemRoot = process.env.SystemRoot;
  const child = spawn(process.execPath, [bin, ...args], { env: environment, windowsHide: true });
  let stdout = '';
  let stderr = '';
  child.stdout.on('data', chunk => { stdout += chunk; });
  child.stderr.on('data', chunk => { stderr += chunk; });
  return new Promise(resolve => child.on('close', code => {
    let json = null;
    try { json = JSON.parse(stdout); } catch { /* text output */ }
    resolve({ code, stdout, stderr, json });
  }));
}

test('the checked-in DEV and PROD examples name distinct HTTPS origins, client ids and profiles', () => {
  const devExample = example('agt-dev');
  const prodExample = example('agt-prod');
  for (const config of [devExample, prodExample]) {
    assert.equal(new URL(config.url).protocol, 'https:');
    assert.ok(config.tokenFile && !path.isAbsolute(config.tokenFile), 'the token file resolves beside its own config');
    assert.deepEqual(Object.keys(config).sort(), ['clientId', 'profile', 'tokenFile', 'url']);
  }
  assert.notEqual(new URL(devExample.url).origin, new URL(prodExample.url).origin);
  assert.notEqual(devExample.clientId, prodExample.clientId);
  assert.notEqual(devExample.profile, prodExample.profile);
});

test('auth status resolves each profile to its own origin, client id and token file', async () => {
  const { home, profiles } = homeWithProfiles();
  const devBefore = dev.requests.length;
  const prodBefore = prod.requests.length;
  const results = {};
  for (const name of ['agt-dev', 'agt-prod']) {
    const result = await run(['auth', 'status', '--json', '--config', profiles[name].configFile], { home });
    assert.equal(result.code, EXIT.OK, result.stdout + result.stderr);
    assert.ok(!result.stdout.includes(profiles[name].token), 'auth status never prints the token');
    results[name] = result.json;
  }
  assert.equal(results['agt-dev'].profile.name, 'agt-dev');
  assert.equal(results['agt-prod'].profile.name, 'agt-prod');
  assert.equal(results['agt-dev'].profile.clientId, 'agt-dev-operator');
  assert.equal(results['agt-prod'].profile.clientId, 'agt-prod-operator');
  assert.equal(results['agt-dev'].credential.file, profiles['agt-dev'].tokenFile);
  assert.equal(results['agt-prod'].credential.file, profiles['agt-prod'].tokenFile);
  assert.equal(results['agt-dev'].credential.origin, dev.url);
  assert.equal(results['agt-prod'].credential.origin, prod.url);
  assert.notEqual(results['agt-dev'].credential.origin, results['agt-prod'].credential.origin);

  // Each installation saw only its own profile's bearer and client id.
  const devRequests = dev.requests.slice(devBefore);
  const prodRequests = prod.requests.slice(prodBefore);
  assert.ok(devRequests.length > 0 && prodRequests.length > 0);
  assert.ok(devRequests.every(request => request.authorization === `Bearer ${profiles['agt-dev'].token}`
    && request.clientId === 'agt-dev-operator'));
  assert.ok(prodRequests.every(request => request.authorization === `Bearer ${profiles['agt-prod'].token}`
    && request.clientId === 'agt-prod-operator'));

  const text = await run(['auth', 'status', '--config', profiles['agt-dev'].configFile], { home });
  assert.match(text.stdout, /Profile: {5}agt-dev \(client id agt-dev-operator, /);
});

test('a profile refuses ambient token and origin overrides before any request', async () => {
  const { home, profiles } = homeWithProfiles();
  const devBefore = dev.requests.length;
  const prodBefore = prod.requests.length;
  const otherToken = profiles['agt-prod'].token;
  for (const [args, env] of [
    [['triage', '--json'], { STUDIO_OP_TOKEN: otherToken }],
    [['triage', '--json'], { AGENT_STUDIO_API_TOKEN: otherToken }],
    [['triage', '--json'], { STUDIO_OP_URL: dev.url }],
    [['triage', '--json', '--token-file', profiles['agt-prod'].tokenFile], {}],
  ]) {
    const result = await run([...args, '--config', profiles['agt-dev'].configFile], { home, env });
    assert.equal(result.code, EXIT.CREDENTIAL, result.stdout + result.stderr);
    assert.equal(result.json.error, 'profile-ambient-override');
    assert.ok(!result.stdout.includes(otherToken) && !result.stderr.includes(otherToken));
  }
  assert.equal(dev.requests.length, devBefore, 'nothing reached AGT-DEV');
  assert.equal(prod.requests.length, prodBefore, 'nothing reached AGT-PROD');

  // STUDIO_OP_CONFIG is how a wrapper selects the profile; it is not an override.
  const selected = await run(['auth', 'status', '--json'], { home, env: { STUDIO_OP_CONFIG: profiles['agt-prod'].configFile } });
  assert.equal(selected.code, EXIT.OK, selected.stdout + selected.stderr);
  assert.equal(selected.json.profile.name, 'agt-prod');
});

test('a profile without its own client id, credential file or HTTPS origin is refused', async () => {
  for (const [override, message] of [
    [{ clientId: undefined }, /must name clientId/],
    [{ tokenFile: undefined }, /must name tokenFile/],
    [{ clientId: 'local-default' }, /not local-default/],
    [{ url: 'http://studio-dev.example.test' }, /HTTPS origin/],
    [{ profile: 'AGT DEV' }, /lowercase letters/],
  ]) {
    const { home, profiles } = homeWithProfiles({ 'agt-dev': override });
    const result = await run(['auth', 'status', '--json', '--config', profiles['agt-dev'].configFile], { home });
    assert.equal(result.code, EXIT.USAGE, result.stdout + result.stderr);
    assert.equal(result.json.error, 'config-invalid');
    assert.match(result.json.message, message);
  }
});

test('a config without a profile keeps the existing override behaviour', async () => {
  const { home, profiles } = homeWithProfiles({ 'agt-dev': { profile: undefined } });
  const result = await run(['auth', 'status', '--json', '--config', profiles['agt-dev'].configFile],
    { home, env: { STUDIO_OP_URL: dev.url } });
  assert.equal(result.code, EXIT.OK, result.stdout + result.stderr);
  assert.equal(result.json.profile.name, null);
});
