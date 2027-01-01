import { describe, expect, it } from 'vitest';
import { buildInspectorTab } from './protocol-pane-view-model';

describe('buildInspectorTab', () => {
  it('names the Runs pane Activity and the Result pane Result', () => {
    expect(buildInspectorTab('activity', { summaryStatus: 'none', isRunning: false }).label).toBe('Activity');
    expect(buildInspectorTab('protocol', { summaryStatus: 'none', isRunning: false })).toMatchObject({
      label: 'Result', testid: 'inspector-tab-protocol',
    });
  });

  it('marks a live run on Activity and a summary in progress on Result', () => {
    expect(buildInspectorTab('activity', { summaryStatus: 'none', isRunning: true }).indicator).toBe('live');
    expect(buildInspectorTab('protocol', { summaryStatus: 'generating', isRunning: false }).indicator).toBe('spinner');
    expect(buildInspectorTab('protocol', { summaryStatus: 'ready', isRunning: true }).indicator).toBeUndefined();
  });
});
