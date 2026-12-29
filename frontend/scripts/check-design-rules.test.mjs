import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { check, findings, leftAccent, panelBaselineGrowth, rawSpacing } from './check-design-rules.mjs';
import { validateRules, validateRulesFile } from './design-rules-file.mjs';
import { checkDesignSkill, checkDesignSkillFile, updateDesignSkill } from './generate-design-skill.mjs';

const scripts = { lint: 'node scripts/lint/run.mjs all', 'lint:design': 'node scripts/lint/run.mjs design' };
const steps = [{ name: 'design-rules', groups: ['design'], args: [] }];
const rulesFile = rules => [
  '# Studio design rules', '', 'Owner: Design team member', '', 'Version: 1', '',
  ...rules.flatMap(rule => [`### ${rule.id}: Title`, '', `- Kind: ${rule.kind}`, '- Statement: Text.', '- Example: Text.',
    `- Check: \`${rule.check}\``, ...(rule.kind === 'soft' ? ['- Why soft: Runtime only.'] : []), '']),
  '```design-rules', JSON.stringify(rules), '```', '',
].join('\n');

test('the rules file lists every rule with owner, version and a check that exists', () => {
  assert.deepEqual(validateRulesFile(), []);
});

test('the shipped Studio design skill matches the rules file', () => {
  checkDesignSkillFile();
});

test('changing a rule statement requires regenerating the Studio design skill', () => {
  const template = [
    '# Studio design',
    '<!-- BEGIN GENERATED DESIGN RULES -->',
    '<!-- END GENERATED DESIGN RULES -->',
    'Keep this procedure.',
  ].join('\n');
  const hard = { id: 'DR-1', kind: 'hard', statement: 'No accent bars.', check: 'lint:design' };
  const soft = { id: 'DR-2', kind: 'soft', statement: 'Sums add up.', check: 'visual-review' };
  const before = updateDesignSkill(template, rulesFile([hard, soft]));
  const changedRules = rulesFile([hard, { ...soft, statement: 'Visible sums add up.' }]);
  assert.throws(() => checkDesignSkill(before, changedRules), /rules are stale/);

  const after = updateDesignSkill(before, changedRules);
  checkDesignSkill(after, changedRules);
  assert.match(after, /DR-1.*No accent bars\..*lint:design/);
  assert.match(after, /DR-2.*Visible sums add up\./);
  assert.ok(after.startsWith('# Studio design\n'));
  assert.ok(after.endsWith('Keep this procedure.'));
});

test('a hard rule that names no existing lint script fails', () => {
  const valid = [{ id: 'DR-1', kind: 'hard', statement: 'No accent bars.', check: 'lint:design' },
    { id: 'DR-2', kind: 'soft', statement: 'Sums add up.', check: 'visual-review' }];
  assert.deepEqual(validateRules(rulesFile(valid), scripts, steps), []);
  const missing = [{ ...valid[0], check: 'lint:accent-bars' }, valid[1]];
  assert.match(validateRules(rulesFile(missing), scripts, steps).join('\n'), /DR-1 is hard but names no existing lint script/);
  const reviewOnly = [{ ...valid[0], check: 'visual-review' }, valid[1]];
  assert.match(validateRules(rulesFile(reviewOnly), scripts, steps).join('\n'), /DR-1 is hard but names no existing lint script/);
  const notBlocking = { ...scripts, 'lint:extra': 'node scripts/extra.mjs' };
  assert.match(validateRules(rulesFile([{ ...valid[0], check: 'lint:extra' }]), notBlocking, steps).join('\n'), /not a step group of the blocking/);
  assert.match(validateRules(rulesFile([{ ...valid[1], check: 'lint:design' }]), scripts, steps).join('\n'), /DR-2 is soft/);
  assert.match(validateRules(rulesFile(valid).replace('Owner: Design team member', 'Owner: someone'), scripts, steps).join('\n'), /Owner/);
  assert.match(validateRules(rulesFile(valid).replace('- Kind: soft', '- Kind: hard'), scripts, steps).join('\n'), /DR-2 entry kind differs/);
});

test('left accent bars fail; hairline dividers and the nav active bar pass', () => {
  assert.equal(leftAccent('border-left', '3px solid var(--studio-state-danger)'), true);
  assert.equal(leftAccent('border-inline-start', '2px solid var(--studio-border)'), true);
  assert.equal(leftAccent('border-left-color', 'var(--studio-accent)'), true);
  assert.equal(leftAccent('box-shadow', 'inset 3px 0 0 var(--studio-accent)'), true);
  assert.equal(leftAccent('border-left', '1px solid #f00'), true);
  assert.equal(leftAccent('border-left', '1px solid var(--studio-border)'), false);
  assert.equal(leftAccent('border-left', 'none'), false);
  assert.equal(leftAccent('box-shadow', 'inset 3px 0 0 0 var(--studio-nav-active-bar)'), false);
  assert.equal(leftAccent('box-shadow', 'inset 0 1px 0 var(--studio-accent)'), false);
  assert.equal(leftAccent('box-shadow', 'inset 0 0 0 1px var(--studio-accent)'), false);
});

test('uppercase, raw spacing, remote fonts and unguarded animations are found', () => {
  const rows = findings('a.scss', `
    @import url('https://fonts.googleapis.com/css2?family=Inter');
    .a { text-transform: uppercase; padding: 8px var(--studio-spacing-2); margin: 0 auto; animation: spin 1s infinite; }
    .studio-label { text-transform: uppercase; }
    @mixin type-label { text-transform: uppercase; }`);
  assert.deepEqual(rows.map(row => row.category).sort(), ['reducedMotion', 'remoteFont', 'spacing', 'uppercase']);
  assert.deepEqual(rawSpacing('gap', 'calc(var(--studio-spacing-1) * 2)'), []);
  assert.deepEqual(findings('b.scss', '.a { animation: spin 1s; } @media (prefers-reduced-motion: reduce) { .a { animation: none; } }'), []);
});

test('new debt and a grown baseline fail; removals pass', () => {
  const rows = findings('a.scss', '.a { gap: 8px; text-transform: uppercase; }');
  const baseline = { leftAccent: {}, uppercase: { '["a.scss",".a","text-transform","uppercase"]': 1 }, spacing: { 'a.scss': 1 }, reducedMotion: {} };
  assert.deepEqual(check(rows, baseline, [baseline]), []);
  assert.deepEqual(check([], baseline, [baseline]), []);
  assert.equal(check(rows.concat(findings('a.scss', '.b { gap: 4px; }')), baseline).length, 1);
  assert.equal(check(rows, baseline, [{ ...baseline, spacing: {} }]).length, 1);
});

test('DR-29 migrates historical left edge descriptions and still guards area and occurrence counts', () => {
  const legacy = { 'goals@390': ['left edge 40px differs from overview 12px'] };
  const current = { 'work/goals@390': ['left edge'] };
  assert.deepEqual(panelBaselineGrowth(current, [legacy]), []);
  assert.equal(panelBaselineGrowth({ 'context/goals@390': ['left edge'] }, [current]).length, 1);
  assert.equal(panelBaselineGrowth({ 'work/goals@390': ['left edge', 'left edge'] }, [legacy]).length, 1);
});

test('DR-29 permits only the same page, width, element and number of occurrences', () => {
  const table = 'on canvas table#projects';
  const original = { 'wiki@390': [table] };
  assert.deepEqual(panelBaselineGrowth(original, []), []);
  assert.deepEqual(panelBaselineGrowth({}, [original]), []);
  assert.deepEqual(panelBaselineGrowth(original, [original]), []);
  const changed = { 'wiki@390': [table, table, 'on canvas ul#links'], 'wiki@1280': [table], 'new@390': [table] };
  assert.equal(panelBaselineGrowth(changed, [original]).length, 4);
});

// Acceptance: a raw colour in a new component file fails the frontend lint and
// the same file with a token passes. Runs the real lint scripts on a fixture.
test('a new component with a raw colour fails the lint and passes with a token', () => {
  const scriptsDir = dirname(fileURLToPath(import.meta.url));
  const fixture = mkdtempSync(join(tmpdir(), 'design-rules-'));
  try {
    const component = join(fixture, 'src/app/features/new-panel/new-panel.component.scss');
    mkdirSync(dirname(component), { recursive: true });
    mkdirSync(join(fixture, 'projects/studio-ui/src/styles'), { recursive: true });
    writeFileSync(join(fixture, 'projects/studio-ui/src/styles/_tokens-fixture.scss'), ':root { --studio-fg: #111; --studio-spacing-2: 8px; }');
    const lint = script => spawnSync(process.execPath, [join(scriptsDir, script)], {
      env: { ...process.env, STYLE_INVENTORY_ROOT: fixture }, encoding: 'utf8',
    });

    writeFileSync(component, '.new-panel { color: #ff0000; padding: var(--studio-spacing-2); }\n');
    const raw = lint('check-style-tokens.mjs');
    assert.equal(raw.status, 1, raw.stdout + raw.stderr);
    assert.match(raw.stderr, /new-panel\.component\.scss.*#ff0000/);

    writeFileSync(component, '.new-panel { color: var(--studio-fg); padding: var(--studio-spacing-2); }\n');
    const token = lint('check-style-tokens.mjs');
    assert.equal(token.status, 0, token.stdout + token.stderr);
    const design = lint('check-design-rules.mjs');
    assert.equal(design.status, 0, design.stdout + design.stderr);

    writeFileSync(component, '.new-panel { color: var(--studio-fg); border-left: 3px solid var(--studio-fg); }\n');
    assert.equal(lint('check-design-rules.mjs').status, 1);
  } finally {
    rmSync(fixture, { recursive: true, force: true });
  }
});
