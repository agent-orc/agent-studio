// Injects one fault at a time into a copy of the example and expects build.mjs to reject it.
//   node docs/deploy-report-member/example/faults.mjs
// Writes ../assets/fault-checks.json. Exit 1 when a fault is accepted.
import { execFileSync } from 'node:child_process';
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const docs = resolve(dir, '../..');

const FAULTS = [
  { id: 'typed-number', file: 'assessment.json', what: 'A note types a count with digits instead of a figure placeholder',
    apply: a => { a.notes[0].headline = 'Approving puts 9 cards on Production.'; } },
  { id: 'approve-proposal', file: 'assessment.json', what: 'A note proposes to answer the approval itself',
    apply: a => { a.notes[5].proposal = { kind: 'decision.answer', decision: 'DR-1', option: 'approve', label: 'Approve' }; } },
  { id: 'unknown-target', file: 'assessment.json', what: 'A note targets a block the layout does not have',
    apply: a => { a.notes[2].target = 'rollback-plan'; } },
  { id: 'unknown-fact', file: 'assessment.json', what: 'A note relies on a fact the host does not read',
    apply: a => { a.notes[3].factRefs = ['incident.history']; } },
  { id: 'unknown-identifier', file: 'assessment.json', what: 'A note names a card that is not in the candidate',
    apply: a => { a.notes[4].text = 'HRB-499 is also part of this release.'; } },
  { id: 'wrong-binding', file: 'layout.json', what: 'A card list block is bound to the release checks',
    apply: l => { l.sections[1].blocks[0].bind = 'gate.checks'; } },
  { id: 'missing-stage-section', file: 'layout.json', what: 'The layout drops the Stage section',
    apply: l => { l.sections = l.sections.filter(s => s.id !== 'stage'); } },
  { id: 'stale-assessment', file: 'facts.json', what: 'A fact changes after the assessment was written',
    apply: f => { f.values['gate.checks'].items[3].state = 'passed'; } },
];

const results = [];
for (const fault of FAULTS) {
  const root = mkdtempSync(join(tmpdir(), 'drm-fault-'));
  cpSync(resolve(docs, 'deploy-report-member'), join(root, 'deploy-report-member'), { recursive: true });
  cpSync(resolve(docs, 'agent-maintained-views/schema'), join(root, 'agent-maintained-views/schema'), { recursive: true });
  const file = join(root, 'deploy-report-member/example', fault.file);
  const data = JSON.parse(readFileSync(file, 'utf8'));
  fault.apply(data);
  writeFileSync(file, JSON.stringify(data, null, 1));
  let rejected = false;
  let first = '';
  try {
    execFileSync(process.execPath, [join(root, 'deploy-report-member/example/build.mjs')], { stdio: 'pipe' });
  } catch (e) {
    rejected = e.status === 1;
    first = (JSON.parse(e.stdout.toString()).errors ?? []).find(m => !m.includes('differs from the render')) ?? '';
  }
  rmSync(root, { recursive: true, force: true });
  results.push({ id: fault.id, what: fault.what, rejected, firstError: first });
}

const out = { checkedAt: new Date().toISOString().slice(0, 10), faults: results.length, rejected: results.filter(r => r.rejected).length, results };
writeFileSync(resolve(dir, '../assets/fault-checks.json'), JSON.stringify(out, null, 1) + '\n');
console.log(JSON.stringify(out, null, 1));
process.exit(out.rejected === out.faults ? 0 : 1);
