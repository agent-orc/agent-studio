import { readFileSync } from 'node:fs';
import { Shelf } from './shelf.ts';
import { pack } from './packet.ts';
import { play } from './preview.ts';
import { renderPage } from './page.ts';

const help = `Shelf notes
  list [page] [page size]     Read a page in register order
  tagged TAG [TAG ...]       Find entries carrying all the selected tags
  progress [BOOK ...]        See the totals before and after finishing books
  packet COLLECTION          Print a collection and its UTF-8 byte index
  preview [milliseconds]     Play the titles for a reading group
  page                       Print a standalone list page

Set SHELF_REGISTER to read a local JSON register. The bundled register is the default.
`;

function print(value: unknown): void {
  console.log(JSON.stringify(value, null, 2));
}

async function main(args: string[]): Promise<void> {
  const [command, ...values] = args;
  if (!command || command === '--help') {
    process.stdout.write(help);
    return;
  }
  const source = process.env.SHELF_REGISTER || new URL('../data/register.json', import.meta.url);
  const shelf = new Shelf(JSON.parse(readFileSync(source, 'utf8')));
  switch (command) {
    case 'list':
      print(shelf.rows(shelf.page(Number(values[0] ?? 1), Number(values[1] ?? 4))));
      break;
    case 'tagged':
      if (!values.length) throw new Error('Choose at least one tag.');
      print(shelf.rows(shelf.entries(values)));
      break;
    case 'progress': {
      const before = shelf.progress();
      for (const id of values) shelf.setFinished(id, true);
      print({ before, after: shelf.progress() });
      break;
    }
    case 'packet':
      if (values.length !== 1) throw new Error('Choose one collection.');
      print(pack(shelf.entries(), values[0]));
      break;
    case 'preview':
      await play(shelf.entries().map(book => ({
        title: book.title, holdMs: Number(values[0] ?? 350)
      })), title => console.log(title));
      break;
    case 'page':
      process.stdout.write(renderPage(shelf));
      break;
    default:
      throw new Error(`Unknown command ${command}. Use --help for the list.`);
  }
}

main(process.argv.slice(2)).catch(error => {
  console.error(error.message);
  process.exitCode = 1;
});
