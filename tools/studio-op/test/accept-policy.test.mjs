// Run: node --test tools/studio-op/test/accept-policy.test.mjs
//
// OA-D5 (Dossier operator-agent-level): the operator agent accepts a card only
// with green evidence and no open decision. Red, missing or disputed evidence
// and decision cards stay with the owner.
//
// AGT-5490: the server answers the same rule. backend.Tests/AcceptanceHintPolicyTests.cs
// reads the same fixtures, so a change to one side alone fails.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { acceptanceVerdict, evaluateAcceptance } from '../src/accept-policy.mjs';
import { card, reviewProjection } from './fake-studio.mjs';

const { cases } = JSON.parse(readFileSync(new URL('./accept-policy-fixtures.json', import.meta.url), 'utf8'));

for (const { name, card: subject, projection, expected } of cases) {
  test(`${expected.acceptable ? 'accepts' : 'refuses'}: ${name}`, () => {
    assert.deepEqual(evaluateAcceptance(subject, projection), expected);
    for (const reason of expected.reasons) assert.ok(reason.detail.length > 0, 'every refusal explains itself');
  });
}

test('the fixtures cover every reason code', () => {
  assert.deepEqual([...new Set(cases.flatMap(entry => entry.expected.reasons.map(reason => reason.code)))].sort(),
    ['decision-card', 'decision-open', 'evidence-disputed', 'evidence-missing', 'evidence-red', 'not-in-human-review']);
});

const evidence = { attemptId: 'review-9', plane: 'Remote', outcome: 'Pass', buildTests: 'passed', evidenceClass: null };

test('the server hint decides when the server sends one', () => {
  const refused = acceptanceVerdict(card('DEMO-1'), reviewProjection({ acceptanceHint: { acceptable: false, evidence,
    reasons: [{ code: 'evidence-red', detail: 'Aspect code-quality blocks: Blocked.', facts: [{ source: 'review-aspect' }] }] } }));
  assert.deepEqual(refused, { acceptable: false, evidence,
    reasons: [{ code: 'evidence-red', detail: 'Aspect code-quality blocks: Blocked.' }] });
  const accepted = acceptanceVerdict(card('DEMO-1'), reviewProjection({ attempts: [],
    acceptanceHint: { acceptable: true, reasons: [], evidence } }));
  assert.deepEqual(accepted, { acceptable: true, reasons: [], evidence });
});

test('a hint that contradicts itself or names no review never accepts', () => {
  const reasons = [{ code: 'decision-open', detail: 'Waiting.' }];
  for (const hint of [{ acceptable: true, reasons, evidence }, { acceptable: true, reasons: [], evidence: null }])
    assert.equal(acceptanceVerdict(card('DEMO-1'), reviewProjection({ acceptanceHint: hint })).acceptable, false);
});

test('without a usable hint the tool computes the answer itself', () => {
  for (const acceptanceHint of [undefined, null, {}, { acceptable: 'yes', reasons: [] }, { acceptable: true }]) {
    assert.equal(acceptanceVerdict(card('DEMO-1'), reviewProjection({ acceptanceHint })).acceptable, true);
    assert.deepEqual(acceptanceVerdict(card('DEMO-1'), reviewProjection({ attempts: [], acceptanceHint })).reasons
      .map(reason => reason.code), ['evidence-missing']);
  }
});
