import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { test } from 'node:test';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { heapArgs, runAngular, runUnitTests } from './run-unit-tests.mjs';

const gib = 1024 ** 3;
const parent = '/sys/fs/cgroup/runner';
const leaf = parent + '/test';
const root = '/sys/fs/cgroup';

for (const scenario of [
  { name: 'no limit', files: {}, limit: Infinity },
  { name: '8 GiB', files: { [leaf]: 8 * gib }, limit: 8 * gib },
  { name: '12 GiB', files: { [leaf]: 12 * gib }, limit: 12 * gib, heap: ['--max-old-space-size=4096'] },
  { name: '16 GiB', files: { [leaf]: 16 * gib }, limit: 16 * gib, heap: ['--max-old-space-size=4096'] },
  { name: '16 GiB with a caller heap size', files: { [leaf]: 16 * gib }, limit: 16 * gib, env: { NODE_OPTIONS: '--max-old-space-size=6000' } },
  { name: 'max', files: { [leaf]: 'max', [parent]: 'max', [root]: 'max' }, limit: Infinity },
  { name: 'parent limit', files: { [leaf]: 'max', [parent]: 8 * gib }, limit: 8 * gib },
  { name: 'smallest ancestor limit', files: { [leaf]: 16 * gib, [root]: 8 * gib }, limit: 8 * gib },
  { name: 'unreadable leaf', files: { [leaf]: 'EACCES', [parent]: 8 * gib }, limit: 8 * gib },
  { name: 'unreadable limits', files: { [leaf]: 'EACCES' }, limit: Infinity },
  { name: 'caller overrides', files: { [leaf]: 8 * gib }, limit: 8 * gib, env: { GOMEMLIMIT: '2GiB', GOGC: '50', NODE_OPTIONS: '--max-old-space-size=6000' }, heap: [] },
  { name: '10 GiB', files: { [leaf]: 10 * gib }, limit: 10 * gib, heap: ['--max-old-space-size=4096'] },
  { name: '4 GiB', files: { [leaf]: 4 * gib }, limit: 4 * gib, heap: ['--max-old-space-size=1638'] },
  { name: 'missing cgroup membership', files: {}, limit: Infinity, noMembership: true },
]) {
  test(`Angular startup with ${scenario.name}`, async () => {
    const env = { PATH: '/bin', ...scenario.env };
    const lines = [];
    const saving = scenario.limit < 12 * gib;
    let spawned = false;
    const code = await runAngular(['--include', 'sample.spec.ts'], 'report.json', {
      env,
      read: async path => {
        if (path === '/proc/self/cgroup' && !scenario.noMembership) return '0::/runner/test\n';
        const value = scenario.files[path.replace(/\/memory\.max$/, '')];
        if (value === undefined || value === 'EACCES') {
          throw Object.assign(new Error('Cannot read ' + path), { code: value ?? 'ENOENT' });
        }
        return String(value) + '\n';
      },
      writeLine: line => lines.push(line),
      spawnChild: (executable, args, options) => {
        spawned = true;
        assert.equal(executable, process.execPath);
        assert.deepEqual(args, [
          ...(saving ? ['--optimize-for-size'] : []),
          ...(scenario.heap ?? (saving ? ['--max-old-space-size=3276'] : [])),
          join(options.cwd, 'node_modules/@angular/cli/bin/ng.js'),
          'test', 'frontend', '--watch=false', '--progress=false', '--include', 'sample.spec.ts',
        ]);
        assert.deepEqual(options.env, {
          PATH: '/bin',
          ...(saving ? { GOMEMLIMIT: '1GiB', GOGC: '25' } : {}),
          ...scenario.env,
          AGENT_STUDIO_VITEST_REPORT: 'report.json',
        });
        const child = new EventEmitter();
        process.nextTick(() => child.emit('close', 0, null));
        return child;
      },
    });
    assert.equal(code, 0);
    assert.equal(spawned, true);
    assert.deepEqual(lines, [
      `Frontend unit tests: memory limit ${Number.isFinite(scenario.limit) ? `${scenario.limit} bytes` : 'none detected'}, mode ${saving ? 'memory-saving' : 'standard'}`,
    ]);
    assert.deepEqual(env, { PATH: '/bin', ...scenario.env });
  });
}

test('the heap allowance scales with the limit and respects the caller override', () => {
  assert.deepEqual(heapArgs(10 * gib, {}), ['--max-old-space-size=4096']);
  assert.deepEqual(heapArgs(6 * gib, {}), ['--max-old-space-size=2457']);
  assert.deepEqual(heapArgs(6 * gib, { NODE_OPTIONS: '--max-old-space-size=1000' }), []);
});

test('a completed file report supplies a result when the runner prints no summary', async () => {
  const lines = [];
  const code = await runUnitTests([], async (_args, reportPath) => {
    await writeFile(reportPath, JSON.stringify({
      numTotalTests: 2,
      numPassedTests: 2,
      numFailedTests: 0,
      testResults: [{ name: 'long-generated-spec-name.js', status: 'passed' }],
    }));
    return 0;
  }, line => lines.push(line));
  assert.equal(code, 0);
  assert.deepEqual(lines, ['Test Files  1 passed (1)\nTests  2 passed (2)']);
});

test('an exit-zero command without a report fails with a diagnostic', async () => {
  const code = await runUnitTests([], async () => 0, () => assert.fail('no summary expected'));
  assert.equal(code, 2);
});

test('an empty report cannot turn an unrun suite green', async () => {
  const code = await runUnitTests([], async (_args, reportPath) => {
    await writeFile(reportPath, JSON.stringify({
      numTotalTests: 0,
      numPassedTests: 0,
      numFailedTests: 0,
      testResults: [],
    }));
    return 0;
  }, () => assert.fail('no summary expected'));
  assert.equal(code, 2);
});

test('the gate keeps the report from a failed run and rejects a stale output path', async () => {
  const directory = await mkdtemp(join(tmpdir(), 'agent-studio-gate-test-'));
  const retainedPath = join(directory, 'result.json');
  try {
    const code = await runUnitTests([], async (_args, reportPath) => {
      assert.equal(reportPath, retainedPath);
      await writeFile(reportPath, '{"numFailedTests":1}');
      return 1;
    }, () => assert.fail('no summary expected'), retainedPath);
    assert.equal(code, 1);
    assert.equal(await readFile(retainedPath, 'utf8'), '{"numFailedTests":1}');
    await assert.rejects(
      runUnitTests([], () => assert.fail('a stale report cannot be reused'), undefined, retainedPath),
      { code: 'EEXIST' },
    );
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
});
