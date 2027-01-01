import type { GraphNeighbourhood, GraphNode } from '../../focus-graph';

export interface GoalRelations {
  decisions: GraphNode[];
  cards: GraphNode[];
  reports: GraphNode[];
  partial: boolean;
}

/** Direct decision criteria and measurements, plus task cards from their decisions or contributing Dossiers. */
export function goalRelations(graph: GraphNeighbourhood): GoalRelations | null {
  if (!graph.focus || !Array.isArray(graph.nodes) || !Array.isArray(graph.edges)) return null;
  const incoming = (relation: string) => new Set(graph.edges
    .filter(edge => edge.to === graph.focus && edge.label === relation).map(edge => edge.from));
  const documents = incoming('serves');
  const decisions = incoming('uses as criterion');
  const reports = incoming('measures');
  const cards = new Set(graph.edges.filter(edge =>
    (edge.label === 'contains' && documents.has(edge.from)) ||
    (edge.label === 'shapes' && decisions.has(edge.from))).map(edge => edge.to));
  return {
    decisions: graph.nodes.filter(node => node.type === 'decision' && decisions.has(node.id)),
    cards: graph.nodes.filter(node => node.type === 'card' && node.state !== 'planned' && cards.has(node.id)),
    reports: graph.nodes.filter(node => node.type === 'report' && reports.has(node.id)),
    partial: graph.budgetExceeded || graph.nodes.some(node => node.type === 'group'),
  };
}
