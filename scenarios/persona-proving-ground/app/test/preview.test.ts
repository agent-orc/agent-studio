import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { play } from '../src/preview.ts';
import { rehearse } from './support/rehearse.ts';

test('A rehearsal checks the full programme without booking real time', async t => {
  const timers = t.mock.method(globalThis, 'setTimeout');
  const programme = await rehearse([
    { title: 'Water walks', holdMs: 480 },
    { title: 'The meadow', holdMs: 500 },
    { title: 'After dark', holdMs: 220 }
  ]);
  assert.deepEqual(programme, {
    cues: [
      { title: 'Water walks', at: 0 },
      { title: 'The meadow', at: 480 },
      { title: 'After dark', at: 980 }
    ],
    end: 1200
  });
  assert.equal(timers.mock.callCount(), 0);
});

test('The presentation holds every title for its requested interval', async () => {
  const events: (string | number)[] = [];
  await play([
    { title: 'First reading', holdMs: 35 },
    { title: 'Second reading', holdMs: 90 }
  ], title => events.push(title), async ms => { events.push(ms); });
  assert.deepEqual(events, ['First reading', 35, 'Second reading', 90]);
});

test('An invalid interval ends the presentation with an error', async () => {
  await assert.rejects(play([{ title: 'Opening', holdMs: -1 }], () => {}),
    /duration/);
});

test('An empty programme has no cues', async () => {
  assert.deepEqual(await rehearse([]), { cues: [], end: 0 });
});
