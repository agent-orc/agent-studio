import { describe, expect, it } from 'vitest';
import { NO_REASON, groupQueueWaits, type QueueWaitItem } from './queue-wait-reasons';

function item(key: string, code: string | null, reason = 'server text', extra: Partial<QueueWaitItem> = {}, runner = 'host-a'): QueueWaitItem {
  return {
    taskKey: key, taskId: key, projectName: 'Demo', title: key, enteredLaneAt: '2026-12-29T09:00:00Z',
    lastRejection: code === null ? null : {
      code, reason, runnerId: runner, runnerName: runner, rejectedAtUtc: '2026-12-29T09:01:00Z',
    },
    ...extra,
  };
}

const one = (entry: QueueWaitItem) => groupQueueWaits([entry])[0];

describe('groupQueueWaits', () => {
  it.each([
    'codex-sign-in-busy', 'claude-parallel-cap', 'quota-admission', 'quota-evidence-missing', 'project-concurrency-full',
    'parallel-conflict', 'completion-pending', 'earlier-run-still-leased',
    'lease-acquire-refused', 'dispatch-plan-refresh', 'build-profile-gate',
  ])('%s ends by itself and has its own text and no place', code => {
    expect(one(item('A-1', code))).toMatchObject({ id: code, needsPerson: false, place: null, cause: expect.any(String) });
  });

  it.each([
    'codex-sign-in-required', 'host-model-unavailable', 'host-capability-missing', 'capability-mismatch',
    'provider-auth-latched', 'model-unsupported', 'runner-version-outdated', 'host-disk-pressure', 'project-preflight-failed',
  ])('%s needs a person at the host', code => {
    expect(one(item('A-1', code))).toMatchObject({
      id: code, needsPerson: true, cause: expect.any(String),
      place: { label: 'Open host host-a', route: '/workspace/settings/environment?host=host-a' },
    });
  });

  it.each([
    'coding_preparation_held', 'repository-url-missing', 'remote-execution-required', 'dispatch-preparation-failed',
    'dispatch-transition-failed', 'skill-context-overflow', 'skill-pin-missing', 'skill-conflict', 'skill-dependency-missing',
  ])('%s needs a person at the card', code => {
    const few = one(item('A-1', code));
    expect(few).toMatchObject({ id: code, needsPerson: true, cause: expect.any(String), place: null });
    expect(few.tasks).toEqual([{ label: 'A-1', route: '/tasks/A-1' }]);
    const many = groupQueueWaits(['A-1', 'A-2', 'A-3', 'A-4'].map(key => item(key, code)))[0];
    expect(many.tasks).toEqual([]);
    expect(many.place).toEqual({ label: 'Open A-1', route: '/tasks/A-1' });
  });

  it.each(['host-capability-missing', 'coding_preparation_held', 'linked-integration-conflict', 'runner-claim-hold'])(
    'warns when %s has unfamiliar wording', code => {
      expect(one(item('A-1', code, 'A new situation.')).needsPerson).toBe(true);
    });

  it('recognises automatic waits and review requests that share a code', () => {
    const verifying = 'Host h is verifying model-acceptance:claude:claude-opus-5; retry after its startup probe.';
    expect(one(item('A-1', 'host-capability-missing', verifying)))
      .toMatchObject({ needsPerson: false, cause: 'a host is still checking the model claude-opus-5' });
    expect(one(item('A-1', 'coding_preparation_held', 'Repository preparation on h can retry after 2026-12-29T12:00:00Z.')).needsPerson)
      .toBe(false);
    expect(one(item('A-1', 'linked-integration-conflict', 'The linked integration conflict was published at abc123 by gate g-1. Review this card.')))
      .toMatchObject({ needsPerson: true, cause: 'the work is already merged' });
    expect(one(item('A-1', 'linked-integration-conflict', 'The linked integration conflict is owned by card A-2.')).needsPerson)
      .toBe(false);
    expect(one(item('A-1', null, '', { blockReasonCode: 'runner-claim-hold',
      blockReason: 'h host-load-gate since 2026-12-29T09:00:00Z: busy' })).needsPerson).toBe(false);
    expect(one(item('A-1', null, '', { blockReasonCode: 'runner-claim-hold',
      blockReason: 'h host-disk-pressure since 2026-12-29T09:00:00Z: disk admission paused' })).id).toBe('host-disk-pressure');
  });

  it('reads the block of the watchdog before the last refusal', () => {
    expect(one(item('A-1', 'capability-mismatch', 'x', { blockReasonCode: 'provider-auth-latched', blockReason: 'latched' })).id)
      .toBe('provider-auth-latched');
  });

  it('warns when one of the hosts reports an unfamiliar hold alongside a temporary one', () => {
    const reason = 'h host-load-gate since 2026-12-29T09:00:00Z: busy, b new-code since 2026-12-29T09:00:00Z: paused';
    expect(one(item('A-1', null, '', { blockReasonCode: 'runner-claim-hold', blockReason: reason })).needsPerson).toBe(true);
  });

  it('names several models and links the host list when several hosts refused', () => {
    const refusal = (key: string, model: string, host: string) => item(key, 'host-model-unavailable',
      `Host model unavailable on ${host}: model-acceptance:codex:${model}. Repair the host login or model access.`, {}, host);
    expect(one(refusal('A-1', 'm-1', 'h1')).cause).toBe('no host offers the model m-1');
    const [group] = groupQueueWaits([refusal('A-1', 'm-1', 'h1'), refusal('A-2', 'm-2', 'h2'), refusal('A-3', 'm-1', 'h1')]);
    expect(group.cause).toBe('no host offers the models m-1 and m-2');
    expect(group.place).toEqual({ label: 'Open Remote hosts', route: '/workspace/settings/environment' });
  });

  it('groups unknown reasons only when both the code and text agree', () => {
    const groups = groupQueueWaits([
      item('A-1', 'new', 'First.', {}, 'unknown-runner'), item('A-2', 'new', 'Second.', {}, 'unknown-runner'),
      item('A-3', 'new', 'First.', {}, 'unknown-runner'), item('A-4', 'other', 'First.', {}, 'unknown-runner'),
    ]);
    expect(groups).toHaveLength(3);
    expect(groups[0]).toMatchObject({ count: 2, cause: null, next: 'First.', place: null });
    expect(new Set(groups.map(group => group.id)).size).toBe(3);
  });

  it('orders by size, then puts the group that needs a person first', () => {
    const ids = groupQueueWaits([
      item('A-1', 'codex-sign-in-busy'), item('A-2', 'codex-sign-in-required'), item('A-3', null), item('A-4', null),
    ]).map(group => group.id);
    expect(ids).toEqual([NO_REASON, 'codex-sign-in-required', 'codex-sign-in-busy']);
  });
});
