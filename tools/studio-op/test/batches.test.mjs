import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { submitBatch } from '../src/batches.mjs';

for (const kind of ['accept', 'archive']) {
  test(`${kind} batch submits typed items and waits for Studio execution`, async () => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-batch-'));
    const file = path.join(folder, 'items.json');
    const calls = [];
    fs.writeFileSync(file, JSON.stringify([{ card: 'DEMO-1', reason: 'Owner requested decision', reservation: 'Small naming concern' }]));
    let polls = 0;
    try {
      const answer = await submitBatch({ url: 'https://studio.test', configuredOrigin: 'https://studio.test', waitForBatchPoll: async () => {},
        client: { request: async (method, url, options) => {
          calls.push({ method, url, options });
          if (method === 'POST') return { id: 'opb_test', state: 'pending' };
          return ++polls === 1 ? { id: 'opb_test', state: 'executing' }
            : { id: 'opb_test', state: 'confirmed', items: [
              { request: { card: 'DEMO-1' }, revision: 'inspected', state: 'executed', resultReason: 'Done' },
              { request: { card: 'missing' }, revision: null, state: 'refused', refusal: 'Card was not found' },
            ] };
        } } }, { batch: file, project: 'demo', source: 'owner-chat' }, kind);
      assert.equal(answer.data.state, 'confirmed');
      assert.equal(calls[0].options.body.class, `cards.${kind}-override`);
      assert.equal(calls[0].options.body.items[0].targetLane, kind === 'accept' ? '6-completed' : '7-archive');
      assert.equal(polls, 2);
      assert.equal(calls.filter(call => call.url.includes('/move')).length, 0);
      if (kind === 'accept') {
        assert.deepEqual(answer.data.items.map(item => item.link), ['https://studio.test/#/tasks/DEMO-1', null]);
        assert.deepEqual(answer.text.split('\n').slice(1), [
          'DEMO-1: executed, Done https://studio.test/#/tasks/DEMO-1',
          'missing: refused, Card was not found',
        ]);
      }
    } finally { fs.rmSync(folder, { recursive: true, force: true }); }
  });
}

test('archive batch prints the batch id and link first and returns at once with --no-wait', async () => {
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-batch-'));
  const file = path.join(folder, 'items.json');
  fs.writeFileSync(file, JSON.stringify([{ card: 'DEMO-1', reason: 'Owner asked to archive it' }]));
  const notes = [];
  const calls = [];
  let stdout = '';
  try {
    // AGT-4734: in text mode the first stdout line, written through before any wait, so a pipe or log shows it.
    const output = { json: false, note: text => notes.push(text), clean: text => text,
      stdout: { write: (text, done) => { stdout += text; done?.(); return true; } } };
    const answer = await submitBatch({ url: 'https://studio.test', output,
      waitForBatchPoll: async () => { throw new Error('--no-wait must not poll'); },
      client: { request: async (method, url, options) => {
        calls.push({ method, url, options });
        return { id: 'opb_first', state: 'pending', items: [] };
      } } }, { batch: file, project: 'demo', source: 'Owner chat 06.12.2026', noWait: true }, 'archive');
    assert.equal(stdout, 'Batch opb_first: Owner confirmation at https://studio.test/#/workspace/settings/access?batch=opb_first\n');
    assert.deepEqual(notes, []);
    assert.equal(calls.length, 1);
    assert.equal(calls[0].options.body.instructionSource, 'Owner chat 06.12.2026');
    assert.equal(answer.data.state, 'pending');
    assert.match(answer.text, /opb_first is pending/);
  } finally { fs.rmSync(folder, { recursive: true, force: true }); }
});

test('with --json the batch link goes to stderr at once, so stdout stays one JSON document', async () => {
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-batch-'));
  const file = path.join(folder, 'items.json');
  fs.writeFileSync(file, JSON.stringify([{ card: 'DEMO-1', reason: 'Owner asked to archive it' }]));
  const notes = [];
  try {
    const output = { json: true, note: text => notes.push(text), stdout: { write: () => { throw new Error('stdout is the JSON result'); } } };
    const answer = await submitBatch({ url: 'https://studio.test', output, client: { request: async () => ({ id: 'opb_json', state: 'pending', items: [] }) } },
      { batch: file, noWait: true }, 'archive');
    assert.deepEqual(notes, ['Batch opb_json: Owner confirmation at https://studio.test/#/workspace/settings/access?batch=opb_json']);
    assert.equal(answer.data.link, 'https://studio.test/#/workspace/settings/access?batch=opb_json');
  } finally { fs.rmSync(folder, { recursive: true, force: true }); }
});
