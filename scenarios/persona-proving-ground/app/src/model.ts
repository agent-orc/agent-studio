export type Reader = {
  id: string;
  name: string;
};

export type Book = {
  id: string;
  title: string;
  reader: string;
  recorded: string;
  folder: string;
  tags: string[];
  note: string;
  finished: boolean;
};

export type Register = {
  readers: Reader[];
  books: Book[];
};

function object(value: unknown): Record<string, unknown> {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    throw new Error('Expected a record.');
  }
  return value as Record<string, unknown>;
}

function field(row: Record<string, unknown>, key: string): string {
  const value = row[key];
  if (typeof value !== 'string' || value.trim() === '') {
    throw new Error(`Missing text in ${key}.`);
  }
  return value;
}

function readBook(value: unknown): Book {
  const row = object(value);
  const recorded = field(row, 'recorded');
  if (!/^\d{4}-\d{2}-\d{2}T.*(?:Z|[+-]\d\d:\d\d)$/.test(recorded)
      || !Number.isFinite(Date.parse(recorded))) {
    throw new Error('Use a dated entry with a time and offset.');
  }
  if (!Array.isArray(row.tags) || !row.tags.every(tag => typeof tag === 'string' && tag.trim())) {
    throw new Error('Tags must be a list of words.');
  }
  if (typeof row.finished !== 'boolean') {
    throw new Error('A book needs its reading state.');
  }
  return {
    id: field(row, 'id'),
    reader: field(row, 'reader'),
    title: field(row, 'title'),
    folder: field(row, 'folder'),
    recorded,
    tags: [...row.tags],
    finished: row.finished,
    note: field(row, 'note')
  };
}

function uniqueIds(rows: { id: string }[]): Set<string> {
  const ids = new Set(rows.map(row => row.id));
  if (ids.size !== rows.length) {
    throw new Error('Every row in a collection needs a distinct id.');
  }
  return ids;
}

export function readRegister(value: unknown): Register {
  const input = object(value);
  if (!Array.isArray(input.readers) || !Array.isArray(input.books)) {
    throw new Error('A register needs readers and books.');
  }
  const readers = input.readers.map(value => {
    const row = object(value);
    return { id: field(row, 'id'), name: field(row, 'name') };
  });
  const readerIds = uniqueIds(readers);
  const books = input.books.map(readBook);
  uniqueIds(books);
  for (const book of books) {
    if (!readerIds.has(book.reader)) {
      throw new Error(`Unknown reader for ${book.id}.`);
    }
    if (!book.folder.split('/').every(part => /^[a-z0-9-]+$/.test(part))) {
      throw new Error(`Invalid collection name for ${book.id}.`);
    }
  }
  return { readers, books };
}
