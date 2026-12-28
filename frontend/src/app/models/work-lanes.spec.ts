import { describe, expect, it } from 'vitest';
import type { GroupedJobs, TaskInfo } from './task.model';
import {
  completedPerDay, laneAge, oldestInLane, projectWorkTable, sum, sumSentence, summarizeOpenWork, withUnloadedCards,
} from './work-lanes';

const NOW = Date.parse('2026-12-14T12:00:00Z');
let serial = 0;

function card(projectName: string, state: string, enteredLaneAt = '2026-12-14T10:00:00Z'): TaskInfo {
  serial += 1;
  return { id: `c${serial}`, taskKey: `${projectName}::c${serial}`, key: `K-${serial}`, title: `Card ${serial}`, state, projectName,
    enteredLaneAt, lastActivity: enteredLaneAt } as TaskInfo;
}

function grouped(cards: TaskInfo[]): GroupedJobs {
  const of = (state: string) => cards.filter(task => task.state === state);
  return {
    backlog: of('0-backlog'), preparation: of('1-preparation'), orchestratorPrep: [], ready: of('2-ready'),
    progress: of('3-progress'), failedPickup: [], codeNotComplete: of('3b-code-not-complete'), autoReview: of('4-auto-review'),
    humanReview: of('5-human-review'), escalated: of('5e-escalated'), review: [], completed: of('6-completed'), archive: of('7-archive'),
  };
}

/** Two projects across every open lane, plus finished cards that must stay out of open totals. */
const BOARD = grouped([
  card('Alpha', '0-backlog'), card('Alpha', '0-backlog'), card('Alpha', '1-preparation'), card('Alpha', '2-ready'),
  card('Alpha', '3-progress'), card('Alpha', '4-auto-review'), card('Alpha', '5e-escalated'), card('Alpha', '5-human-review'),
  card('Beta', '2-ready'), card('Beta', '2-ready'), card('Beta', '3b-code-not-complete'), card('Beta', '5-human-review'),
  card('Beta', '5-human-review'), card('Beta', '5e-escalated'),
  card('Alpha', '6-completed', '2026-12-13T09:00:00Z'), card('Beta', '6-completed', '2026-12-14T08:00:00Z'),
  card('Beta', '6-completed', '2026-11-01T08:00:00Z'), card('Alpha', '7-archive'),
]);

describe('summarizeOpenWork (R3)', () => {
  it('counts the open lanes in Plan, Run and Decide and leaves finished cards out', () => {
    const summary = summarizeOpenWork(BOARD);

    expect(summary.groups.map(group => [group.label, group.total])).toEqual([['Plan', 6], ['Run', 3], ['Decide', 5]]);
    expect(summary.total).toBe(14);
  });

  it('makes every group total the sum of its lanes and the open total the sum of the groups', () => {
    const summary = summarizeOpenWork(BOARD);

    for (const group of summary.groups) {
      expect(group.total).toBe(sum(group.lanes.map(lane => lane.count)));
    }
    expect(summary.total).toBe(sum(summary.groups.map(group => group.total)));
    expect(summary.total).toBe(sum(summary.lanes.map(lane => lane.count)));
  });

  it('shows the Run park lane only while it holds cards', () => {
    expect(summarizeOpenWork(BOARD).lanes.map(lane => lane.state)).toContain('3b-code-not-complete');
    expect(summarizeOpenWork(BOARD, 'Alpha').lanes.map(lane => lane.state)).not.toContain('3b-code-not-complete');
  });
});

describe('projectWorkTable (R3)', () => {
  const table = projectWorkTable(BOARD, ['Alpha', 'Beta', 'Gamma'], NOW);

  it('lists registry projects without cards with zero counts', () => {
    expect(table.rows.map(row => [row.project, row.summary.total])).toEqual([['Alpha', 8], ['Beta', 6], ['Gamma', 0]]);
  });

  it('adds a project only the board knows, so the open column still sums to the board total', () => {
    const partial = projectWorkTable(BOARD, ['Alpha'], NOW);

    expect(partial.rows.map(row => row.project)).toEqual(['Alpha', 'Beta']);
    expect(partial.totals.open).toBe(summarizeOpenWork(BOARD).total);
  });

  it('counts completed cards within the window the caller names', () => {
    const board = grouped([card('Alpha', '6-completed', '2026-12-08T12:00:00Z'), card('Alpha', '6-completed', '2026-12-07T11:00:00Z')]);

    expect(projectWorkTable(board, ['Alpha'], NOW).totals.completedRecent).toBe(0);
    expect(projectWorkTable(board, ['Alpha'], NOW, 7).totals.completedRecent).toBe(1);
  });

  it('counts the cards the board feed holds back, each card once and where the feed shows it', () => {
    const at = '2026-12-14T10:00:00Z';
    const shown = card('Alpha', '6-completed');
    const reopened = card('Beta', '3-progress');
    const board = withUnloadedCards(grouped([shown, reopened]), { completed: [
      { projectName: 'Alpha', key: shown.key!, enteredLaneAt: at },
      { projectName: 'Alpha', key: 'K-held-back', enteredLaneAt: at },
      { projectName: 'Beta', key: reopened.key!, enteredLaneAt: at },
    ] });

    const counts = projectWorkTable(board, ['Alpha', 'Beta'], NOW).rows.map(row => [row.project, row.completedRecent, row.summary.total]);
    expect(counts).toEqual([['Alpha', 2, 0], ['Beta', 0, 1]]);
  });

  it('makes every total-row cell the column sum of its rows', () => {
    expect(table.totals.open).toBe(sum(table.rows.map(row => row.summary.total)));
    expect(table.totals.open).toBe(summarizeOpenWork(BOARD).total);
    expect(table.totals.completedRecent).toBe(sum(table.rows.map(row => row.completedRecent)));
    for (const group of table.totals.groups) {
      expect(group.total).toBe(sum(table.rows.map(row => row.summary.groups.find(entry => entry.id === group.id)!.total)));
    }
    for (const lane of table.totals.lanes) {
      expect(lane.count).toBe(sum(table.rows.map(row => row.summary.lanes.find(entry => entry.state === lane.state)?.count ?? 0)));
    }
    expect(sum(table.totals.lanes.map(lane => lane.count))).toBe(table.totals.open);
    expect(sum(table.totals.groups.map(group => group.total))).toBe(table.totals.open);
  });

  it('counts Completed cards of the last five days only', () => {
    expect(table.rows.map(row => row.completedRecent)).toEqual([1, 1, 0]);
  });
});

describe('completedPerDay (R3)', () => {
  it('buckets cards now in Completed by UTC day, oldest first, and leaves older cards out', () => {
    const days = completedPerDay(BOARD, NOW);

    expect(days).toHaveLength(7);
    expect(days[0].date).toBe('2026-12-08');
    expect(days.at(-1)).toEqual({ date: '2026-12-14', count: 1 });
    expect(days.find(day => day.date === '2026-12-13')?.count).toBe(1);
    expect(sum(days.map(day => day.count))).toBe(2);
  });
});

describe('sumSentence (R3)', () => {
  it('computes the total from the parts it names', () => {
    expect(sumSentence([{ label: 'Plan', value: 6 }, { label: 'Run', value: 3 }, { label: 'Decide', value: 5 }]))
      .toBe('Plan 6 + Run 3 + Decide 5 = 14');
  });
});

describe('lane age', () => {
  it('reads minutes, hours and days since the card entered its lane', () => {
    expect(laneAge({ enteredLaneAt: '2026-12-14T11:18:00Z', lastActivity: '' }, NOW)).toBe('42m');
    expect(laneAge({ enteredLaneAt: '2026-12-14T07:00:00Z', lastActivity: '' }, NOW)).toBe('5h');
    expect(laneAge({ enteredLaneAt: '2026-12-11T12:00:00Z', lastActivity: '' }, NOW)).toBe('3d');
    expect(laneAge({ enteredLaneAt: null, lastActivity: 'not a date' }, NOW)).toBe('');
  });

  it('finds the card that waited longest', () => {
    const older = card('Alpha', '5e-escalated', '2026-12-01T00:00:00Z');
    expect(oldestInLane([card('Alpha', '5e-escalated'), older])).toBe(older);
    expect(oldestInLane([])).toBeNull();
  });
});
