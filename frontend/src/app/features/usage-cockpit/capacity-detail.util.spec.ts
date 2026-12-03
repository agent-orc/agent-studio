import { describe, expect, it } from 'vitest';

import { buildCapacityDetailView, buildReviewParallelismView } from './capacity-detail.util';
import type { CapacityQueuedCard, ReviewParallelismSnapshot } from './models/operator-capacity.model';

const NOW = Date.parse('2026-09-25T14:58:00Z');
const NOTE = 'Not offered by the installed claude-code 2.1.300.';

function card(cardKey: string, outcome: string, overrides: Partial<CapacityQueuedCard> = {}): CapacityQueuedCard {
  return {
    project: 'sample', cardKey, title: `Card ${cardKey}`,
    configuredCli: 'claude', configuredModel: 'claude-opus-5', configuredThinkingLevel: 'high',
    outcome, targetCli: outcome === 'fallback' ? 'codex' : 'claude',
    targetModel: outcome === 'fallback' ? 'gpt-6-sol' : 'claude-opus-5', targetThinkingLevel: 'high',
    reason: 'Weekly window at 97%', nextResetAt: '2026-09-25T18:30:00Z', ...overrides,
  };
}

describe('buildCapacityDetailView', () => {
  const offered = () => null;

  it('lists waits first, then fallbacks, with the target only where the route changes', () => {
    const view = buildCapacityDetailView({ queuedCards: [
      card('SAMPLE-2', 'fallback'), card('SAMPLE-1', 'fallback'), card('SAMPLE-3', 'wait'),
    ] }, 'Europe/Berlin', NOW, offered);

    expect(view.cards.map(c => [c.cardKey, c.outcomeLabel, c.tone, c.target])).toEqual([
      ['SAMPLE-3', 'Would wait', 'warning', null],
      ['SAMPLE-1', 'Would fall back', 'info', 'codex / gpt-6-sol / high'],
      ['SAMPLE-2', 'Would fall back', 'info', 'codex / gpt-6-sol / high'],
    ]);
    expect(view.cards[1].configured).toBe('claude / claude-opus-5 / high');
    expect(view.cards[1].resetLabel).toBe('Returns to configured route');
    expect(view.cards[0].resetLabel).toBe('Retries');
    expect(view.cards[0].reset?.utc).toBe('Fri 25 Sept, 18:30 UTC');
    expect(view.cards[0].countdown).toBe('in 3 h 32 min');
    // R3: the summary counts equal the visible rows.
    expect(view.summary).toBe('1 would wait, 2 would fall back');
  });

  it('flags a configured model the installed CLI does not offer', () => {
    const view = buildCapacityDetailView({ queuedCards: [card('SAMPLE-4', 'fallback', { configuredModel: 'claude-opus-4-8' })] },
      'UTC', NOW, (cli, model) => (cli === 'claude' && model === 'claude-opus-4-8' ? NOTE : null));
    expect(view.cards[0].notOffered).toBe(NOTE);
  });

  it('says so when no Ready card would change route, and reads missing values as Unknown', () => {
    expect(buildCapacityDetailView({}, 'UTC', NOW, offered).summary)
      .toBe('Every Ready card would run its configured model at the current quota.');
    const view = buildCapacityDetailView({ queuedCards: [card('SAMPLE-5', 'throttle', {
      configuredThinkingLevel: null, nextResetAt: null,
    })] }, 'UTC', NOW, offered);
    expect(view.cards[0]).toMatchObject({
      outcomeLabel: 'Would be held', configured: 'claude / claude-opus-5 / Unknown', reset: null, countdown: null,
    });
  });
});

describe('buildReviewParallelismView', () => {
  const snapshot = (overrides: Partial<ReviewParallelismSnapshot> = {}): ReviewParallelismSnapshot => ({
    evaluatedAt: '2026-11-29T06:00:00Z', queueDepth: 34, queueStagnant: false, baselineParallelism: 2,
    raiseQueueDepthThreshold: 5, defaultRaiseQueueDepthThreshold: 5, raiseOnStagnation: true, gateReserveCores: 4,
    hosts: [
      { runnerId: 'runner_b', hostId: 'kori-review-2', machineKey: 'kernel:k', action: 'raise',
        recommendedParallelism: 3, reason: 'queue depth 34 at or above the raise threshold (5)',
        gateColocated: true, planeCpuCores: 24, loadPerCore: 0.74 },
      { runnerId: 'runner_a', hostId: 'agent-runner-01', machineKey: 'host:a', action: 'hold',
        recommendedParallelism: 2, reason: 'host saturated', gateColocated: false, planeCpuCores: null, loadPerCore: null },
    ],
    ...overrides,
  });

  it('shows the live threshold beside its default and one row per review executor', () => {
    const view = buildReviewParallelismView(snapshot())!;

    expect(view.settings).toBe('Raise threshold 5 (default 5) · baseline 2 · queue 34');
    expect(view.thresholdWarning).toBeNull();
    expect(view.hosts.map(h => [h.hostId, h.recommended, h.actionLabel, h.tone, h.facts])).toEqual([
      ['agent-runner-01', 2, 'Hold', 'neutral', 'no fresh host budget'],
      ['kori-review-2', 3, 'Raise', 'success', 'load/core 0.74 · plane 24 cores · gate reserve 4 cores'],
    ]);
  });

  it('warns when the live threshold is above the default', () => {
    const view = buildReviewParallelismView(snapshot({ raiseQueueDepthThreshold: 1000, queueStagnant: true }))!;

    expect(view.settings).toBe('Raise threshold 1000 (default 5) · baseline 2 · queue 34, stagnant');
    expect(view.thresholdWarning).toBe('Review hosts raise only once 1000 reviews wait; the queue holds 34.');
  });

  it('is absent for an older backend or a project-scoped reader', () => {
    expect(buildReviewParallelismView(undefined)).toBeNull();
    expect(buildReviewParallelismView(null)).toBeNull();
  });
});
