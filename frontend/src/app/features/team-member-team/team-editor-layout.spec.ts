import { teamGraph, teamOutline } from './team-editor-layout';
import type { TeamRelation } from './team-editor.model';

describe('team editor layout', () => {
  it('indents reports beneath their manager and retains both members of a cyclic draft', () => {
    const reports: TeamRelation = { kind: 'reports-to', from: 'cost', to: 'lead' };
    const outline = teamOutline(['cost', 'lead', 'review'], [reports]);
    expect(outline).toEqual([{ id: 'lead', depth: 0 }, { id: 'cost', depth: 1 }, { id: 'review', depth: 0 }]);
    const cycle = teamOutline(['cost', 'lead'], [reports, { ...reports, from: 'lead', to: 'cost' }]);
    expect(cycle.map(row => row.id)).toEqual(['cost', 'lead']);
    expect(teamGraph(cycle, 640, [reports]).edges).toHaveLength(1);
  });

  it('shows a separate workspace endpoint even when the instance is in both teams', () => {
    const outline = teamOutline(['lead'], []);
    const graph = teamGraph(outline, 640, [{ kind: 'escalates-to', from: 'lead', to: 'lead', targetTeam: 'workspace' }]);
    expect(graph.nodes.map(node => [node.id, node.external])).toEqual([['lead', false], ['lead', true]]);
    expect(graph.edges).toHaveLength(1);
  });
});
