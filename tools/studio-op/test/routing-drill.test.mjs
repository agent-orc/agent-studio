import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';

const report = {
  dryRun: true, passed: true, catalogueVersion: 'test', shortStepReservePoints: 10,
  cases: [{ scenario: 'claude:primary-exhausted:coding', workClass: 'coding', passed: true,
    selection: { outcome: 'fallback', route: { cliType: 'codex', model: 'demo-model' } } }],
  missingEquivalence: [{ consumer: 'review-grade', stepId: 'post-code-review-grade',
    preferred: { cliType: 'claude', model: 'unqualified-model', thinkingLevel: 'low' } }],
};

async function runDrill(t, args, answer = report) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-drill-'));
  t.after(() => fs.rmSync(home, { recursive: true, force: true }));
  const calls = [];
  t.mock.method(globalThis, 'fetch', async (url, { method }) => {
    calls.push([method, url.pathname, [...url.searchParams]]);
    return Response.json(answer);
  });
  let stdout = '';
  let stderr = '';
  const code = await main(['routing', 'drill', ...args], {
    home, env: { STUDIO_OP_URL: 'http://127.0.0.1' },
    stdout: { write: value => { stdout += value; } },
    stderr: { write: value => { stderr += value; } },
  });
  return { code, stdout, stderr, calls };
}

test('routing drill accepts the advertised dry-run invocation', async t => {
  const result = await runDrill(t, ['--dry-run', '--project', 'Demo App', '--json']);
  assert.equal(result.code, 0, result.stdout + result.stderr);
  assert.deepEqual(result.calls, [['GET', '/api/model-selection/drill', [['project', 'Demo App']]]]);
  assert.deepEqual(JSON.parse(result.stdout), { ok: true, command: 'routing drill', ...report });
});

test('routing drill forwards the pipeline type and exits 1 when the drill fails', async t => {
  const failedReport = { ...report, passed: false, cases: [] };
  const result = await runDrill(t, ['--dry-run', '--project', 'Demo App', '--pipeline-type', 'planning', '--json'], failedReport);
  assert.equal(result.code, 1, result.stdout + result.stderr);
  assert.deepEqual(result.calls, [['GET', '/api/model-selection/drill', [['project', 'Demo App'], ['pipelineType', 'planning']]]]);
  assert.deepEqual(JSON.parse(result.stdout), { ok: false, command: 'routing drill', ...failedReport });
});

test('routing drill without flags reads the drill and reports catalogue gaps', async t => {
  const result = await runDrill(t, []);
  assert.equal(result.code, 0, result.stdout + result.stderr);
  assert.deepEqual(result.calls, [['GET', '/api/model-selection/drill', []]]);
  assert.match(result.stdout, /Routing drill: passed \(dry run, no model tokens\)/);
  assert.match(result.stdout, /Missing equivalence: post-code-review-grade/);
});
