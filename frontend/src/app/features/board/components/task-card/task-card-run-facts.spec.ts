import '@angular/compiler';
import { describe, expect, it } from 'vitest';
import { TaskState, type TaskExecutionLocation, type TaskInfo } from '../../../../models/task.model';
import { relativeActivityLabel, remoteRunLocation } from './task-card-run-facts';

const ACQUIRED_AT = '2026-12-27T11:00:00Z';

function job(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return {
    id: 'task-1',
    state: TaskState.Progress,
    runner: { runnerId: 'runner-1', runnerName: 'Runner one', hostname: 'host-a', isRemote: true, acquiredAt: ACQUIRED_AT },
    ...overrides,
  } as TaskInfo;
}

describe('remoteRunLocation', () => {
  it('prefers the execution location of the card', () => {
    const executionLocation = { state: 'remote-running', runnerId: 'own' } as TaskExecutionLocation;
    expect(remoteRunLocation(job({ executionLocation }))).toBe(executionLocation);
  });

  it('builds the location from the runner of a remote run in progress', () => {
    expect(remoteRunLocation(job())).toEqual({
      state: 'remote-running',
      executionKind: 'remote',
      runnerId: 'Runner one',
      hostDisplayName: 'host-a',
      startedAt: ACQUIRED_AT,
      lastHeartbeat: ACQUIRED_AT,
      lastActivityAt: ACQUIRED_AT,
      connectionState: 'connected',
      leaseState: 'active',
      trustReason: 'The task server holds the fenced run lease.',
    });
  });

  it('returns null outside progress, for a local runner and without a runner', () => {
    expect(remoteRunLocation(job({ state: TaskState.Ready }))).toBeNull();
    expect(remoteRunLocation(job({ runner: { ...job().runner!, isRemote: false } }))).toBeNull();
    expect(remoteRunLocation(job({ runner: null }))).toBeNull();
  });
});

describe('relativeActivityLabel', () => {
  const now = Date.parse('2026-12-27T12:00:00Z');

  it.each([
    [null, 'never'],
    ['2026-12-27T11:59:30Z', 'just now'],
    ['2026-12-27T11:15:00Z', '45m ago'],
    ['2026-12-27T07:00:00Z', '5h ago'],
    ['2026-12-24T12:00:00Z', '3d ago'],
  ])('labels %s as %s', (lastActivity, label) => {
    expect(relativeActivityLabel(lastActivity, now)).toBe(label);
  });
});
