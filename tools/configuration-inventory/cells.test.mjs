import { test } from 'node:test';
import assert from 'node:assert/strict';

import { defaultCell, sourceCell } from './cells.mjs';

const set = (count, name) => new Set(Array.from({ length: count }, (_, index) => name(index)));
const sources = count => set(count, index => `backend/Features/Reader${index}.cs`);
const fallbacks = count => set(count, index => `fallback-${index}`);

test('12 sources give 12 links and 13 sources give the fixed text', () => {
  assert.equal(sourceCell(sources(12)).match(/\[Reader\d+\.cs\]\(\.\.\/\.\.\/backend\/Features\/Reader\d+\.cs\)/g).length, 12);
  assert.equal(sourceCell(sources(13)), 'Read in many places');
  assert.equal(sourceCell(new Set()), 'Deployment files above');
});

test('6 fallbacks are listed and 7 fallbacks give the fixed text', () => {
  assert.equal(defaultCell('Setting', fallbacks(6), sources(1)).split(' / ').length, 6);
  assert.equal(defaultCell('Setting', fallbacks(7), sources(1)), 'Differs by caller');
  assert.equal(defaultCell('Setting', new Set(), sources(1)), 'section');
  assert.equal(defaultCell('Setting', new Set(), new Set()), 'unset');
});
