import { describe, expect, it } from 'vitest';
import type { PickupHoldStatus, TaskInfo, TaskLiveQueue } from './task.model';
import { hostCapabilityWait, quotaWaitHeadline, readyWaitReason, runnerWaitHeadline, splitReadyWaits } from './ready-wait-reason';
import { holdHeadline } from '../components/task-live-status/task-live-status.util';

function ready(id: string, overrides: Partial<TaskInfo> = {}): TaskInfo {
  return {
    id, key: id.toUpperCase(), taskKey: `demo::${id}`, title: id, state: '2-ready', order: 1, agent: 'codex',
    createdAt: '2026-11-09T09:00:00Z', watchPath: '/w', projectName: 'demo', folderPath: `/w/2-ready/${id}`,
    lastActivity: '2026-11-09T09:00:00Z', sessionName: null, model: null, cliType: 'codex', useOwnSession: null,
    lastUsage: null, execution: null, commit: null,
    ...overrides,
  };
}

function queued(id: string, queue: TaskLiveQueue): TaskInfo {
  return ready(id, { liveStatus: { attempt: 1, activeStep: null, nextSteps: [], queue } });
}

const hold = (mechanism: string): PickupHoldStatus => ({
  mechanism, reason: 'held', sinceUtc: '2026-11-09T09:00:00Z', unsatisfiable: false, resolutions: [],
});

describe('readyWaitReason (AGT-3579)', () => {
  it('ranks a blocked dependency, then a hold, then the runner reason', () => {
    const runner = { kind: 'runner', position: 1, reasonCode: 'quota-defer', reason: 'quota' };
    const blocked = { blocked: true, cycleDetected: false, items: [] };

    expect(readyWaitReason(queued('a', runner))).toEqual({ kind: 'runner', code: 'quota-defer', label: 'quota defer' });
    expect(readyWaitReason({ ...queued('b', runner), pickupHold: hold('crash-backoff') }))
      .toEqual({ kind: 'hold', code: 'crash-backoff', label: 'crash cooldown' });
    expect(readyWaitReason({ ...queued('c', runner), pickupHold: hold('crash-backoff'), waitsOn: blocked }).code)
      .toBe('dependency-gate');
    expect(readyWaitReason(queued('d', { kind: 'runner', position: 1 })))
      .toEqual({ kind: 'queued', code: 'queued', label: 'queued' });
  });

  it('reads an unknown runner code instead of dropping the card', () => {
    expect(readyWaitReason(queued('a', { kind: 'runner', reasonCode: 'new-gate' })).label).toBe('new gate');
    expect(runnerWaitHeadline('new-gate', 3)).toBe('Not picked · new gate · position 3');
  });
});

describe('splitReadyWaits (AGT-3579, R3)', () => {
  it('puts every card in exactly one bucket, so the split sums to the lane count', () => {
    const cards = [
      queued('a', { kind: 'runner', position: 1, reasonCode: 'manual-mode' }),
      queued('b', { kind: 'runner', position: 2, reasonCode: 'manual-mode' }),
      { ...queued('c', { kind: 'runner', position: 3, reasonCode: 'manual-mode' }), pickupHold: hold('dependency-gate') },
      queued('d', { kind: 'runner', position: 4, reasonCode: 'quota-defer' }),
      queued('e', { kind: 'runner', position: 5 }),
      ready('f', { liveStatus: null }),
    ];

    const buckets = splitReadyWaits(cards);

    expect(buckets.map(bucket => [bucket.kind, bucket.code, bucket.count])).toEqual([
      ['hold', 'dependency-gate', 1],
      ['runner', 'manual-mode', 2],
      ['runner', 'quota-defer', 1],
      ['queued', 'queued', 2],
    ]);
    expect(buckets.reduce((sum, bucket) => sum + bucket.count, 0)).toBe(cards.length);
    expect(buckets[1].keys).toEqual(['A', 'B']);
  });

  it('counts a client-side hold the caller derives', () => {
    const cards = [queued('a', { kind: 'runner', reasonCode: 'manual-mode' })];
    expect(splitReadyWaits(cards, () => hold('claim-load-gate'))[0])
      .toMatchObject({ kind: 'hold', code: 'claim-load-gate', label: 'host load', count: 1 });
  });
});

describe('hostCapabilityWait (AGT-3709)', () => {
  const prefix = 'Runner agent-runner-02 refused this card (host-capability-missing): ';

  it('names the model a host has not accepted', () => {
    const wait = hostCapabilityWait(`${prefix}Host capability missing on agent-runner-02: model-acceptance:claude:claude-opus-4.5. Upgrade or repair the host probe.`);
    expect(wait).toMatchObject({ key: 'model-acceptance:claude:claude-opus-4.5', model: 'claude-opus-4.5', verifying: false });
    expect(wait.status).toBe('Not picked · host lacks the model');
    expect(wait.headline).toBe('Held: the host has not accepted claude-opus-4.5');
  });

  it('says a fresh host is still verifying the model', () => {
    const wait = hostCapabilityWait(`${prefix}Host agent-runner-02 is verifying model-acceptance:codex:gpt-6-sol; retry after its startup probe.`);
    expect(wait.verifying).toBe(true);
    expect(wait.model).toBe('gpt-6-sol');
    expect(wait.status).toBe('Not picked · host verifying model');
    expect(wait.headline).toBe('Held: the host is still verifying gpt-6-sol');
  });

  it('falls back to the capability key, then to a plain sentence', () => {
    expect(hostCapabilityWait('Host capability missing on h1: task-server:connectivity.').headline)
      .toBe('Held: the host lacks task-server:connectivity');
    expect(hostCapabilityWait(null).headline).toBe('Held: the host lacks a required capability');
  });

  it('labels the hold in the Ready lane split', () => {
    expect(readyWaitReason(ready('a', { pickupHold: hold('host-capability-missing') })).label).toBe('host capability');
  });
});

describe('quota-wait hold (AGT-4692)', () => {
  const reason = 'Waiting for Codex quota (Weekly): runner runner-1 skipped this card on quota admission and it keeps its queue position (waiting: no accepted fallback on the claiming host)';

  it('names the provider quota instead of a plain queued position', () => {
    expect(quotaWaitHeadline(reason)).toBe('Waiting for Codex quota (Weekly)');
    expect(holdHeadline('quota-wait', reason)).toBe('Waiting for Codex quota (Weekly)');
    expect(readyWaitReason({ ...ready('a'), pickupHold: { ...hold('quota-wait'), reason } }))
      .toEqual({ kind: 'hold', code: 'quota-wait', label: 'quota wait' });
  });

  it('falls back to a provider-neutral headline', () => {
    expect(quotaWaitHeadline('')).toBe('Waiting for provider quota');
    expect(quotaWaitHeadline('Waiting for provider quota: runner r skipped it')).toBe('Waiting for provider quota');
  });
});

describe('claude-parallel-cap hold (AGT-5225)', () => {
  it('names a capacity wait instead of a runner refusal', () => {
    expect(readyWaitReason({ ...ready('a'), pickupHold: hold('claude-parallel-cap') }))
      .toEqual({ kind: 'hold', code: 'claude-parallel-cap', label: 'claude slots' });
    expect(holdHeadline('claude-parallel-cap')).toBe('Waiting for a free Claude slot');
  });
});

describe('sign-in-wait hold (AGT-5481)', () => {
  it('names the sign-in wait instead of a runner refusal', () => {
    expect(readyWaitReason({ ...ready('a'), pickupHold: hold('sign-in-wait') }))
      .toEqual({ kind: 'hold', code: 'sign-in-wait', label: 'codex sign-in' });
    expect(holdHeadline('sign-in-wait')).toBe('Waiting for a free place on a Codex sign-in');
  });
});

describe('operator-park hold (AGT-4782)', () => {
  it('names the park in the lane split and on the card', () => {
    expect(readyWaitReason({ ...ready('a'), pickupHold: hold('operator-park') }))
      .toEqual({ kind: 'hold', code: 'operator-park', label: 'parked' });
    expect(holdHeadline('operator-park')).toBe('Parked by an operator, out of dispatch');
  });
});

describe('goal-paused hold (AGT-5281)', () => {
  it('names the paused goal in the lane split and on the card', () => {
    expect(readyWaitReason({ ...ready('a'), pickupHold: hold('goal-paused') }))
      .toEqual({ kind: 'hold', code: 'goal-paused', label: 'goal paused' });
    expect(holdHeadline('goal-paused')).toBe('Held while its goal is paused');
  });
});

describe('runner-project-binding hold (AGT-5675)', () => {
  it('names the runner access in the lane split and on the card', () => {
    expect(readyWaitReason({ ...ready('a'), pickupHold: hold('runner-project-binding') }))
      .toEqual({ kind: 'hold', code: 'runner-project-binding', label: 'runner access' });
    expect(holdHeadline('runner-project-binding')).toBe('Not picked · runner not allowed in the project');
  });
});
