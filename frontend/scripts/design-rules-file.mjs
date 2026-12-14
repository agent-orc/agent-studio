// Reads docs/quality/design/studio-design-rules.md and checks that every hard
// rule names a lint script that exists and runs in the blocking `npm run lint`
// (AGT-5040). Soft rules name `visual-review`.
import { readFileSync } from 'node:fs';
import { lintSteps } from './lint/steps.mjs';

export const rulesPath = new URL('../../docs/quality/design/studio-design-rules.md', import.meta.url);
const packagePath = new URL('../package.json', import.meta.url);

export function parseRules(markdown) {
  const block = markdown.match(/^```design-rules[ \t]*\r?\n([\s\S]*?)^```[ \t]*$/m);
  if (!block) throw new Error('studio-design-rules.md has no ```design-rules block.');
  return JSON.parse(block[1]);
}

// The lint group a package script runs, when it is a frontend lint group.
const lintGroup = command => command?.match(/^node scripts\/lint\/run\.mjs ([\w-]+)$/)?.[1];

export function validateRules(markdown, scripts, steps = lintSteps('all')) {
  const errors = [];
  let rules;
  try { rules = parseRules(markdown); } catch (error) { return [error.message]; }
  if (!Array.isArray(rules) || rules.length === 0) return ['The design-rules block must be a non-empty array.'];
  if (!/^Owner: Design team member$/m.test(markdown)) errors.push('The rules file must name "Owner: Design team member".');
  if (!/^Version: \d+/m.test(markdown)) errors.push('The rules file must carry a "Version: <n>" line.');
  if (lintGroup(scripts.lint) !== 'all') errors.push('package.json "lint" must run every frontend lint step (node scripts/lint/run.mjs all).');
  const groups = new Set(steps.flatMap(step => step.groups));
  const ids = new Set();
  for (const rule of rules) {
    const id = rule?.id;
    if (!/^DR-\d+$/.test(id ?? '')) { errors.push(`Rule ${JSON.stringify(rule)} has no DR-<n> id.`); continue; }
    if (ids.has(id)) errors.push(`${id} appears twice.`);
    ids.add(id);
    if (typeof rule.statement !== 'string' || !rule.statement.trim()) errors.push(`${id} has no statement.`);
    if (rule.kind === 'soft') {
      if (rule.check !== 'visual-review') errors.push(`${id} is soft, so its check is visual-review, not ${JSON.stringify(rule.check)}.`);
    } else if (rule.kind === 'hard') {
      const group = lintGroup(scripts[rule.check]);
      if (typeof rule.check !== 'string' || !scripts[rule.check]) errors.push(`${id} is hard but names no existing lint script (${JSON.stringify(rule.check)}).`);
      else if (!group || !groups.has(group)) errors.push(`${id} names ${rule.check}, which is not a step group of the blocking frontend lint run.`);
    } else {
      errors.push(`${id} has kind ${JSON.stringify(rule.kind)}; use hard or soft.`);
    }
    const entry = markdown.match(new RegExp(`^### ${id}:[^\\n]*\\n([\\s\\S]*?)(?=^#{2,3} |(?![\\s\\S]))`, 'm'))?.[1];
    if (!entry) { errors.push(`${id} has no "### ${id}:" entry.`); continue; }
    if (!entry.includes(`- Kind: ${rule.kind}\n`)) errors.push(`${id} entry kind differs from the design-rules block.`);
    if (!entry.includes(`- Check: \`${rule.check}\``)) errors.push(`${id} entry check differs from the design-rules block.`);
    if (!/^- Example: /m.test(entry)) errors.push(`${id} entry has no example.`);
    if (rule.kind === 'soft' && !/^- Why soft: /m.test(entry)) errors.push(`${id} is soft but does not say why it cannot be checked statically.`);
  }
  for (const [, id] of markdown.matchAll(/^### (DR-\d+):/gm)) {
    if (!ids.has(id)) errors.push(`${id} has an entry but is missing from the design-rules block.`);
  }
  return errors;
}

export function validateRulesFile() {
  const { scripts } = JSON.parse(readFileSync(packagePath, 'utf8'));
  return validateRules(readFileSync(rulesPath, 'utf8'), scripts);
}
