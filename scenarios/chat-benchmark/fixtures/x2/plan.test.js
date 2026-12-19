const test = require('node:test');
const assert = require('node:assert/strict');
const { nextWateringDay } = require('./plan.js');

for (const [date, expected] of [
  ['2026-01-01', '2026-01-02'],
  ['2026-02-14', '2026-02-15'],
  ['2026-03-09', '2026-03-10'],
  ['2026-04-29', '2026-04-30'],
  ['2026-04-30', '2026-05-01'],
  ['2026-06-30', '2026-07-01'],
  ['2026-01-30', '2026-01-31'],
  ['2026-02-28', '2026-03-01'],
]) {
  test(date, () => assert.equal(nextWateringDay(date), expected));
}
