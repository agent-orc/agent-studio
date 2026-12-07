// Parity proof for the ESLint -> Oxlint switch (AGT-4754). The seeded fixtures
// hold at least one violation and one allowed case per rule. `expected-findings.json`
// is what the old ESLint setup reported on them; `known-differences.json` lists
// each place where Oxlint anchors or decides differently, with the reason. Any
// other difference fails, so an Oxlint upgrade or a rule change is caught here.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { after, before, test } from 'node:test';

import templateConfig from '../template-lint/config.mjs';
import { diffFindings, frontendDir, runNewChain, sortFindings, stageFixtureRoot } from './chain.mjs';

const parityDir = path.join(frontendDir, 'scripts/lint/parity');
const readJson = (name) => JSON.parse(fs.readFileSync(path.join(parityDir, name), 'utf8'));

let root;
let actual;
before(() => {
  root = stageFixtureRoot(path.join(parityDir, 'fixtures'));
  actual = runNewChain(root);
});
after(() => fs.rmSync(root, { recursive: true, force: true }));

function applyKnownDifferences(expected, differences) {
  const result = [...expected];
  for (const difference of differences) {
    const index = result.findIndex(
      (finding) => finding.file === difference.file && finding.rule === difference.rule && finding.line === difference.eslintLine,
    );
    let template = { severity: 2, message: '' };
    if (difference.eslintLine !== null) {
      assert.notEqual(index, -1, `known difference does not match an ESLint finding: ${JSON.stringify(difference)}`);
      [template] = result.splice(index, 1);
    }
    if (difference.oxlintLine !== null) {
      result.push({ ...template, file: difference.file, rule: difference.rule, line: difference.oxlintLine });
    }
  }
  return sortFindings(result);
}

test('the new lint chain reports the same findings as ESLint on the fixtures', () => {
  const expected = applyKnownDifferences(readJson('expected-findings.json'), readJson('known-differences.json'));
  const { missing, unexpected } = diffFindings(expected, actual);
  assert.deepEqual({ missing, unexpected }, { missing: [], unexpected: [] });
});

// This rule can never fire on a TypeScript module: both parsers reject the
// syntax first, and the `<rule>.ts` fixture pins that parse error instead.
const PARSER_ENFORCED = ['no-nonoctal-decimal-escape'];

test('every configured rule has a seeded violation', () => {
  const oxlintRules = Object.entries(JSON.parse(fs.readFileSync(path.join(frontendDir, '.oxlintrc.json'), 'utf8')).rules)
    .filter(([, setting]) => (Array.isArray(setting) ? setting[0] : setting) !== 'off')
    .map(([rule]) => rule.replace(/^(eslint|typescript)\//, ''));
  const configured = [...oxlintRules, ...Object.keys(templateConfig.rules)];
  const expected = readJson('expected-findings.json');
  const reported = new Set(expected.map((finding) => finding.rule));
  for (const rule of PARSER_ENFORCED) {
    assert.ok(expected.some((finding) => finding.rule === 'parse-error' && finding.file === `src/app/ts-rules/${rule}.ts`), rule);
    reported.add(rule);
  }
  assert.deepEqual(configured.filter((rule) => !reported.has(rule)), []);
});
