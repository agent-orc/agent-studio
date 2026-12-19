// Checks the example view and inlines its three data files into index.html.
//   node docs/agent-maintained-views/example/build.mjs          check only, exit 1 on a finding
//   node docs/agent-maintained-views/example/build.mjs --write  also fill the facts digest and inline the data
// The checks are the ones the product validator would run on a layout and an
// assessment (slice AMV-2): the schema, then the rules a schema cannot express.
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const read = name => JSON.parse(readFileSync(resolve(dir, name), 'utf8'));
const write = process.argv.includes('--write');
const layoutSchema = read('../schema/studio-view.v1.schema.json');
const assessmentSchema = read('../schema/studio-view-assessment.v1.schema.json');
const facts = read('facts.json');
const layout = read('layout.json');
const assessment = read('assessment.json');
const errors = [];

// JSON Schema subset used by the two schemas: type, const, enum, pattern,
// length, range, required, additionalProperties false, items.
function check(s, v, at) {
  if ('const' in s) { if (v !== s.const) errors.push(`${at}: must be ${s.const}`); return; }
  if (s.enum) { if (!s.enum.includes(v)) errors.push(`${at}: ${JSON.stringify(v)} is not one of ${s.enum.join(', ')}`); return; }
  const type = Array.isArray(v) ? 'array' : v === null ? 'null' : Number.isInteger(v) ? 'integer' : typeof v;
  if (s.type && s.type !== type && !(s.type === 'number' && type === 'integer')) { errors.push(`${at}: expected ${s.type}, found ${type}`); return; }
  if (type === 'string') {
    if (s.pattern && !new RegExp(s.pattern).test(v)) errors.push(`${at}: does not match ${s.pattern}`);
    if (s.minLength && v.length < s.minLength) errors.push(`${at}: is empty`);
    if (s.maxLength && v.length > s.maxLength) errors.push(`${at}: ${v.length} characters, at most ${s.maxLength}`);
  } else if (type === 'integer' || type === 'number') {
    if (v < s.minimum || v > s.maximum) errors.push(`${at}: ${v} is outside ${s.minimum} to ${s.maximum}`);
  } else if (type === 'array') {
    if (v.length < (s.minItems ?? 0) || v.length > (s.maxItems ?? Infinity)) errors.push(`${at}: ${v.length} items, allowed ${s.minItems ?? 0} to ${s.maxItems}`);
    v.forEach((item, i) => check(s.items, item, `${at}[${i}]`));
  } else if (type === 'object') {
    for (const key of s.required ?? []) if (!(key in v)) errors.push(`${at}.${key}: is required`);
    for (const [key, value] of Object.entries(v)) {
      if (!s.properties?.[key]) errors.push(`${at}.${key}: unknown key`);
      else check(s.properties[key], value, `${at}.${key}`);
    }
  }
}

// The host's own reading of the facts: a digest over the values and the
// figures it derives from them. The model reads both and writes neither.
const canonical = v => Array.isArray(v) ? `[${v.map(canonical).join(',')}]`
  : v && typeof v === 'object' ? `{${Object.keys(v).sort().map(k => JSON.stringify(k) + ':' + canonical(v[k])).join(',')}}`
  : JSON.stringify(v);
const digest = 'sha256:' + createHash('sha256').update(canonical(facts.values)).digest('hex');
const V = facts.values;
const derived = {
  'cards.total': V['candidate.cards'].items.length,
  'cards.missingEvidence': V['candidate.cards'].items.filter(c => c.evidence !== 'complete').length,
  'cards.migrations': V['candidate.cards'].items.filter(c => c.migration).length,
  'gate.open': V['gate.checks'].items.filter(c => c.state !== 'passed').length,
  'gate.total': V['gate.checks'].items.length,
  'live.cards': V['live.cards'].items.length,
  'live.ageDays': Math.round((Date.parse(facts.readAt) - Date.parse(V.live.deployedAt)) / 86400000),
};
for (const [id, value] of Object.entries(derived)) if (facts.figures[id] !== value) errors.push(`facts.figures.${id}: ${facts.figures[id]}, the host derives ${value}`);

if (write && assessment.factsDigest === 'sha256:FACTS_DIGEST') assessment.factsDigest = digest;
check(layoutSchema, layout, 'layout');
check(assessmentSchema, assessment, 'assessment');

// Block types and the fact shapes they accept.
const SHAPE = { release: ['candidate', 'live'], checklist: ['gate.checks'], 'card-list': ['candidate.cards', 'live.cards'], 'release-list': ['older.releases'], decision: ['decision'] };
const blocks = new Map();
let bound = 0;
for (const section of layout.sections) for (const block of section.blocks) {
  if (blocks.has(block.id)) errors.push(`layout block ${block.id}: id used twice`);
  blocks.set(block.id, block);
  for (const key of ['bind', 'compareWith']) {
    if (!block[key]) continue;
    if (!(block[key] in V)) errors.push(`layout block ${block.id}.${key}: "${block[key]}" is not a fact query of this host`);
    else if (SHAPE[block.type] && !SHAPE[block.type].includes(block[key])) errors.push(`layout block ${block.id}: a ${block.type} block cannot show ${block[key]}`);
    else bound++;
  }
}

// Assessment rules: one layout revision, known targets and facts, numbers only
// through placeholders, identifiers only if the facts carry them.
const ids = new Set();
const collect = v => { if (Array.isArray(v)) v.forEach(collect); else if (v && typeof v === 'object') for (const [k, x] of Object.entries(v)) { if (['key', 'version', 'id', 'commit'].includes(k)) ids.add(String(x)); collect(x); } };
collect(V);
let unbound = 0;
if (assessment.view !== layout.id || assessment.viewRevision !== layout.revision) errors.push('assessment: written for another layout or revision');
for (const note of assessment.notes) {
  if (!blocks.has(note.target)) errors.push(`note ${note.id}: target block "${note.target}" is not in the layout`);
  for (const ref of note.factRefs) if (!(ref in V)) errors.push(`note ${note.id}: fact "${ref}" is not read by this host`);
  for (const field of ['headline', 'text']) {
    const plain = (note[field] ?? '').replace(/\{f:([a-zA-Z.]+)\}/g, (_, id) => { if (!(id in facts.figures)) errors.push(`note ${note.id}.${field}: figure {f:${id}} does not exist`); return 'FIGURE'; });
    for (const token of plain.match(/[A-Za-z0-9.-]*\d[A-Za-z0-9.-]*/g) ?? []) {
      if (!ids.has(token.replace(/\.$/, ''))) { unbound++; errors.push(`note ${note.id}.${field}: "${token}" is a number the model typed; bind it as {f:...}`); }
    }
  }
  const p = note.proposal;
  if (p?.kind === 'decision.answer' && !(V.decision.id === p.decision && V.decision.options.some(o => o.id === p.option))) errors.push(`note ${note.id}: proposal names an unknown decision or option`);
  if (p?.kind === 'card.move' && !ids.has(p.card)) errors.push(`note ${note.id}: proposal names an unknown card`);
}
const fresh = assessment.factsDigest === digest;

// Inline the data blocks; the Studio's Dossier viewer runs inline content only.
const pagePath = resolve(dir, 'index.html');
let page = readFileSync(pagePath, 'utf8');
const inline = { 'layout-data': layout, 'assessment-data': assessment, 'facts-data': facts };
for (const [id, data] of Object.entries(inline)) {
  const re = new RegExp(`(<script type="application/json" id="${id}">)[\\s\\S]*?(</script>)`);
  if (!re.test(page)) { errors.push(`index.html: no data block ${id}`); continue; }
  const body = '\n' + JSON.stringify(data, null, 1).replace(/</g, '\\u003c') + '\n';
  const current = page.match(re)[0];
  const next = current.replace(re, `$1${body}$2`);
  if (write) page = page.replace(current, () => next);
  else if (current !== next) errors.push(`index.html: data block ${id} differs from its file; run with --write`);
}
if (write) {
  writeFileSync(pagePath, page);
  writeFileSync(resolve(dir, 'assessment.json'), JSON.stringify(assessment, null, 2) + '\n');
}

const size = name => readFileSync(resolve(dir, name), 'utf8').length;
console.log(JSON.stringify({
  ok: errors.length === 0,
  sections: layout.sections.length,
  blocks: blocks.size,
  factBindings: bound,
  factSources: facts.sources.length,
  notes: assessment.notes.length,
  numbersTypedByModel: unbound,
  assessmentCurrent: fresh,
  characters: { layout: size('layout.json'), assessment: size('assessment.json'), facts: size('facts.json') },
  errors,
}, null, 1));
process.exit(errors.length ? 1 : 0);
