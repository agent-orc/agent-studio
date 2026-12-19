import type { GraphNeighbourhood, GraphNode } from './focus-graph.model';
import { graphStateLabel } from './focus-graph.service';

interface Rule {
  title: string;
  relation: string;
  incoming?: boolean;
  type?: GraphNode['type'];
  partition?: 'lane' | 'plan';
}

const owner: Rule = { title: 'Owner', relation: 'owns', incoming: true };
const contributors: Rule = { title: 'Contributors', relation: 'contributes to', incoming: true };
const planned: Rule = { title: 'Planned cards', relation: 'contains', type: 'card', partition: 'plan' };
const lanes: Rule = { title: 'Cards by lane', relation: 'contains', type: 'card', partition: 'lane' };
const rules: Record<string, Rule[]> = {
  document: [
    { title: 'Goals it contributes to', relation: 'serves' }, owner, contributors,
    { title: 'Decisions', relation: 'contains', type: 'decision' }, planned, lanes,
    { title: 'Reports that measure its goals', relation: 'measures its goals', incoming: true },
    { title: 'Related documents', relation: 'superseded by' },
    { title: 'Earlier documents', relation: 'superseded by', incoming: true },
  ],
  decision: [
    { title: 'Document', relation: 'contains', incoming: true, type: 'document' },
    { title: 'Goals used as criteria', relation: 'uses as criterion' },
    { title: 'Cards by lane', relation: 'shapes', partition: 'lane' },
  ],
  card: [
    { title: 'Depends on', relation: 'depends on' },
    { title: 'Unblocks', relation: 'depends on', incoming: true },
    { title: 'Changes this document', relation: 'changes document' },
  ],
  goal: [
    owner, contributors, { title: 'Contributing documents', relation: 'serves', incoming: true },
    { title: 'Decisions using it as a criterion', relation: 'uses as criterion', incoming: true },
    { title: 'Reports that measure it', relation: 'measures', incoming: true },
  ],
  'team-member': [
    { title: 'Goals owned', relation: 'owns' },
    { title: 'Goals contributed to', relation: 'contributes to' },
    { title: 'Waiting for me', relation: 'awaits confirmation' },
    { title: 'Last report', relation: 'published last' },
    { title: 'Cards opened in 30 days', relation: 'opened' },
  ],
};

export const panelRelations = (page: string): string => [...new Set(rules[page]?.map(rule => rule.relation))].join(',');

export function relatedGroups(page: string, graph: GraphNeighbourhood) {
  const nodes = new Map(graph.nodes.map(node => [node.id, node]));
  return (rules[page] ?? []).flatMap(rule => {
    const ids = new Set(graph.edges.filter(edge => edge.label === rule.relation
      && (rule.incoming ? edge.to : edge.from) === graph.focus).map(edge => rule.incoming ? edge.from : edge.to));
    const items = [...ids].map(id => nodes.get(id)).filter((node): node is GraphNode => !!node
      && (!rule.type || node.type === rule.type)
      && (rule.partition !== 'plan' || !!node.planGroup)
      && (page !== 'document' || rule.partition !== 'lane' || !node.planGroup)
      && (page !== 'team-member' || !['owns', 'contributes to'].includes(rule.relation)
        || node.type === 'guardrail' || node.type === 'outcome'));
    if (!items.length) return [];
    const lanes = new Map<string, GraphNode[]>();
    for (const item of items) {
      const lane = rule.partition === 'lane' ? graphStateLabel(item) : item.planGroup ?? '';
      const existing = lanes.get(lane);
      if (existing) existing.push(item);
      else lanes.set(lane, [item]);
    }
    return [{ ...rule, count: items.length, lanes: [...lanes.entries()] }];
  });
}
