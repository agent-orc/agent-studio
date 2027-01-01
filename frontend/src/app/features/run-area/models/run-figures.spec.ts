import { describe, expect, it } from 'vitest';
import type { GroupedJobs, TaskInfo } from '../../../models/task.model';
import type { RunDeployRecord, RunExecutionSnapshot, RunMatrix } from './run-sources';
import {
  completedOnDay, completedSince, deployNumber, environmentRows, formatSeconds, hostSlots, infrastructureEscalations,
  infrastructureKind, liveDeploy, median, readyOldestFirst,
  recentlyCompleted, stepDurations, studioInstallation,
} from './run-figures';

function card(id: string, state: string, enteredLaneAt: string, blockerType?: string): TaskInfo {
  return {
    id, key: id, taskKey: `P::${id}`, title: id, state, projectName: 'P', enteredLaneAt, lastActivity: enteredLaneAt,
    model: null, cliType: null,
    ...(blockerType ? { parkedBlocker: { blockerType, reason: `${blockerType} reason`, parkedAt: enteredLaneAt } } : {}),
  } as TaskInfo;
}

function grouped(parts: Partial<GroupedJobs>): GroupedJobs {
  return {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [], ...parts,
  };
}

describe('Run page figures (AGT-5023)', () => {
  it('counts completed cards per UTC day and after a production start, newest first', () => {
    const board = grouped({ completed: [
      card('A-1', '6-completed', '2026-12-13T23:59:00Z'), card('A-2', '6-completed', '2026-12-14T00:01:00Z'),
      card('A-3', '6-completed', '2026-12-14T09:00:00Z'),
    ] });
    expect(completedOnDay(board, Date.parse('2026-12-14T12:00:00Z'))).toBe(2);
    expect(completedSince(board.completed, '2026-12-14T08:00:00Z')).toBe(1);
    expect(completedSince(board.completed, null)).toBeNull();
    expect(recentlyCompleted(board).map(task => task.id)).toEqual(['A-3', 'A-2', 'A-1']);
  });

  it('orders Ready oldest first', () => {
    const board = grouped({ ready: [card('R-2', '2-ready', '2026-12-14T02:00:00Z'), card('R-1', '2-ready', '2026-12-14T01:00:00Z')] });
    expect(readyOldestFirst(board).map(task => task.id)).toEqual(['R-1', 'R-2']);
  });

  it('keeps only escalations with an infrastructure category, longest parked first', () => {
    const board = grouped({ escalated: [
      card('E-1', '5e-escalated', '2026-12-14T03:00:00Z', 'gate-infrastructure'),
      card('E-2', '5e-escalated', '2026-12-14T01:00:00Z', 'operator-decision'),
      card('E-3', '5e-escalated', '2026-12-13T01:00:00Z', 'Runner-Environment-Broken'),
      card('E-4', '5e-escalated', '2026-12-12T01:00:00Z'),
    ] });
    expect(infrastructureEscalations(board).map(task => task.id)).toEqual(['E-3', 'E-1']);
  });

  it('uses the specific infrastructure cause on a broadly tagged marker', () => {
    const task = card('E-1', '5e-escalated', '2026-12-14T03:00:00Z', 'environmental');
    const specific = { ...task, parkedBlocker: { ...task.parkedBlocker!, causeDetail: 'auto-review-stranded' } };
    expect(infrastructureKind(specific)).toBe('Review infrastructure');
    expect(infrastructureKind(task)).toBe('Host environment');
  });

  it('identifies the live attempt without assigning a sequence to opaque record IDs', () => {
    const commit = 'a'.repeat(40);
    const sinceUtc = '2026-12-14T10:52:30Z';
    const record = {
      id: 'deploy-82', toCommit: commit, startedAtUtc: '2026-12-14T10:33:00Z', endedAtUtc: sinceUtc,
      outcome: 'succeeded', outageSeconds: 54, version: null, steps: [], cardsShipped: [], note: null,
    } satisfies RunDeployRecord;
    const live = liveDeploy({ version: '0.9.6', commit, sinceUtc, components: [] }, [
      { ...record, id: 'later', startedAtUtc: '2026-12-14T11:00:00Z' },
      { ...record, id: 'rollback', outcome: 'rolled-back' },
      record,
    ]);
    expect(live).toBe(record);
    expect(deployNumber(live)).toBe('82');
    expect(deployNumber({ ...record, id: 'release-uuid' })).toBeNull();
  });

  it('measures each deploy step from its own times and leaves an unmeasured step without a duration', () => {
    const record = {
      id: 'd-1', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T10:53:00Z', version: '82',
      toCommit: 'a'.repeat(40), outcome: 'succeeded', outageSeconds: 47, cardsShipped: ['A-1'], note: null,
      steps: [
        { name: 'Build', startedAtUtc: '2026-12-13T10:33:00Z', endedAtUtc: '2026-12-13T10:39:00Z', outcome: 'succeeded' },
        { name: 'Switch', startedAtUtc: '2026-12-13T10:51:43Z', endedAtUtc: '2026-12-13T10:52:30Z', outcome: 'succeeded' },
        { name: 'Review hosts', startedAtUtc: '2026-12-13T10:53:00Z', endedAtUtc: null, outcome: null },
      ],
    } satisfies RunDeployRecord;
    const steps = stepDurations(record);
    expect(steps.map(step => step.seconds)).toEqual([360, 47, null]);
    expect(steps.map(step => step.share)).toEqual([100, 13, 0]);
    expect(formatSeconds(47)).toBe('47 s');
    expect(formatSeconds(360)).toBe('6 min');
    expect(formatSeconds(150)).toBe('2.5 min');
    expect(formatSeconds(840)).toBe('14 min');
    expect(formatSeconds(3840)).toBe('1 h 4 min');
  });

  it('takes the median of measured values only', () => {
    expect(median([60, null, 47, 62, undefined])).toBe(60);
    expect(median([47, 61])).toBe(54);
    expect(median([null])).toBeNull();
  });

  it('lists every matrix environment and finds the installation', () => {
    const release = (version: string) => ({ id: version, projectId: 'web', version, commitSha: 'b'.repeat(40), artifactDigests: {},
      processVersion: 1, variablesVersion: 1, cardKeys: [], createdAtUtc: '2026-12-01T00:00:00Z', channel: null });
    const matrix = {
      environmentKinds: ['staging', 'production'],
      projects: [
        { projectId: 'web', error: null, tenantStatuses: [], statuses: [
          { environment: { id: 'prod', projectId: 'web', name: 'Production', order: 2, kind: 'production' }, currentRelease: release('1.2'),
            currentDeployment: null, newerRelease: release('1.3'), cardsSinceLastDeploy: ['W-1', 'W-2'], health: 'healthy' },
          { environment: { id: 'stage', projectId: 'web', name: 'Stage', order: 1, kind: 'staging' }, currentRelease: null,
            currentDeployment: null, newerRelease: null, cardsSinceLastDeploy: [], health: 'unknown' },
        ] },
        { projectId: 'studio', error: null, statuses: [], tenantStatuses: [], installation: { version: '0.9.5', commit: 'c'.repeat(40),
          sinceUtc: '2026-12-13T10:52:00Z', timeBasis: null, components: [], branch: null, tip: null,
          verification: { state: 'green', source: 'gate', atUtc: null }, waiting: [], detail: null, history: [] } },
      ],
    } as unknown as RunMatrix;
    const rows = environmentRows(matrix);
    expect(rows.map(row => [row.environment, row.version, row.newerVersion, row.cardsWaiting])).toEqual([
      ['Stage', null, null, 0], ['Production', '1.2', '1.3', 2],
    ]);
    expect(studioInstallation(matrix)?.project).toBe('studio');
    expect(studioInstallation(null)).toBeNull();
  });

  it('groups executor slots by host with the cards they hold, from the newest execution frame', () => {
    const at = (hostId: string, containerName: string | null = null) => ({ hostId, kind: 'vm', containerName });
    const snapshot = {
      sampledAt: '2026-12-14T10:00:00Z',
      frames: [
        { at: '2026-12-14T09:59:00Z', hostCpu: [], roleSlots: [] },
        { at: '2026-12-14T10:00:00Z',
          hostCpu: [{ location: at('runner-01'), wholeHostPercent: 38, logicalCores: 8 }, { location: at('gate'), wholeHostPercent: 5, logicalCores: 4 }],
          roleSlots: [
            { location: at('runner-01', 'review-1'), executorId: 'r1', name: 'review-1', role: 'review', advertised: { slots: 3 }, occupied: { slots: 1 } },
            { location: at('runner-01'), executorId: 'c1', name: 'coding', role: 'coding', advertised: { slots: 9 }, occupied: { slots: 2 } },
          ] },
      ],
      currentWorkloads: { bindings: [
        { lease: { kind: 'coding', cardKey: 'P::A-1', cardReference: 'A-1', executorId: 'c1' } },
        { lease: { kind: 'coding', cardKey: 'P::A-2', executorId: 'c1' } },
      ] },
    } satisfies RunExecutionSnapshot;
    const hosts = hostSlots(snapshot);
    expect(hosts.map(host => [host.hostId, host.occupied, host.advertised, host.cpuPercent])).toEqual([
      ['gate', 0, 0, 5], ['runner-01', 3, 12, 38],
    ]);
    expect(hosts[1].executors.map(executor => [executor.name, executor.cards])).toEqual([
      ['coding', ['A-1', 'P::A-2']], ['review-1', []],
    ]);
    expect(hostSlots(null)).toEqual([]);
  });
});
