import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../models/task.model';
import { availableTaskPanes, buildTaskPaneTabs, changedFileCount, resolveTaskPane } from './task-panes.model';

function info(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return { id: 'task-1', taskKey: 'ws::task-1', title: 'A task', state: '2-ready', ...overrides } as TaskInfo;
}

const concept = (overrides: Partial<TaskInfo> = {}) => info({
  mode: 'concept',
  conceptDossier: { repoRelativePath: 'docs/concept/index.html' } as TaskInfo['conceptDossier'],
  ...overrides,
});

describe('card tabs', () => {
  const standard = ['overview', 'brief', 'code', 'tests', 'delivery', 'pictures', 'team', 'activity', 'cost', 'related'];

  it('adds Concept after Brief and retains Code for a concept card', () => {
    expect(availableTaskPanes(info())).toEqual(standard);
    expect(availableTaskPanes(concept())).toEqual([...standard.slice(0, 2), 'concept', ...standard.slice(2)]);
  });

  it('opens Overview in every lane and retains a supported selection', () => {
    for (const state of ['2-ready', '3-progress', '5-human-review', '5e-escalated', '6-completed']) {
      const detail = { info: info({ state: state as TaskInfo['state'] }) };
      expect(resolveTaskPane(null, detail)).toBe('overview');
      expect(resolveTaskPane('concept', detail)).toBe('overview');
      expect(resolveTaskPane('team', detail)).toBe('team');
    }
    expect(resolveTaskPane('concept', { info: concept() })).toBe('concept');
  });

  it('counts shared paths once and omits the badge when file lists are incomplete', () => {
    const commit = { filesChanged: 2, files: ['main.ts', 'detail.ts'] } as NonNullable<TaskInfo['commit']>;
    expect(changedFileCount(info({ commits: [commit, { ...commit, files: ['detail.ts', 'card.ts'] }] }))).toBe(3);
    expect(changedFileCount(info({ commit }))).toBe(2);
    expect(changedFileCount(info({ commit: { ...commit, files: [] } }))).toBeUndefined();
  });

  it('displays known counts including zero and leaves unknown counts blank', () => {
    const tabs = buildTaskPaneTabs(['code', 'tests', 'pictures', 'team'], { code: 4, tests: 0, pictures: 3 });
    expect(tabs.map(tab => tab.badge)).toEqual([4, 0, 3, null]);
  });
});
