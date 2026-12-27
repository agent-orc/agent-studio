// Inlines portraits/*.svg into index.html, byte for byte, and checks the invented data.
//   node docs/studio-sub-apps/example/build.mjs          checks only, exit 1 on a finding
//   node docs/studio-sub-apps/example/build.mjs --write  also writes the portraits into index.html
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const page = resolve(dir, 'index.html');
let html = readFileSync(page, 'utf8');
const round = JSON.parse(html.match(/id="round">([\s\S]*?)<\/script>/)[1]);
const faces = Object.fromEntries(round.members.map(m => [m.id, readFileSync(resolve(dir, 'portraits', `${m.id}.svg`), 'utf8').trimEnd()]));
const block = `<!-- portraits:start -->\n<script type="application/json" id="portraits">\n${JSON.stringify(faces, null, 1).replaceAll('<', '\\u003c')}\n</script>\n<!-- portraits:end -->`;
const pattern = /<!-- portraits:start -->[\s\S]*?<!-- portraits:end -->/;
if (process.argv.includes('--write')) {
  html = html.replace(pattern, () => block);
  writeFileSync(page, html);
}
const errors = [];
if (html.match(pattern)[0] !== block) errors.push('The inlined portraits differ from portraits/*.svg; run with --write.');
const ids = new Set(round.members.map(m => m.id));
const marks = new Set(['proven', 'derived', 'unknown']);
for (const m of round.members) {
  if (!marks.has(m.mark)) errors.push(`${m.id}: the main sentence has no mark.`);
  for (const o of m.objections) if (!ids.has(o.from) || o.from === m.id) errors.push(`${m.id}: objection from ${o.from}.`);
  for (const q of m.questions) {
    if (!marks.has(q.mark)) errors.push(`${m.id}: "${q.q}" has no mark.`);
    if (q.mark !== 'unknown' && !q.sources.length) errors.push(`${m.id}: "${q.q}" is ${q.mark} without a source.`);
  }
  if (m.decision && m.decision.options.filter(o => o[2] === true).length !== 1) errors.push(`${m.id}: the decision needs one recommendation.`);
}
if (!round.members.some(m => m.objections.length)) errors.push('The round has no objection.');
const lanes = {};
for (const [key, , lane] of round.members.flatMap(m => [...m.sources, ...m.questions.flatMap(q => q.sources)]).filter(s => s[0].startsWith('LGT-')))
  if ((lanes[key] ??= lane) !== lane) errors.push(`${key} is in two lanes: ${lanes[key]} and ${lane}.`);
for (const load of html.matchAll(/<(?:script|link|img|iframe)[^>]+(?:src|href)=["']?(?!data:)[^"'\s>]+|url\(|@import|fetch\(|XMLHttpRequest/g)) errors.push(`External load: ${load[0]}`);
const questions = round.members.flatMap(m => m.questions);
console.log(JSON.stringify({ members: ids.size, questions: questions.length, marks: Object.fromEntries([...marks].map(k => [k, questions.filter(q => q.mark === k).length])),
  objections: round.members.flatMap(m => m.objections).length, decisions: round.members.filter(m => m.decision).length, cards: Object.keys(lanes).length, errors }, null, 1));
process.exit(errors.length ? 1 : 0);
