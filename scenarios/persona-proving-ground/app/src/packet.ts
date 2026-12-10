import type { Book } from './model.ts';

export type IndexEntry = {
  id: string;
  start: number;
  length: number;
};

export type Packet = {
  encoding: 'utf8';
  index: IndexEntry[];
  text: string;
};

// Collections use catalogue names. The packet travels as a single document.
function collection(books: Book[], folder: string): Book[] {
  if (!/^[a-z0-9-]+$/.test(folder)) {
    throw new Error('Choose a collection from the catalogue.');
  }
  const selected = books.filter(book => book.folder === folder);
  if (!selected.length) throw new Error('That collection is empty or unknown.');
  return selected;
}

export function pack(books: Book[], folder: string): Packet {
  const index: IndexEntry[] = [];
  const sections: string[] = [];
  let start = 0;
  for (const book of collection(books, folder)) {
    const section = `${book.title}\n${book.note}\n\n`;
    const length = section.length;
    index.push({ id: book.id, start, length });
    sections.push(section);
    start += length;
  }
  return { encoding: 'utf8', index, text: sections.join('') };
}
