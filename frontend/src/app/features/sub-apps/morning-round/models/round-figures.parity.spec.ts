import { describe, expect, it } from 'vitest';
import recording from '../../../../../../../testdata/morning-round/figures.json';
import type { DecideItem } from '../../../decide';
import {
  bugsFigure, deploysFigure, environmentsFigure, questionsFigure, quotaFigure, reviewFigure,
  type BugsAnswer, type CycleTimeAnswer, type DeployRunPage, type OperationsAnswer, type QuotaAnswer, type RoundFigure,
} from './round-figures';
import type { RoundProject } from './round-project';

interface Case<T> { readonly answer: T; readonly value: string; readonly note: string }

/** TypeScript reads the literal shapes of the file; the routes answer with these. */
const RECORDED = recording as unknown as {
  readonly now: string;
  readonly projectId: string;
  readonly questions: readonly Case<{ readonly items: readonly DecideItem[]; readonly unread: number }>[];
  readonly deploys: readonly Case<{ readonly succeeded: DeployRunPage; readonly failed: DeployRunPage }>[];
  readonly environments: readonly Case<OperationsAnswer>[];
  readonly bugs: readonly Case<BugsAnswer>[];
  readonly review: readonly Case<CycleTimeAnswer>[];
  readonly quota: readonly Case<QuotaAnswer>[];
};
const PROJECT: RoundProject = { id: RECORDED.projectId, name: 'One', shortCode: 'ONE', workspaceId: 'ws', workspaceName: 'W', segment: 'one' };
const NOW = Date.parse(RECORDED.now);

/** The board route is held to the same recording by MorningRoundBoardParityTests. */
describe('the recorded figures of the morning round', () => {
  const check = <T>(cases: readonly Case<T>[], figure: (answer: T) => RoundFigure, unit = true) => {
    expect(cases.length).toBeGreaterThan(0);
    for (const { answer, value, note } of cases) {
      const shown = figure(answer);
      expect([unit && shown.unit ? `${shown.value} ${shown.unit}` : shown.value, shown.note]).toEqual([value, note]);
    }
  };

  it('are those of the page', () => {
    check(RECORDED.questions, answer => questionsFigure(answer.items, answer.unread, PROJECT, NOW), false);
    check(RECORDED.deploys, answer => deploysFigure(answer.succeeded, answer.failed, PROJECT, NOW));
    check(RECORDED.environments, answer => environmentsFigure(answer, PROJECT));
    check(RECORDED.bugs, answer => bugsFigure(answer, PROJECT));
    check(RECORDED.review, answer => reviewFigure(answer, PROJECT));
    check(RECORDED.quota, answer => quotaFigure(answer, NOW));
  });
});
