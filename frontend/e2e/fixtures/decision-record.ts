import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page, TestInfo } from '@playwright/test';
import type { DecisionRecord } from '../../src/app/features/decision-records/decision-record';

const decidedAt = '2026-12-10T10:42:00Z';

export const releaseDecision: DecisionRecord = {
  id: 'DEC-AGT-17',
  question: 'Should the release use the existing review checklist for frontend changes?',
  status: 'decided',
  options: [{ id: 'accepted', label: 'Add a checklist' }, { id: 'rejected', label: 'Keep the existing checklist' }],
  choice: 'rejected',
  reasons: 'The existing review checklist covers frontend changes.',
  deciders: [{ kind: 'owner', identity: 'Studio Owner', verdict: 'rejected', atUtc: decidedAt, shadow: false }],
  timeline: [{ atUtc: decidedAt }],
};

export async function captureDecisionSurface(surface: Locator | Page, testInfo: TestInfo, file: string): Promise<void> {
  const root = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
  const round = process.env.DECISION_EVIDENCE_ROUND ?? 'final';
  const directory = join(root, 'decision-records', round);
  mkdirSync(directory, { recursive: true });
  await surface.screenshot({ path: join(directory, file) });
}

const authorAt = '2026-12-10T10:35:00Z';
const teamThen = '3c'.repeat(20);

/** AGT-4975: the versions then and today; the team changed twice since. */
export const decisionVersions = [
  { kind: 'team', id: 'ws-demo:PROJ-002', then: { version: teamThen, number: 7, atUtc: '2026-12-10T08:12:00Z' },
    today: { version: '8d'.repeat(20), number: 9, atUtc: '2026-12-12T16:40:00Z' }, changed: true, between: 2, retained: true },
  { kind: 'team-member', id: 'prs_quality', then: { version: '4', number: 4, atUtc: '2026-12-09T13:00:00Z' },
    today: { version: '4', number: 4, atUtc: '2026-12-09T13:00:00Z' }, changed: false, between: null, retained: true },
  { kind: 'prompt', id: 'team-member-occurrence:prs_quality', then: { version: 'sha256:' + '5e'.repeat(32), number: 12, atUtc: '2026-12-08T09:30:00Z' },
    today: { version: 'sha256:' + '5e'.repeat(32), number: 12, atUtc: '2026-12-08T09:30:00Z' }, changed: false, between: null, retained: true },
  { kind: 'document', id: 'docs/release/checklist.md', then: { version: 'git:41a8e55', number: null, atUtc: null },
    today: null, changed: false, between: null, retained: false },
  { kind: 'model', id: 'gpt-6-sol', then: { version: 'codex:gpt-6-sol:high', number: null, atUtc: null },
    today: null, changed: false, between: null, retained: false },
  { kind: 'platform', id: 'studio', then: { version: '9f'.repeat(20), number: null, atUtc: null },
    today: { version: '9f'.repeat(20), number: null, atUtc: null }, changed: false, between: null, retained: false },
];
const sources = [
  { ref: 'docs/release/checklist.md', kind: 'document', revision: 'git:41a8e55' },
  { ref: 'docs/review/keyboard-navigation.md', kind: 'rule', revision: 'git:70fc201' },
  { ref: 'AGT-183', kind: 'card', revision: 'brief:3' },
];
const review = {
  kind: 'team-member' as const, identity: 'Quality lead', atUtc: authorAt, shadow: false,
  verdict: 'rejected', readSources: sources,
  citations: [
    { ref: sources[0].ref, weight: 'decisive' as const, quote: 'The current checklist includes keyboard navigation.', missingFromReadList: false },
    { ref: sources[1].ref, weight: 'cited' as const, quote: 'Use the common review criteria for each frontend release.', missingFromReadList: false },
  ],
};
const owner = { ...releaseDecision.deciders[0], readSources: [sources[0]] };

export const detailedDecision: DecisionRecord = {
  ...releaseDecision,
  project: 'PROJ-002',
  sensitivity: 'Internal',
  versions: [
    { kind: 'team', id: 'ws-demo:PROJ-002', version: teamThen },
    { kind: 'team-member', id: 'prs_quality', version: '4' },
    { kind: 'prompt', id: 'team-member-occurrence:prs_quality', version: 'sha256:' + '5e'.repeat(32) },
    { kind: 'document', id: 'docs/release/checklist.md', version: 'git:41a8e55' },
    { kind: 'model', id: 'gpt-6-sol', version: 'codex:gpt-6-sol:high' },
    { kind: 'platform', id: 'studio', version: '9f'.repeat(20) },
  ],
  places: { cardKeys: ['AGT-183'], documentPaths: [sources[0].ref], dossierEntries: [], teamMemberIds: ['prs_quality'] },
  deciders: [review, owner],
  timeline: [
    { atUtc: authorAt, kind: 'recommendation', choice: 'rejected', status: 'open', deciders: [review],
      reasons: 'Keep one checklist for every frontend release.' },
    { atUtc: decidedAt, kind: 'chosen', choice: 'rejected', status: 'decided', deciders: [owner], reasons: releaseDecision.reasons },
  ],
};

const noUsage = { calls: 0, tokens: 0, listUsd: null, unpricedTokens: 0, missingUsage: 0 };
const inspect = { ...noUsage, calls: 2, tokens: 3800, listUsd: 0.024 };
const confirm = { ...noUsage, calls: 1, tokens: 1100, listUsd: 0.009 };
const followUp = { ...noUsage, calls: 1, tokens: 2400, listUsd: 0.018 };

export async function stubDecisionDetail(page: Page, rich = false): Promise<void> {
  const url = '**/api/decision-records/' + releaseDecision.id;
  const record = rich ? detailedDecision : releaseDecision;
  await page.route(url, route => route.fulfill({ json: record }));
  await page.route(url + '/context', route => route.fulfill({ json: {
    canOverride: rich, workspace: 'ws-demo', articles: rich
      ? [{ scope: 'installation', slug: 'release-decision', title: 'The frontend release checklist' }] : [],
  } }));
  await page.route(url + '/versions', route => route.fulfill({ json: decisionVersions }));
  await page.route(`**/api/versions/team/ws-demo%3APROJ-002/${teamThen}`, route => route.fulfill({ json: {
    kind: 'team', id: 'ws-demo:PROJ-002', version: teamThen, retained: true, number: 7, atUtc: '2026-12-10T08:12:00Z',
    content: JSON.stringify({ schemaVersion: 1, members: ['prs_quality', 'prs_release'], relations: [], rights: [] }, null, 2),
  } }));
  await page.route(url + '/cost', route => route.fulfill({ json: {
    decisionId: record.id,
    ledgerAvailable: rich,
    making: { total: { ...noUsage, calls: 3, tokens: 4900, listUsd: 0.033 },
      byDecider: [{ key: 'Quality lead', totals: inspect }, { key: 'Release review', totals: confirm }] },
    waiting: { affectedCards: 1, totalMilliseconds: 420000,
      cards: [{ card: 'AGT-183', link: '#/tasks/AGT-183', milliseconds: 420000, held: false }] },
    consequences: { total: followUp, items: [
      { kind: 'card', id: 'AGT-184', link: '#/tasks/AGT-184', usage: noUsage },
      { kind: 'round', id: 'review-round-2', link: '#/tasks/AGT-183?view=timeline:protocol', usage: followUp },
      { kind: 'deploy', id: 'deploy-12', link: '/api/projects/PROJ-002/deploy/deployments/deploy-12', usage: noUsage },
    ] },
    aftermath: [{ card: 'AGT-183', link: '#/tasks/AGT-183', reviewOutcome: 'passed', reviewedAt: decidedAt, linkedBugs: ['AGT-184'] }],
  } }));
}

const holdAt = '2026-12-13T09:12:00Z';
const teamVersion = '7b'.repeat(20);
const teamStep = (role: string, extra: Record<string, unknown> = {}) => ({
  flow: 'sha256:brief-rev-4', role, decisionKind: 'card.object', right: 'with-second-opinion', teamVersion,
  shadow: true, ...extra,
});
const steward = {
  kind: 'team-member' as const, identity: 'prs_card_steward', verdict: 'release', atUtc: '2026-12-13T09:13:10Z',
  shadow: true, model: 'gpt-6-sol', thinkingLevel: 'medium',
};
const qualityLead = {
  kind: 'team-member' as const, identity: 'prs_quality_lead', verdict: 'keep', atUtc: '2026-12-13T09:13:02Z',
  shadow: true, model: 'claude-sonnet-5-5', thinkingLevel: 'high',
};
const projectLead = {
  kind: 'team-member' as const, identity: 'prs_project_lead', verdict: 'keep', atUtc: '2026-12-13T09:14:20Z',
  shadow: true, model: 'gpt-6-sol', thinkingLevel: 'high',
};

/** AGT-4982: a Card steward brief-check hold decided by the team in Shadow, split and adjudicated. */
export const shadowHoldDecision: DecisionRecord = {
  id: 'DEC-AGT-58',
  project: 'PROJ-002',
  question: 'Brief check for AGT-412: hold or release?',
  status: 'open',
  options: [
    { id: 'findings', label: 'Hold for findings' }, { id: 'release', label: 'Release' },
    { id: 'release-after-edit', label: 'Release after edit' }, { id: 'keep', label: 'Keep holding' },
  ],
  choice: 'findings',
  reasons: 'The brief names no follow-up card for the deferred migration.',
  sensitivity: 'sensitive',
  places: { cardKeys: ['AGT-412'], teamMemberIds: ['prs_card_steward', 'prs_quality_lead', 'prs_project_lead'], dossierEntries: [] },
  deciders: [steward, qualityLead, projectLead],
  timeline: [
    { atUtc: holdAt, kind: 'findings', status: 'open', choice: 'findings', deciders: [],
      reasons: 'The brief names no follow-up card for the deferred migration.' },
    { atUtc: '2026-12-13T09:12:40Z', kind: 'team-start', status: 'open', deciders: [],
      reasons: `The team grants 'with-second-opinion' for 'card.object' in team version ${teamVersion}.`,
      teamDecision: teamStep('start') },
    { atUtc: qualityLead.atUtc, kind: 'team-second-opinion', status: 'open', choice: 'keep', deciders: [qualityLead],
      sensitivity: 'sensitive', reasons: 'Without the follow-up card the migration debt has no owner.',
      teamDecision: teamStep('second-opinion', { memberId: qualityLead.identity }) },
    { atUtc: steward.atUtc, kind: 'team-first', status: 'open', choice: 'release', deciders: [steward],
      sensitivity: 'not-sensitive', reasons: 'The migration is named in the out-of-scope list, so the brief is complete.',
      teamDecision: teamStep('first', { memberId: steward.identity }) },
    { atUtc: steward.atUtc, kind: 'team-comparison', status: 'open', deciders: [],
      reasons: "First verdict 'release' and second opinion 'keep' differ.", teamDecision: teamStep('comparison', { comparison: 'split' }) },
    { atUtc: projectLead.atUtc, kind: 'team-dispute', status: 'open', choice: 'keep', deciders: [projectLead],
      sensitivity: 'sensitive', reasons: 'Out of scope still needs a named card; keep the hold until it exists.',
      teamDecision: teamStep('dispute', { memberId: projectLead.identity }) },
    { atUtc: projectLead.atUtc, kind: 'team-outcome', status: 'open', choice: 'keep', deciders: [],
      reasons: 'Decided by prs_project_lead as dispute: Out of scope still needs a named card; keep the hold until it exists.',
      teamDecision: teamStep('outcome', { memberId: projectLead.identity }) },
  ],
};
