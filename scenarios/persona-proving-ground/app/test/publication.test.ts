import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { pack } from '../src/packet.ts';
import { renderPage } from '../src/page.ts';
import { Shelf } from '../src/shelf.ts';
import { sample, shelf } from './support/sample.ts';

test('The pool group can take its collection to the meeting', () => {
  const service = shelf();
  const packet = pack(service.entries(), 'coast/pools');
  assert.deepEqual(packet.index.map(entry => entry.id), ['pools']);
  assert.match(packet.text, /Pools After Dusk/);
});

test('Each packet contains only entries filed directly in the requested collection', () => {
  const entries = shelf().entries();
  const packet = pack(entries, 'coast');
  assert.deepEqual(packet.index.map(entry => entry.id), ['jetty', 'salt']);
  for (const name of ['', 'unshelved', 'coast/', '/coast', ' coast']) {
    assert.throws(() => pack(entries, name));
  }
});

test('The printer can open every entry using the packet index', () => {
  const service = shelf();
  const books = service.entries().filter(book => book.folder === 'canal');
  const packet = pack(books, 'canal');
  const data = Buffer.from(packet.text, packet.encoding);
  assert.equal(packet.index.length, books.length);
  for (const [position, entry] of packet.index.entries()) {
    const book = books[position];
    assert.equal(entry.id, book.id);
    const excerpt = data.subarray(entry.start, entry.start + entry.length);
    assert.equal(excerpt.toString('utf8'), `${book.title}\n${book.note}\n\n`);
  }
});

test('The page collects reader credits within the print budget', () => {
  const register = sample();
  const entries = Array.from({ length: 240 }, (_, index) => ({
    ...register.books[index % register.books.length],
    id: String(index),
    title: `Volume ${index}`
  }));
  const service = new Shelf({ readers: register.readers, books: entries });
  const html = renderPage(service);
  assert.equal((html.match(/<article /g) ?? []).length, entries.length);
  for (const reader of register.readers) assert.ok(html.includes(reader.name));
  assert.ok(service.directory.reads <= 1, `Directory reads: ${service.directory.reads}; budget: 1`);
});

test('Each page entry credits the reader on its slip', () => {
  const register = sample();
  const service = new Shelf(register);
  const rows = service.rows(service.entries());
  assert.deepEqual(rows.map(row => row.readerName), register.books.map(book =>
    register.readers.find(reader => reader.id === book.reader)?.name));
});

test('The standalone page treats contributed text as print copy', () => {
  const register = sample();
  register.books[0].title = 'Paper < Glass & Ink';
  register.books[0].note = 'Keep {{css}} with the margin notes.';
  const html = renderPage(new Shelf(register));
  assert.ok(html.includes('Paper &lt; Glass &amp; Ink'));
  assert.ok(html.includes(register.books[0].note));
  assert.ok(html.includes('aria-live="polite"'));
  assert.ok(html.includes('Salt &amp; Stone'));
});

test('A group with no entries can still print a page', () => {
  const html = renderPage(new Shelf({ readers: [], books: [] }));
  assert.match(html, /0 entries/);
  assert.doesNotMatch(html, /<article /);
});
