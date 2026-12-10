import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { Shelf } from '../src/shelf.ts';
import { sample, shelf } from './support/sample.ts';

test('A reader can collect a whole register four titles at a time', () => {
  const service = shelf();
  const ids = service.entries().map(book => book.id);
  const gathered: string[] = [];
  for (let page = 1; page <= Math.ceil(ids.length / 4); page++) {
    gathered.push(...service.page(page, 4).map(book => book.id));
  }
  assert.deepEqual(gathered, ids);
  assert.deepEqual(service.page(3, 5).map(book => book.id), ids.slice(10));
  assert.deepEqual(service.page(ids.length, 1).map(book => book.id), ids.slice(-1));
  assert.deepEqual(service.page(ids.length + 1, 1), []);
});

test('The catalogue rejects invalid page requests', () => {
  const service = shelf();
  for (const [page, size] of [[0, 3], [1, -1], [1.5, 5], [1, Infinity]]) {
    assert.throws(() => service.page(page, size), /positive whole number/);
  }
});

test('The journal keeps the day on the reading slip', () => {
  const service = shelf();
  const book = service.entries()[0];
  const slips = [
    { ...book, recorded: '2026-01-01T00:15:00+09:00' },
    { ...book, recorded: '2026-12-31T23:45:00-07:00' }
  ];
  assert.deepEqual(service.rows(slips).map(row => row.day), ['2026-01-01', '2026-12-31']);
});

test('A group can ask for water walks', () => {
  const service = shelf();
  const picked = service.entries(['water', 'walks']);
  assert.deepEqual(picked.map(book => book.id), ['jetty']);
  assert.deepEqual(service.entries(['water', 'unknown']), []);
});

test('The register supports browsing without a tag or with a single tag', () => {
  const service = shelf();
  assert.equal(service.entries().length, 12);
  assert.deepEqual(service.entries(['trees']).map(book => book.id), ['ash']);
  assert.deepEqual(service.entries(['unknown']), []);
});

test('The session totals follow a reader marking and reopening a title', () => {
  const service = shelf();
  const before = service.progress();
  service.setFinished('jetty', true);
  service.setFinished('jetty', true);
  assert.deepEqual(service.progress(), {
    total: before.total,
    finished: before.finished + 1,
    remaining: before.remaining - 1
  });
  service.setFinished('jetty', false);
  assert.deepEqual(service.progress(), before);
});

test('An unknown title leaves the session totals intact', () => {
  const service = shelf();
  const before = service.progress();
  assert.throws(() => service.setFinished('missing', true), /Unknown book/);
  assert.deepEqual(service.progress(), before);
});

test('Each group has its own reading session', () => {
  const register = sample();
  const first = new Shelf(register);
  const second = new Shelf(register);
  first.setFinished('jetty', true);
  assert.equal(first.entries()[0].finished, true);
  assert.equal(second.entries()[0].finished, false);
  assert.equal(register.books[0].finished, false);
});

test('Editing a returned copy leaves the register intact', () => {
  const service = shelf();
  service.entries()[0].tags.push('test');
  service.progress().finished = 100;
  assert.deepEqual(service.entries(['test']), []);
  assert.equal(service.progress().finished, 5);
});
