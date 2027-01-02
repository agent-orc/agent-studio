import { describe, expect, it } from 'vitest';
import { buildPromptTabs, nextPromptPaneTabForJobSwitch } from './prompt-pane.component';

describe('PromptPane tab state', () => {
  it('keeps the first mounted tab', () => {
    expect(nextPromptPaneTabForJobSwitch('overview', null, 'wp::task-a', 'overview')).toBe('overview');
  });

  it('keeps the operator selection while the same job updates in place', () => {
    expect(nextPromptPaneTabForJobSwitch('description', 'wp::task-a', 'wp::task-a', 'overview')).toBe('description');
  });

  it("resets to the pane's first tab when the underlying task changes", () => {
    expect(nextPromptPaneTabForJobSwitch('description', 'wp::task-a', 'wp::task-b', 'overview')).toBe('overview');
    expect(nextPromptPaneTabForJobSwitch('code-review', 'wp::task-a', 'wp::task-b', 'evidence')).toBe('evidence');
  });

  it('does not invent per-task tab memory when navigating back to an older task', () => {
    expect(nextPromptPaneTabForJobSwitch('timeline', 'wp::task-b', 'wp::task-a', 'pipeline')).toBe('pipeline');
  });
});

describe('PromptPane tab definitions (AGT-5021)', () => {
  it('lists only the tabs of its pane, in pane order', () => {
    expect(buildPromptTabs(['overview', 'prompt', 'description'], 1).map(tab => tab.id))
      .toEqual(['overview', 'prompt', 'description']);
    expect(buildPromptTabs(['pipeline', 'timeline'], 1).map(tab => tab.testid))
      .toEqual(['prompt-tab-pipeline', 'prompt-tab-timeline']);
    expect(buildPromptTabs(['concept'], 1).map(tab => tab.label)).toEqual(['Concept']);
  });

  it('shows the document count on Docs', () => {
    const tabs = buildPromptTabs(['description'], 3);
    expect(tabs.find(t => t.id === 'description')?.badge).toBe(3);
    expect(tabs.find(t => t.id === 'description')?.label).toBe('Docs');
  });

  it('does not show a Docs badge for a single document', () => {
    expect(buildPromptTabs(['overview', 'description'], 1).find(t => t.id === 'description')?.badge).toBeNull();
  });
});
