import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { test } from 'node:test';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { runUnitTests } from './run-unit-tests.mjs';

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
