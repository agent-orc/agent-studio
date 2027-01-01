/**
 * Graph route query codec (frontend layering F02). The graph view owns the
 * neighbourhood model; the hash route only needs the query keys and the
 * Dossier item focus rule, so both live with navigation.
 */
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

export function workbenchItemFocus(workbenchId: string, candidate: string | null): string | undefined {
  return candidate && ['decision', 'planned'].some(type => candidate.startsWith(`${type}:${workbenchId}:`))
    ? candidate : undefined;
}
