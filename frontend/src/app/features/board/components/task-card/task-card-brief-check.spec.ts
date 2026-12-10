import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import { buildBriefCheckBadge } from './task-card-view-model';

const card = (state: string, briefCheck: TaskInfo['briefCheck']) => ({ state, briefCheck }) as TaskInfo;

describe('buildBriefCheckBadge', () => {
  it('shows the running check only on a Ready card', () => {
    expect(buildBriefCheckBadge(card('2-ready', { status: 'pending' }))?.label).toBe('Brief check');
    expect(buildBriefCheckBadge(card('2-ready', { status: 'running' }))?.tone).toBe('running');
    expect(buildBriefCheckBadge(card('3-progress', { status: 'running' }))).toBeNull();
  });

  it('counts open findings from the board projection', () => {
    expect(buildBriefCheckBadge(card('1-preparation', { status: 'findings', findingCount: 3 }))?.label).toBe('3 brief findings');
    expect(buildBriefCheckBadge(card('1-preparation', { status: 'findings', findingCount: 1 }))?.label).toBe('1 brief finding');
  });

  it('shows no chip for settled checks', () => {
    for (const status of ['pass', 'unavailable', 'released', 'skipped'])
      expect(buildBriefCheckBadge(card('2-ready', { status }))).toBeNull();
    expect(buildBriefCheckBadge(card('2-ready', null))).toBeNull();
  });
});
