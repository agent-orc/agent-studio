import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../models/task.model';
import { availableTaskPanes, buildTaskPaneTabs, defaultTaskPane, resolveTaskPane } from './task-panes.model';

function info(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return { id: 'task-1', taskKey: 'ws::task-1', title: 'A task', state: '2-ready', ...overrides } as TaskInfo;
}

const concept = (overrides: Partial<TaskInfo> = {}) => info({
  mode: 'concept',
  conceptDossier: { repoRelativePath: 'docs/concept/index.html' } as TaskInfo['conceptDossier'],
  ...overrides,
});

describe('task detail panes (AGT-5021)', () => {
  it('lists Brief, Runs, Review, Changes, Relations and Result for a coding card', () => {
    expect(availableTaskPanes(info())).toEqual(['brief', 'runs', 'review', 'changes', 'relations', 'result']);
  });

  it('adds Concept and drops Changes for a concept card with a Dossier', () => {
    expect(availableTaskPanes(concept())).toEqual(['brief', 'concept', 'runs', 'review', 'relations', 'result']);
  });

  it('keeps the result closed until a reader requests it, including in review', () => {
    expect(defaultTaskPane({ info: info(), statusMarkdown: null })).toBe('brief');
    expect(defaultTaskPane({ info: info({ state: '3-progress' }), statusMarkdown: '# old result' })).toBe('runs');
    expect(defaultTaskPane({ info: info({ state: '5-human-review' }), statusMarkdown: null })).toBe('brief');
    expect(defaultTaskPane({ info: info({ state: '5-human-review' }), statusMarkdown: '# result' })).toBe('brief');
    expect(defaultTaskPane({ info: info({ state: '5e-escalated' }), statusMarkdown: null })).toBe('review');
    expect(defaultTaskPane({ info: info({ state: '6-completed' }), statusMarkdown: '# done' })).toBe('brief');
    expect(defaultTaskPane({
      info: concept({ state: '5-human-review', conceptReview: { question: 'Review it' } as TaskInfo['conceptReview'] }),
      statusMarkdown: null,
    })).toBe('concept');
    expect(defaultTaskPane({ info: concept({ state: '5-human-review' }), statusMarkdown: '# result' })).toBe('concept');
    expect(defaultTaskPane({ info: concept({ state: '6-completed' }), statusMarkdown: '# result' })).toBe('brief');
  });

  it('keeps a requested pane the card shows and falls back otherwise', () => {
    expect(resolveTaskPane('review', { info: info({ state: '5-human-review' }), statusMarkdown: null })).toBe('review');
    expect(resolveTaskPane('changes', { info: concept(), statusMarkdown: null })).toBe('brief');
    expect(resolveTaskPane('concept', { info: info(), statusMarkdown: null })).toBe('brief');
    expect(resolveTaskPane(null, { info: info({ state: '3-progress' }), statusMarkdown: null })).toBe('runs');
  });

  it('marks a live run on Runs and counts commits on Changes', () => {
    const tabs = buildTaskPaneTabs(['brief', 'runs', 'changes'], { running: true, commits: 3 });
    expect(tabs.map(tab => tab.testid)).toEqual(['task-pane-tab-brief', 'task-pane-tab-runs', 'task-pane-tab-changes']);
    expect(tabs[1].indicator).toBe('live');
    expect(tabs[2].badge).toBe(3);
    expect(buildTaskPaneTabs(['changes'], { running: false, commits: 0 })[0].badge).toBeNull();
  });
});
