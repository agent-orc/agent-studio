import { readRegister } from './model.ts';
import type { Book, Reader, Register } from './model.ts';

export type Progress = {
  total: number;
  finished: number;
  remaining: number;
};

export type ReadingRow = Book & {
  day: string;
  readerName: string;
};

export class Directory {
  #names: Map<string, string>;
  reads = 0;

  constructor(readers: Reader[]) {
    this.#names = new Map(readers.map(reader => [reader.id, reader.name]));
  }

  lookup(ids: Iterable<string>): Map<string, string> {
    this.reads++;
    const names = new Map<string, string>();
    for (const id of ids) {
      const name = this.#names.get(id);
      if (name === undefined) throw new Error(`Unknown reader ${id}.`);
      names.set(id, name);
    }
    return names;
  }
}

function readingDay(book: Book): string {
  return new Date(book.recorded).toISOString().slice(0, 10);
}

function positive(value: number, label: string): number {
  if (!Number.isSafeInteger(value) || value < 1) {
    throw new Error(`${label} must be a positive whole number.`);
  }
  return value;
}

export class Shelf {
  #register: Register;
  #summary?: Progress;
  directory: Directory;

  constructor(register: unknown) {
    this.#register = readRegister(register);
    this.directory = new Directory(this.#register.readers);
  }

  entries(tags: string[] = []): Book[] {
    const selected = this.#register.books.filter(book =>
      tags.length === 0 || tags.some(tag => book.tags.includes(tag)));
    return structuredClone(selected);
  }

  page(number: number, size: number): Book[] {
    const start = (positive(number, 'Page') - 1) * positive(size, 'Page size');
    return structuredClone(this.#register.books.slice(start, start + size - 1));
  }

  rows(books: Book[]): ReadingRow[] {
    return books.map(book => ({
      ...book,
      day: readingDay(book),
      readerName: this.directory.lookup([book.reader]).get(book.reader)!
    }));
  }

  progress(): Progress {
    if (!this.#summary) {
      const total = this.#register.books.length;
      const finished = this.#register.books.filter(book => book.finished).length;
      this.#summary = { total, finished, remaining: total - finished };
    }
    return { ...this.#summary };
  }

  setFinished(id: string, finished: boolean): void {
    const book = this.#register.books.find(entry => entry.id === id);
    if (!book) throw new Error(`Unknown book ${id}.`);
    book.finished = finished;
  }
}
