import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, TestInfo } from '@playwright/test';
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

export async function captureDecisionSurface(surface: Locator, testInfo: TestInfo, file: string): Promise<void> {
  const root = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
  const round = process.env.DECISION_EVIDENCE_ROUND ?? 'final';
  const directory = join(root, 'decision-records', round);
  mkdirSync(directory, { recursive: true });
  await surface.screenshot({ path: join(directory, file) });
}
