import { readFileSync } from 'node:fs';
import { Shelf } from './shelf.ts';
import type { ReadingRow } from './shelf.ts';

function asset(name: string): string {
  return readFileSync(new URL(`../web/${name}`, import.meta.url), 'utf8');
}

function escape(text: string): string {
  return text.replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function article(row: ReadingRow): string {
  const tags = row.tags.map(tag => `<li>${escape(tag)}</li>`).join('');
  return `<article data-state="${row.finished ? 'finished' : 'open'}">
    <p class="byline">${escape(row.readerName)} &middot; <time>${escape(row.day)}</time></p>
    <h2>${escape(row.title)}</h2>
    <p>${escape(row.note)}</p>
    <footer><ul aria-label="Tags">${tags}</ul>
    <span>${row.finished ? 'Finished' : 'In progress'}</span></footer>
  </article>`;
}

export function renderPage(shelf: Shelf): string {
  const articles = shelf.rows(shelf.entries()).map(article);
  const parts: Record<string, string> = {
    articles: articles.join('\n'),
    count: String(articles.length),
    css: asset('shelf.css'),
    script: asset('filter.js')
  };
  return asset('page.html').replace(/\{\{(articles|count|css|script)\}\}/g,
    (_, key: string) => parts[key]);
}
