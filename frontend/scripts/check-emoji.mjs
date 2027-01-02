#!/usr/bin/env node
/**
 * The interface draws line icons, not emoji (AGT-5426).
 *
 * Emoji carry their own colours, differ per system and ignore the theme. This
 * gate reads the templates and TypeScript files under `src/app`, without specs
 * and fixtures, and fails on a character from EMOJI. It also finds a character
 * written as an escape, such as `\u{1F916}` or `&#x1F916;`.
 *
 * `emoji-allowlist.json` is empty since AGT-5427 and stays empty: a new emoji
 * fails the lint step. A listed number may only become smaller. Use
 * `<app-icon name="...">` from `src/app/components/icon/` instead.
 *
 * Run via `npm run lint:structure`.
 */
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

const ROOT = 'src/app';
const BOARD = 'src/app/features/board/';
const ALLOWLIST = 'scripts/emoji-allowlist.json';
// Every character a system draws in colour by default, the pictograph blocks,
// and any character a variation selector (U+FE0F) turns into an emoji.
const EMOJI = /[\p{Emoji_Presentation}\u{1F300}-\u{1FAFF}\u{23F0}-\u{23F3}\u{26A0}]\u{FE0F}?|.\u{FE0F}/gu;
const ESCAPE = /(?:\\u\{[0-9a-f]+\}|(?:\\u[0-9a-f]{4})+|&#x[0-9a-f]+;|&#[0-9]+;)/gi;

function decodeEscape(text) {
  if (text.startsWith('&#')) {
    const hex = /^&#x/i.test(text);
    return codePoint(parseInt(text.slice(hex ? 3 : 2), hex ? 16 : 10));
  }
  if (text.startsWith('\\u{')) return codePoint(parseInt(text.slice(3), 16));
  return String.fromCharCode(...text.match(/[0-9a-f]{4}/gi).map((unit) => parseInt(unit, 16)));
}

function codePoint(value) {
  return value <= 0x10ffff ? String.fromCodePoint(value) : '';
}

function emojiIn(line) {
  return line.replace(ESCAPE, decodeEscape).match(EMOJI) ?? [];
}

function isChecked(file) {
  return /\.(ts|html)$/.test(file)
    && !/\.(spec|fixtures?)\.ts$/.test(file)
    && !/\/(testing|fixtures)\//.test(file);
}

const allowlist = existsSync(ALLOWLIST) ? JSON.parse(readFileSync(ALLOWLIST, 'utf8')) : {};
const files = readdirSync(ROOT, { recursive: true, withFileTypes: true })
  .filter((entry) => entry.isFile())
  .map((entry) => join(entry.parentPath, entry.name).replaceAll('\\', '/'))
  .filter(isChecked)
  .sort();

const errors = [];
const reductions = [];
const counts = new Map();

for (const file of files) {
  const hits = [];
  readFileSync(file, 'utf8').split('\n').forEach((line, index) => {
    for (const emoji of emojiIn(line)) hits.push(`${file}:${index + 1} ${emoji}`);
  });
  counts.set(file, hits.length);
  const allowed = file.startsWith(BOARD) ? 0 : allowlist[file] ?? 0;
  if (hits.length > allowed) {
    errors.push(`${file} has ${hits.length} emoji, allowed ${allowed}:\n${hits.map((hit) => `    ${hit}`).join('\n')}`);
  }
}

for (const [file, allowed] of Object.entries(allowlist)) {
  const count = counts.get(file) ?? 0;
  if (file.startsWith(BOARD)) errors.push(`${file} may not stand in ${ALLOWLIST}: the board shows no emoji.`);
  else if (count < allowed) {
    reductions.push(`${file}: ${count === 0 ? 'remove the entry' : `set ${count}`} (listed ${allowed})`);
  }
}

if (errors.length > 0) {
  console.error(`\nFound emoji in ${errors.length} place(s):\n`);
  for (const error of errors) console.error(`  - ${error}`);
  console.error('\nUse <app-icon name="..."> from src/app/components/icon/ instead.\n');
  process.exit(1);
}

if (reductions.length > 0) {
  console.log(`Fewer emoji than listed. Update ${ALLOWLIST}:`);
  for (const reduction of reductions) console.log(`  - ${reduction}`);
}
console.log(`OK: scanned ${files.length} files; no new emoji (${Object.keys(allowlist).length} files listed).`);
