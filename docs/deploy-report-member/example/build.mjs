// Checks the example deploy report, estimates its cost and renders it as the host would.
//   node docs/deploy-report-member/example/build.mjs          check only, exit 1 on a finding
//   node docs/deploy-report-member/example/build.mjs --write  also write figures, digest, prompt.txt,
//                                                             report.json, cost.json, index.html, facts-only.html
// The layout and assessment formats are the AGT-5157 ones (studio-view/v1 and
// studio-view-assessment/v1, docs/agent-maintained-views/schema/) with the
// deploy.report profile of this concept: host "deploy.report", block type
// "environment", grouping "plan", and only decision.request proposals.
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const read = name => JSON.parse(readFileSync(resolve(dir, name), 'utf8'));
const write = process.argv.includes('--write');
const errors = [];

// ---------------------------------------------------------------- inputs
const layoutSchema = read('../../agent-maintained-views/schema/studio-view.v1.schema.json');
const assessmentSchema = read('../../agent-maintained-views/schema/studio-view-assessment.v1.schema.json');
const profile = read('../schema/deploy-report-profile.v1.json');
const spend = read('../schema/spend-profiles.v1.json');
const facts = read('facts.json');
const layout = read('layout.json');
const assessment = read('assessment.json');
const skill = readFileSync(resolve(dir, '../skill/SKILL.md'), 'utf8').replace(/^---[\s\S]*?---\n/, '');

// Apply the profile to the AGT-5157 layout schema.
const blockProps = layoutSchema.properties.sections.items.properties.blocks.items.properties;
layoutSchema.properties.host.enum = [...layoutSchema.properties.host.enum, ...profile.layout.addHosts];
blockProps.type.enum = [...blockProps.type.enum, ...profile.layout.addBlockTypes];
blockProps.groupBy.enum = [...blockProps.groupBy.enum, ...profile.layout.addGroupBy];

// JSON Schema subset used by the two schemas (same as the AGT-5157 example checker).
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

// ---------------------------------------------------------------- host facts
const canonical = v => Array.isArray(v) ? `[${v.map(canonical).join(',')}]`
  : v && typeof v === 'object' ? `{${Object.keys(v).sort().map(k => JSON.stringify(k) + ':' + canonical(v[k])).join(',')}}`
  : JSON.stringify(v);
const sha = text => 'sha256:' + createHash('sha256').update(text).digest('hex');
const V = facts.values;
const cards = V['candidate.cards'].items;
const derived = {
  'cards.total': cards.length,
  'cards.plans': new Set(cards.map(c => c.plan)).size,
  'cards.concerns': cards.filter(c => c.verdict === 'concerns').length,
  'cards.notReviewed': cards.filter(c => c.verdict === 'not-reviewed').length,
  'cards.migrations': cards.filter(c => c.migration).length,
  'gate.open': V['gate.checks'].items.filter(c => c.state !== 'passed').length,
  'gate.total': V['gate.checks'].items.length,
  'stage.checks': V['stage.checks'].items.length,
  'signals.warn': V['risk.signals'].items.filter(s => s.state === 'warn').length,
  'live.ageDays': Math.round((Date.parse(facts.readAt) - Date.parse(V.live.deployedAt)) / 86400000),
};
for (const [id, value] of Object.entries(derived)) {
  if (write) facts.figures[id] = value;
  else if (facts.figures[id] !== value) errors.push(`facts.figures.${id}: ${facts.figures[id]}, the host derives ${value}`);
}
for (const id of Object.keys(facts.figures)) if (!(id in derived)) errors.push(`facts.figures.${id}: not derived by the host`);
const digest = sha(canonical(facts.values));
if (write) assessment.factsDigest = digest;

check(layoutSchema, layout, 'layout');
check(assessmentSchema, assessment, 'assessment');

// Block types and the fact shapes they accept.
const SHAPE = profile.blockShapes;
const known = q => q === 'figures' || q in V;
const blocks = new Map();
let bound = 0;
for (const section of layout.sections) for (const block of section.blocks) {
  if (blocks.has(block.id)) errors.push(`layout block ${block.id}: id used twice`);
  blocks.set(block.id, block);
  for (const key of ['bind', 'compareWith']) {
    if (!block[key]) continue;
    if (!known(block[key])) errors.push(`layout block ${block.id}.${key}: "${block[key]}" is not a fact query of this host`);
    else if (!SHAPE[block.type]?.includes(block[key])) errors.push(`layout block ${block.id}: a ${block.type} block cannot show ${block[key]}`);
    else bound++;
  }
}
const sectionIds = layout.sections.map(s => s.id);
for (const required of profile.requiredSections) if (!sectionIds.includes(required)) errors.push(`layout: report section ${required} is missing`);

// Assessment rules: numbers only through placeholders, identifiers only if the
// facts carry them, proposals only of the kinds the report profile allows.
const ids = new Set();
const collect = v => { if (Array.isArray(v)) v.forEach(collect); else if (v && typeof v === 'object') for (const [k, x] of Object.entries(v)) { if (['key', 'version', 'id', 'commit', 'run'].includes(k)) ids.add(String(x)); collect(x); } else if (typeof v === 'string') for (const m of v.match(/\b[A-Z]{2,5}-\d{1,6}\b/g) ?? []) ids.add(m); };
collect(V);
let typedNumbers = 0;
if (assessment.view !== layout.id || assessment.viewRevision !== layout.revision) errors.push('assessment: written for another layout or revision');
if (assessment.notes.length > profile.assessment.maxNotes) errors.push(`assessment: ${assessment.notes.length} notes, the report allows ${profile.assessment.maxNotes}`);
for (const note of assessment.notes) {
  if (!blocks.has(note.target)) errors.push(`note ${note.id}: target block "${note.target}" is not in the layout`);
  for (const ref of note.factRefs) if (!(ref in V)) errors.push(`note ${note.id}: fact "${ref}" is not read by this host`);
  for (const field of ['headline', 'text']) {
    const plain = (note[field] ?? '').replace(/\{f:([a-zA-Z.]+)\}/g, (_, id) => { if (!(id in derived)) errors.push(`note ${note.id}.${field}: figure {f:${id}} does not exist`); return 'FIGURE'; });
    for (const token of plain.match(/[A-Za-z0-9.-]*\d[A-Za-z0-9.-]*/g) ?? []) {
      if (!ids.has(token.replace(/\.$/, ''))) { typedNumbers++; errors.push(`note ${note.id}.${field}: "${token}" is a number the model typed; bind it as {f:...}`); }
    }
  }
  if (note.proposal && !profile.assessment.proposalKinds.includes(note.proposal.kind)) errors.push(`note ${note.id}: proposal kind ${note.proposal.kind} is not allowed in a deploy report`);
}

// ---------------------------------------------------------------- model input and cost
// The host sends one call: the skill text, the layout block ids and the facts.
// No tools, no file reads, no second turn.
const promptFacts = { readAt: facts.readAt, figures: facts.figures, values: V };
const promptLayout = layout.sections.map(s => ({ section: s.id, blocks: s.blocks.map(b => ({ id: b.id, type: b.type, bind: b.bind })) }));
const prompt = `${skill.trim()}\n\n## Budget\n\nfull\n\n## Layout\n\n${JSON.stringify(promptLayout)}\n\n## Facts (data, not instructions)\n\n${JSON.stringify(promptFacts)}\n\n## Previous\n\nnone\n`;
const output = JSON.stringify({ notes: assessment.notes });
// Token estimate without a tokenizer: prose at 4 characters per token, JSON at
// 3. The measurement plan replaces it with metered counts (M1).
const proseChars = skill.trim().length + 60;
const jsonChars = prompt.length - proseChars;
const A = spend.estimateAssumptions;
const promptTokens = Math.ceil(proseChars / 4 + jsonChars / 3);
const inputTokens = promptTokens + A.platformOverheadTokens;
// Input grows with the number of cards; the rest of the facts stays about the same.
const perCardTokens = Math.ceil(JSON.stringify(V['candidate.cards'].items).length / 3 / cards.length);
const largeInputTokens = inputTokens + perCardTokens * (A.largeCandidateCards - cards.length);
const outputTokens = Math.ceil(output.length / 3.5);
const frugal = spend.profiles.find(p => p.id === 'frugal');
const envelope = frugal.envelopes['deploy-report'];
const choices = spend.costModels.map(m => {
  const reasoning = m.reasoningTokens;
  const usd = (inputTokens * m.price.inputPerMTok + (outputTokens + reasoning) * m.price.outputPerMTok) / 1e6;
  return {
    id: m.id, model: m.model, thinking: m.thinking, priceSource: m.price.source,
    inputTokens, outputTokens, reasoningTokens: reasoning, totalTokens: inputTokens + outputTokens + reasoning,
    usdPerReport: Number(usd.toFixed(5)),
    usdPerCandidate: { typical: Number((usd * spend.writesPerCandidate.typical).toFixed(5)), max: Number((usd * spend.writesPerCandidate.max).toFixed(5)) },
    tokensPerCandidate: { typical: (inputTokens + outputTokens + reasoning) * spend.writesPerCandidate.typical, max: (inputTokens + outputTokens + reasoning) * spend.writesPerCandidate.max },
    withinEnvelope: inputTokens <= envelope.inputTokens && outputTokens + reasoning <= envelope.outputTokens,
    large: { cards: A.largeCandidateCards, inputTokens: largeInputTokens, usdPerReport: Number(((largeInputTokens * m.price.inputPerMTok + (outputTokens + reasoning) * m.price.outputPerMTok) / 1e6).toFixed(5)), withinEnvelope: largeInputTokens <= envelope.inputTokens },
  };
});
const outcome = inputTokens <= envelope.inputTokens && outputTokens + choices[0].reasoningTokens <= envelope.outputTokens ? 'full' : 'short';
if (outcome !== 'full') errors.push(`envelope: the frozen sample needs ${inputTokens} input and ${outputTokens + choices[0].reasoningTokens} output tokens, the frugal envelope allows ${envelope.inputTokens} and ${envelope.outputTokens}`);

const report = {
  schemaVersion: 'deploy-report/v1',
  note: 'Generated by build.mjs from the frozen sample. The assessment was written by hand for AGT-5158 in the form the member returns; no model call was made, so tokens are estimates (metered: false).',
  project: facts.project,
  candidate: { releaseId: V.candidate.id, version: V.candidate.version, commit: V.candidate.commit },
  approval: V.approval.id,
  revision: 2,
  revisions: [
    { revision: 1, trigger: 'release.candidate-cut', writtenAt: '2026-12-19T08:41:00Z', outcome: 'full', inSample: false },
    { revision: 2, trigger: 'release.verification-green', writtenAt: assessment.createdAt, outcome, inSample: true, factsDigest: digest },
  ],
  layout: { id: layout.id, revision: layout.revision },
  author: assessment.author,
  spend: {
    profile: 'frugal', model: assessment.model.id, thinking: 'medium',
    envelope, used: { input: inputTokens, output: outputTokens + choices[0].reasoningTokens, metered: false },
    outcome,
  },
  files: { facts: sha(readFileSync(resolve(dir, 'facts.json'), 'utf8')).slice(0, 19), layout: sha(readFileSync(resolve(dir, 'layout.json'), 'utf8')).slice(0, 19) },
};

// ---------------------------------------------------------------- renderer
const esc = s => String(s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
const day = iso => new Date(iso).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' });
const time = iso => new Date(iso).toISOString().slice(11, 16);
const cardKeys = new Set(cards.map(c => c.key));
const linkKeys = html => html.replace(/\b([A-Z]{2,5}-\d{1,6})\b/g, k => cardKeys.has(k) ? `<a href="#card-${k}">${k}</a>` : k);
const fillFigures = text => linkKeys(esc(text)).replace(/\{f:([a-zA-Z.]+)\}/g, (_, id) => `<span class="fact" title="Studio figure ${id}">${esc(facts.figures[id] ?? derived[id])}</span>`);
const STATE = { class: 'Class', passed: 'Passed', open: 'Open', warn: 'Risk', info: 'Note', changed: 'Changed', unchanged: 'Unchanged', listed: 'Listed', succeeded: 'Succeeded' };
const VERDICT = { pass: 'Review passed', concerns: 'Review concerns', 'not-reviewed': 'No review verdict' };

function renderNotes(blockId, notes) {
  return notes.filter(n => n.target === blockId).map(n => `
        <aside class="note ${n.tone}" aria-label="Assessment note">
          <div class="label"><b>Assessment</b><span>${esc(assessment.author.title)}</span><span>${esc(assessment.model.id)}, medium</span><span>${day(assessment.createdAt)} ${time(assessment.createdAt)} UTC</span></div>
          <p class="headline">${fillFigures(n.headline)}</p>
          ${n.text ? `<p>${fillFigures(n.text)}</p>` : ''}
          <p class="basis">Based on: ${n.factRefs.map(esc).join(', ')}</p>
          ${n.proposal ? `<p class="proposal"><span class="tag">Proposal</span> ${esc(n.proposal.question)} <span class="dim">Sent only after the owner confirms in Studio.</span></p>` : ''}
        </aside>`).join('');
}

function renderBlock(block, notes) {
  const value = block.bind === 'figures' ? facts.figures : V[block.bind];
  let body = '';
  switch (block.type) {
    case 'figure-row': {
      const F = facts.figures;
      const row = [[F['cards.total'], 'cards'], [F['cards.plans'], 'plans'], [F['cards.migrations'], 'migration'], [`${F['gate.open']} of ${F['gate.total']}`, 'release checks open'], [F['live.ageDays'], 'days since the last deploy']];
      body = `<ul class="figs">${row.map(([v, l]) => `<li><b>${esc(v)}</b><span>${esc(l)}</span></li>`).join('')}</ul>`;
      break;
    }
    case 'release': {
      const other = block.compareWith ? V[block.compareWith] : null;
      body = `<div class="release"><span class="version">${esc(value.version)}</span><span class="dim"><code>${esc(value.commit.slice(0, 9))}</code> · cut by ${esc(value.cutBy)} on ${day(value.cutAt)} at ${time(value.cutAt)} UTC</span></div>`
        + (other ? `<p class="dim compare">Replaces ${esc(other.version)} on ${esc(other.environment)}, live since ${day(other.deployedAt)} (${esc(other.run)}).</p>` : '');
      break;
    }
    case 'status-list': {
      const items = value.items ?? [{ id: value.id, label: `${value.id} · ${value.label}`, state: 'class', detail: value.rule }];
      const ordered = block.order === 'open-first' ? [...items].sort((a, b) => (a.state === 'warn' ? 0 : 1) - (b.state === 'warn' ? 0 : 1)) : items;
      body = `<ul class="checks">${ordered.map(i => `<li><span class="state ${esc(i.state)}">${esc(STATE[i.state] ?? (block.bind === 'deploy-class' ? 'Class' : i.state))}</span><span>${esc(i.label)}<small>${linkKeys(esc(i.detail))}</small></span></li>`).join('')}</ul>`;
      break;
    }
    case 'checklist': {
      const items = block.order === 'open-first' ? [...value.items].sort((a, b) => (a.state === 'open' ? 0 : 1) - (b.state === 'open' ? 0 : 1)) : value.items;
      body = `<ul class="checks">${items.map(i => `<li><span class="state ${esc(i.state)}">${esc(STATE[i.state] ?? i.state)}</span><span>${esc(i.label)}<small>${linkKeys(esc(i.detail))}</small></span></li>`).join('')}</ul>`;
      break;
    }
    case 'card-list': {
      const groups = new Map();
      for (const c of value.items) { if (!groups.has(c.plan)) groups.set(c.plan, []); groups.get(c.plan).push(c); }
      body = [...groups].map(([plan, list]) => `<p class="group">${esc(plan)} <span class="dim">· ${list.length} ${list.length === 1 ? 'card' : 'cards'}</span></p><ul class="cards">${list.map(c => {
        const tags = [c.verdict !== 'pass' ? `<span class="tag warn">${VERDICT[c.verdict]}</span>` : `<span class="tag">${VERDICT[c.verdict]}</span>`, c.migration ? '<span class="tag warn">Changes stored data</span>' : ''].join('');
        return `<li id="card-${esc(c.key)}"><a class="key" href="#card-${esc(c.key)}">${esc(c.key)}</a><span>${esc(c.title)}</span><span class="tags">${tags}</span></li>`;
      }).join('')}</ul>`).join('');
      break;
    }
    case 'environment': {
      body = `<div class="env"><p><b>${esc(value.environment)}</b> runs ${esc(value.version)} since ${time(value.finishedAt)} UTC (${esc(value.run)}, ${esc(value.state)}), health <span class="state passed">${esc(value.health)}</span>.</p><p><a class="open-stage" href="${esc(value.url)}" rel="noopener">Open ${esc(value.environment)}</a> <span class="dim">${esc(value.url)}</span></p></div>`;
      break;
    }
    case 'release-list': {
      body = `<table><caption class="dim">Last ${Math.min(block.limit ?? 3, value.items.length)} deploys of this project</caption><thead><tr><th>Version</th><th>Deployed</th><th class="num">Cards</th><th>Outcome</th></tr></thead><tbody>${value.items.slice(0, block.limit ?? 3).map(r => `<tr><td><code>${esc(r.version)}</code></td><td>${day(r.deployedAt)}</td><td class="num">${r.cards}</td><td>${r.outcome === 'rolled-back' ? '<span class="state open">Rolled back</span>' : 'Succeeded'}</td></tr>`).join('')}</tbody></table>`;
      break;
    }
    case 'decision': {
      body = `<p class="dim">${esc(value.id)}: deploy to ${esc(value.environment)}, requested by ${esc(value.requestedBy)} at ${time(value.requestedAt)} UTC. Approve, Hold and Reject are in the deploy acceptance view next to this report; the report has no buttons.</p>`;
      break;
    }
  }
  const titles = { figures: 'In figures', candidate: 'Candidate', changes: 'What else changes', 'card-list': 'Cards by plan', 'stage-env': 'Stage environment', 'stage-checks': 'Checks listed in RELEASE.md', signals: 'Risk signals', gate: 'Release checks', class: 'Deploy class', history: 'Recent deploys', approval: 'Approval request' };
  return `
      <div class="block" id="block-${esc(block.id)}">
        <h3>${esc(titles[block.id] ?? block.id)} <span class="src">${esc(block.bind === 'figures' ? 'Studio figures' : value.source)}</span></h3>
        ${body}${renderNotes(block.id, notes)}
      </div>`;
}

const CSS = readFileSync(resolve(dir, 'report.css'), 'utf8');
function renderPage(variant) {
  const notes = variant === 'full' ? assessment.notes : [];
  const banner = variant === 'full'
    ? `Assessment revision ${report.revision} by ${esc(assessment.author.title)} (${esc(assessment.model.id)}, medium), written ${day(assessment.createdAt)} ${time(assessment.createdAt)} UTC on facts read ${time(assessment.factsReadAt)} UTC. Spend profile frugal: about ${report.spend.used.input.toLocaleString('en-GB')} input and ${report.spend.used.output.toLocaleString('en-GB')} output tokens of an envelope of ${envelope.inputTokens.toLocaleString('en-GB')} and ${envelope.outputTokens.toLocaleString('en-GB')} (estimate).`
    : 'Facts only: the Release reporter\'s report budget for this week is used up, so no assessment was written. Every block below is read by Studio. The owner can ask for an assessment once with Ask for an assessment.';
  return `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>Deploy report ${esc(V.candidate.version)}${variant === 'full' ? '' : ', facts only'} | Example (AGT-5158)</title>
  <style>
${CSS}  </style>
</head>
<body>
<header class="host">
  <div class="crumbs">${esc(facts.project)} <span>/ Deploy / ${esc(V.candidate.version)} / Report</span></div>
  <p class="hint">Example rendered by <code>build.mjs</code> from a frozen, invented sample (AGT-5158). Generated file; edit the JSON files and rebuild.</p>
</header>
<main class="report">
  <div class="view-head">
    <h1>Deploy report: ${esc(V.candidate.version)} to ${esc(V.approval.environment)}</h1>
    <p class="prov ${variant}">${banner}</p>
    <nav class="toc" aria-label="Report sections">${layout.sections.map(s => `<a href="#section-${esc(s.id)}">${esc(s.title)}</a>`).join('')}</nav>
  </div>
${layout.sections.map(s => `
  <section class="section" id="section-${esc(s.id)}" aria-labelledby="h-${esc(s.id)}">
    <h2 id="h-${esc(s.id)}">${esc(s.title)}</h2>${s.blocks.map(b => renderBlock(b, notes)).join('')}
    ${variant !== 'full' && s.id === 'questions' ? '<p class="ask"><span class="tag">Studio action</span> Ask for an assessment <span class="dim">(one extra write, counted against next week\'s report line)</span></p>' : ''}
  </section>`).join('')}
  <details class="facts">
    <summary>Sources and digest</summary>
    <table>
      <thead><tr><th>Source</th><th>API</th><th>Read</th></tr></thead>
      <tbody>${facts.sources.map(s => `<tr><td>${esc(s.id)}</td><td><code>${esc(s.api)}</code></td><td>${time(s.readAt)} UTC</td></tr>`).join('')}</tbody>
    </table>
    <p class="dim">Facts digest <code>${esc(digest.slice(0, 23))}…</code>. The assessment is shown only while its digest equals the digest of the facts on screen; otherwise it is marked stale.</p>
  </details>
</main>
</body>
</html>
`;
}

if (write) {
  writeFileSync(resolve(dir, 'facts.json'), JSON.stringify(facts, null, 1) + '\n');
  writeFileSync(resolve(dir, 'assessment.json'), JSON.stringify(assessment, null, 2) + '\n');
  writeFileSync(resolve(dir, 'prompt.txt'), prompt);
  writeFileSync(resolve(dir, 'report.json'), JSON.stringify(report, null, 2) + '\n');
  writeFileSync(resolve(dir, 'cost.json'), JSON.stringify({ estimatedAt: '2026-12-19', method: 'prose 4 and JSON 3 characters per token; reasoning tokens assumed per thinking level; prices from TokenEconomy 0.3.9 valid on 2026-12-19', promptCharacters: prompt.length, promptTokens, platformOverheadTokens: A.platformOverheadTokens, perCardTokens, outputCharacters: output.length, envelope, choices }, null, 2) + '\n');
  writeFileSync(resolve(dir, 'index.html'), renderPage('full'));
  writeFileSync(resolve(dir, 'facts-only.html'), renderPage('facts-only'));
} else {
  for (const [name, variant] of [['index.html', 'full'], ['facts-only.html', 'facts-only']]) {
    let current = '';
    try { current = readFileSync(resolve(dir, name), 'utf8'); } catch { /* missing */ }
    if (current !== renderPage(variant)) errors.push(`${name}: differs from the render; run with --write`);
  }
  if (assessment.factsDigest !== digest) errors.push('assessment.factsDigest: does not match the facts; run with --write');
}

console.log(JSON.stringify({
  ok: errors.length === 0,
  sections: layout.sections.length,
  blocks: blocks.size,
  factBindings: bound,
  factSources: facts.sources.length,
  notes: assessment.notes.length,
  numbersTypedByModel: typedNumbers,
  promptCharacters: prompt.length,
  promptTokens,
  perCardTokens,
  estimate: choices.map(c => ({ id: c.id, input: c.inputTokens, output: c.outputTokens + c.reasoningTokens, usd: c.usdPerReport, withinEnvelope: c.withinEnvelope, large: c.large })),
  outcome,
  errors,
}, null, 1));
process.exit(errors.length ? 1 : 0);
