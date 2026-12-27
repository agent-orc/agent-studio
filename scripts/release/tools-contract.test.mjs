import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const source = fileURLToPath(new URL('../../tools/studio-op/', import.meta.url));
const check = 'tools/studio-op/tools-contract.mjs';

test('tools receipts require all declared files and the current identity', { skip: process.platform !== 'linux' }, async t => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'tools-contract-test-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const checkout = path.join(root, 'checkout');
  const cache = path.join(root, 'cache');
  const artifacts = path.join(root, 'artifacts');
  const write = (file, contents) => {
    const target = path.join(checkout, file);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, contents);
  };
  const git = (...args) => execFileSync('git', args, { cwd: checkout, stdio: 'ignore', windowsHide: true });
  const commit = (...args) => git('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
    'commit', '-qm', 'candidate fixture', ...args);
  const fixture = (name, body = '') => `import test from 'node:test';\ntest('${name}', async () => { ${body} });\n`;
  const testFile = name => 'tools/studio-op/test/' + name;
  for (const file of fs.readdirSync(path.join(source, 'test')).filter(file => file.endsWith('.test.mjs')))
    write(testFile(file), fixture(file));
  write(testFile('renewal.test.mjs'), fixture('first renewal case') + "test('second renewal case', () => {});\n");
  for (const file of ['tools-contract.mjs', 'tools-contract-reporter.mjs'])
    write('tools/studio-op/' + file, fs.readFileSync(path.join(source, file)));
  write('.nvmrc', process.version + '\n');
  write('frontend/package.json', '{}\n');
  write('frontend/package-lock.json', '{}\n');
  write('contracts/TaskServer.Contracts/TaskStates.cs', 'fixture\n');
  write('deploy/identities/studio-op/agt-dev.studio-op.json', '{}\n');
  write('deploy/identities/studio-op/agt-prod.studio-op.json', '{}\n');
  git('init', '-q');
  git('add', '.');
  commit();

  const env = { ...process.env, AGENTSTUDIO_GATE_ARTIFACT_DIR: artifacts, STUDIO_OP_RECEIPT_DIR: cache };
  delete env.JOB_RESULTS_DIR;
  const receiptPath = path.join(artifacts, 'tools-contract.json');
  const readReceipt = () => JSON.parse(fs.readFileSync(receiptPath, 'utf8'));
  const run = () => spawnSync(process.execPath, [check], {
    cwd: checkout, env, encoding: 'utf8', windowsHide: true,
  });
  const invoke = (status, source) => {
    const result = run();
    assert.equal(result.status, status, result.stdout + result.stderr);
    assert.ok(result.stdout.includes('source=' + source), result.stdout);
    return readReceipt();
  };

  const first = invoke(0, 'fresh');
  const declaredFiles = first.identity.command.filter(arg => arg.endsWith('.test.mjs'))
    .map(arg => arg.slice('../'.length));
  assert.deepEqual(first.fileSummaries.map(item => item.file).sort(), declaredFiles.sort());
  assert.deepEqual(first.cases.map(item => item.file).sort(),
    [...declaredFiles, testFile('renewal.test.mjs')].sort());
  assert.equal(invoke(0, 'receipt').reused, true);
  const cachedPath = path.join(cache, fs.readdirSync(cache)[0]);
  for (const corrupt of [
    receipt => receipt.cases.pop(),
    receipt => receipt.identity.command.push('--test-only'),
    receipt => { receipt.identity.toolchain.node = 'different'; },
    receipt => { receipt.identity.inputs = 'different'; },
    receipt => { receipt.identity.sha = 'different'; },
  ]) {
    const stale = JSON.parse(fs.readFileSync(cachedPath, 'utf8'));
    corrupt(stale);
    fs.writeFileSync(cachedPath, JSON.stringify(stale));
    assert.equal(invoke(0, 'fresh').cases.length, first.cases.length);
  }

  await t.test('rejects a duplicated case from the same file', () => {
    const stale = JSON.parse(fs.readFileSync(cachedPath, 'utf8'));
    const firstCase = stale.cases.find(item => item.name === 'first renewal case');
    const secondIndex = stale.cases.findIndex(item => item.name === 'second renewal case');
    stale.cases[secondIndex] = firstCase;
    fs.writeFileSync(cachedPath, JSON.stringify(stale));
    assert.deepEqual(invoke(0, 'fresh').cases, first.cases);
  });
  commit('--allow-empty');
  const current = invoke(0, 'fresh');
  assert.notEqual(current.identity.sha, first.identity.sha);

  await t.test('clears the passing artifact before startup validation', () => {
    const lockfile = path.join(checkout, 'frontend/package-lock.json');
    fs.renameSync(lockfile, lockfile + '.bak');
    try {
      const result = run();
      assert.equal(result.status, 1, result.stdout + result.stderr);
      assert.match(result.stderr, /\[tools-contract\] incomplete:.*package-lock\.json/);
      assert.equal(fs.existsSync(receiptPath), false);
    } finally {
      fs.renameSync(lockfile + '.bak', lockfile);
    }
  });

  write(testFile('batches.test.mjs'), fixture('failing contract', 'throw new Error("fixture assertion");'));
  const failed = invoke(1, 'fresh');
  assert.equal(failed.status, 'failed');
  assert.ok(failed.cases.some(item => item.name === 'failing contract' && !item.passed));
  assert.equal(fs.readdirSync(cache).length, 2);

  write(testFile('batches.test.mjs'), fixture('interrupt fixture',
    'console.log("contract-child-running"); await new Promise(resolve => setTimeout(resolve, 2000));'));
  fs.writeFileSync(receiptPath, JSON.stringify(current));
  const child = spawn(process.execPath, [check], {
    cwd: checkout, env, detached: true, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true,
  });
  const closed = once(child, 'close');
  let output = '';
  let killed = false;
  child.stdout.on('data', chunk => {
    output += chunk;
    if (!killed && output.includes('contract-child-running')) {
      killed = true;
      process.kill(-child.pid, 'SIGKILL');
    }
  });
  const [code, signal] = await closed;
  assert.equal(code, null, output);
  assert.equal(signal, 'SIGKILL');
  assert.equal(fs.existsSync(receiptPath), false);
  assert.equal(fs.readdirSync(cache).length, 2);
  assert.equal(invoke(0, 'fresh').cases.length, first.cases.length);

  await t.test('accepts a declared platform skip and rejects an unexpected skip', () => {
    const skipped = (name, reason) => `import test from 'node:test';
test('ordinary case', () => {});
test(${JSON.stringify(name)}, { skip: ${JSON.stringify(reason)} }, () => {});
`;
    write(testFile('credential.test.mjs'), skipped(
      'Windows ACL inspection accepts a private file and detects extra read grants', 'Windows only: checks Windows file ACLs'));
    const passing = invoke(0, 'fresh');
    assert.equal(passing.summary.counts.skipped, 1);
    write(testFile('credential.test.mjs'), skipped('unexpected skip', 'test unavailable'));
    const incomplete = invoke(1, 'fresh');
    assert.equal(incomplete.status, 'incomplete');
    assert.equal(incomplete.exitCode, 0);
  });
});
