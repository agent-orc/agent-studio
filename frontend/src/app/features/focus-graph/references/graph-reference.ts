import type { GraphNeighbourhood, GraphNode } from '../focus-graph.model';
import { graphStateLabel } from '../focus-graph.service';

export interface GraphReference {
  project: string;
  focus: string;
  title?: string | null;
  detail?: string;
}

export function referenceKind(node: GraphNode): string {
  switch (node.type) {
    case 'document':
      switch (node.kind) {
        case 'decision': return 'Decision document';
        case 'research': return 'Report';
        case 'plan': return 'Plan';
        case 'guide': return 'Guide';
        case 'story': return 'Story';
        case 'goal': return 'Goal document';
        default: return 'Document';
      }
    case 'outcome':
    case 'guardrail': return 'Goal';
    case 'card': return node.state === 'planned' || node.planGroup ? 'Planned card' : 'Card';
    case 'decision': return 'Decision';
    case 'report': return 'Report';
    case 'team-member': return 'Team member';
    default: return 'Group';
  }
}

export function referenceMetadata(graph: GraphNeighbourhood) {
  const node = graph.nodes.find(item => item.id === graph.focus);
  if (!node) return null;
  const neighbours = new Map(graph.nodes.map(item => [item.id, item]));
  const ownerLink = graph.edges.find(edge => edge.to === node.id && edge.label === 'owns');
  const owner = (ownerLink && neighbours.get(ownerLink.from)?.title)
    || graph.facets.owners.find(option => option.value === node.owner)?.label
    || node.owner;
  const serves = new Map<string, GraphNode>();
  for (const edge of graph.edges) {
    const neighbor = edge.from === node.id ? neighbours.get(edge.to) : neighbours.get(edge.from);
    if (!neighbor) continue;
    if (edge.from === node.id && (['serves', 'uses as criterion', 'then held as', 'measures', 'changes document'].includes(edge.label)
      || (node.type === 'team-member' && ['owns', 'contributes to'].includes(edge.label)
        && ['outcome', 'guardrail'].includes(neighbor.type)))
      || edge.to === node.id && ['contains', 'shapes'].includes(edge.label)) {
      serves.set(neighbor.id, neighbor);
    }
  }
  if (!serves.size) {
    const parent = graph.lineage?.at(-2)?.node;
    if (parent) serves.set(parent.id, parent);
  }
  return { node, owner, serves: [...serves.values()], kind: referenceKind(node), state: graphStateLabel(node) };
}
