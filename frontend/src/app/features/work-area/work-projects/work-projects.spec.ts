import { describe, expect, it } from 'vitest';
import type { GroupedJobs, TaskInfo } from '../../../models/task.model';
import { projectWorkTable, sum } from '../../../models/work-lanes';
import { filterProjectTable } from './work-projects';

function card(projectName: string, state: string, id: string): TaskInfo {
  return { id, taskKey: `${projectName}::${id}`, title: id, state, projectName, enteredLaneAt: '2026-12-14T10:00:00Z',
    lastActivity: '2026-12-14T10:00:00Z' } as TaskInfo;
}

const EMPTY: GroupedJobs = {
  backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
  autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
};

describe('Projects list filter (AGT-5020, R3)', () => {
  const grouped: GroupedJobs = {
    ...EMPTY,
    backlog: [card('Alpha', '0-backlog', 'a1')],
    ready: [card('Alpha', '2-ready', 'a2'), card('Beta', '2-ready', 'b1')],
    progress: [card('Beta', '3-progress', 'b2')],
    humanReview: [card('Gamma', '5-human-review', 'g1'), card('Beta', '5-human-review', 'b3')],
  };
  const table = projectWorkTable(grouped, ['Alpha', 'Beta', 'Gamma'], Date.parse('2026-12-14T12:00:00Z'));

  it('recomputes the total row from the rows the filter keeps', () => {
    const filtered = filterProjectTable(table, row => row.project !== 'Beta');

    expect(filtered.rows.map(row => row.project)).toEqual(['Alpha', 'Gamma']);
    expect(filtered.totals.open).toBe(3);
    expect(filtered.totals.open).toBe(sum(filtered.rows.map(row => row.summary.total)));
    expect(filtered.totals.groups.map(group => [group.id, group.total])).toEqual([['plan', 2], ['run', 0], ['decide', 1]]);
    for (const lane of filtered.totals.lanes) {
      expect(lane.count).toBe(sum(filtered.rows.map(row => row.summary.lanes.find(entry => entry.state === lane.state)?.count ?? 0)));
    }
  });

  it('keeps the full table when every row passes', () => {
    const all = filterProjectTable(table, () => true);

    expect(all.totals.open).toBe(table.totals.open);
    expect(all.totals.groups).toEqual(table.totals.groups);
  });
});
