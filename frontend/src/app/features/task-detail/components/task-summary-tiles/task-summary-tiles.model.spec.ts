import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import type { PipelineExecutionRecord } from '../../../task-pipeline';
import type { ProtocolVerdict } from '../protocol-pane/protocol-verdict';
import { buildSummaryTiles } from './task-summary-tiles.model';

const outcome = { status: 'succeeded', label: 'Succeeded', detail: 'All checks passed.' } as ProtocolVerdict;

function info(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return { id: 'task-1', taskKey: 'ws::task-1', title: 'A task', state: '5-human-review', ...overrides } as TaskInfo;
}

function tiles(overrides: Partial<Parameters<typeof buildSummaryTiles>[0]> = {}) {
  return buildSummaryTiles({
    info: info(), outcome, running: false, elapsed: '', execution: null, stepNames: new Map(), commits: 0, ...overrides,
  });
}

describe('task summary tiles (AGT-5021)', () => {
  it('shows four tiles, each opening the pane that holds its facts', () => {
    expect(tiles().map(tile => [tile.id, tile.pane])).toEqual([
      ['now', 'overview'], ['pipeline', 'activity'], ['proof', 'code'], ['cost', 'cost'],
    ]);
  });

  it('names a live run with its elapsed time and opens Activity', () => {
    const [now] = tiles({ running: true, elapsed: '4m 12s' });
    expect(now.value).toBe('Running · 4m 12s');
    expect(now.pane).toBe('activity');
    expect(now.tone).toBe('running');
  });

  it('counts passed pipeline steps and leaves skipped steps out of the total', () => {
    const execution = {
      attempt: 2,
      startedAt: '2026-12-14T12:00:00Z',
      completedAt: '2026-12-14T12:04:42Z',
      steps: [
        { stepId: 'brief', status: 'passed' },
        { stepId: 'core', status: 'passed' },
        { stepId: 'review', status: 'failed' },
        { stepId: 'docs', status: 'skipped' },
        { stepId: 'merge', status: 'pending' },
      ],
    } as unknown as PipelineExecutionRecord;
    const pipeline = tiles({ execution, stepNames: new Map([['core', 'Agent run']]) })[1];
    expect(pipeline.value).toBe('2/4 passed · 4m 42s');
    expect(pipeline.detail).toBe('Attempt 2 · 1 need attention');
    expect(pipeline.steps.map(step => step.tone)).toEqual(['success', 'success', 'danger', 'neutral', 'neutral']);
    expect(pipeline.steps[1].title).toBe('Agent run: passed');
  });

  it('sums commits, reviews and the branch, and sends a concept card to Team', () => {
    const proof = tiles({
      commits: 1,
      info: info({ gitContext: { branch: 'task/agt-1' }, reviewProjection: { attempts: [{}, {}] } as unknown as TaskInfo['reviewProjection'] }),
    })[2];
    expect(proof.value).toBe('1 commit · 2 reviews');
    expect(proof.detail).toBe('task/agt-1');
    expect(tiles({ info: info({ mode: 'concept' }) })[2].pane).toBe('team');
  });

  it('shows spend and the relation counts, or says that nothing was recorded', () => {
    const cost = tiles({
      info: info({
        tokenSummary: { totalTokens: 182_000, estimatedApiCostUsd: 1.04 } as TaskInfo['tokenSummary'],
        references: { dependsOn: [{}], relatedTo: ['AGT-2'], blockedBy: [], supersedes: [] } as unknown as TaskInfo['references'],
      }),
    })[3];
    expect(cost.value).toMatch(/^\$1\.04 · 182(\.0)?k tok$/);
    expect(cost.detail).toBe('1 dependency · 1 reference');
    expect(tiles()[3].value).toBe('–');
    expect(tiles({ info: info({ tokenSummary: { totalTokens: 0 } as TaskInfo['tokenSummary'] }) })[3].value).toBe('No usage recorded');
    expect(tiles()[3].detail).toBe('0 dependencies · 0 references');
  });
});
