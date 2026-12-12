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
export interface GraphOptions {
  focus?: string;
  depth?: string;
  metric?: string;
  types?: string;
  kind?: string;
  area?: string;
  state?: string;
  owner?: string;
  from?: string;
  until?: string;
  expand?: string;
  page?: string;
  relations?: string;
}

export const GRAPH_QUERY_KEYS: readonly (keyof GraphOptions)[] =
  ['focus', 'depth', 'metric', 'types', 'kind', 'area', 'state', 'owner', 'from', 'until', 'expand', 'page', 'relations'];

export function readGraphOptions(query: URLSearchParams): GraphOptions {
  const options: GraphOptions = {};
  for (const key of GRAPH_QUERY_KEYS) {
    const value = query.get(key);
    if (value) options[key] = value;
  }
  return options;
}

export function graphQuery(options: GraphOptions): URLSearchParams {
  const query = new URLSearchParams();
  for (const key of GRAPH_QUERY_KEYS) {
    const value = options[key];
    if (value) query.set(key, value);
  }
  return query;
}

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

export function workbenchItemFocus(workbenchId: string, candidate: string | null): string | undefined {
  return candidate && ['decision', 'planned'].some(type => candidate.startsWith(`${type}:${workbenchId}:`))
    ? candidate : undefined;
}
