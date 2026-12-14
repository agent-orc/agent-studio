export const GRAPH_TYPES = {
  outcome: 'Outcome',
  guardrail: 'Guardrail',
  document: 'Document',
  decision: 'Decision',
  card: 'Card',
  'team-member': 'Team member',
  report: 'Report',
} as const;

export const GRAPH_METRICS = {
  none: 'None',
  tokens: 'Tokens',
  duration: 'Duration',
  cost: 'Cost',
} as const;

export type GraphType = keyof typeof GRAPH_TYPES;
export type GraphMetric = keyof typeof GRAPH_METRICS;
export interface GraphOption { value: string; label: string }
export interface GraphNode {
  id: string;
  type: GraphType | 'group';
  title: string;
  key: string | null;
  state: string | null;
  stateLabel: string | null;
  kind: string | null;
  owner: string | null;
  areas: string[];
  activity: string | null;
  open: string | null;
  section: string | null;
  ring: number;
  value: number | null;
  partial: boolean;
  hiddenCards: number;
  nextPage: number | null;
  health?: string | null;
  completedCards?: number | null;
  totalCards?: number | null;
  reportTeamMember?: string | null;
  planGroup?: string | null;
  plannedCards?: number | null;
  openDecisions?: number | null;
  assumedDecisions?: number | null;
  plannedKey?: string | null;
}
export interface GraphEdge { from: string; to: string; label: string }
export interface GraphNeighbourhood {
  project: string;
  focus: string | null;
  nodes: GraphNode[];
  edges: GraphEdge[];
  facets: { kinds: GraphOption[]; areas: GraphOption[]; states: GraphOption[]; owners: GraphOption[] };
  metric: { name: GraphMetric; fromMs: number | null; untilMs: number | null };
  budget: number;
  budgetExceeded: boolean;
  hasRelations: boolean;
  lineage?: { node: GraphNode; alternatives: GraphNode[] }[] | null;
}
