import type { TeamRelation } from './team-editor.model';

const NODE_WIDTH = 174;
const NODE_HEIGHT = 104;
const COLUMN_GAP = 38;
const ROW_GAP = 54;
const INSET = 24;
const FIRST_ROW = 132;

export interface OutlineMember { id: string; depth: number }

export function teamOutline(ids: readonly string[], relations: readonly TeamRelation[]): OutlineMember[] {
  const known = new Set(ids);
  const children = new Map<string, string[]>();
  const parented = new Set<string>();
  for (const { kind, from, to } of relations) {
    if (kind !== 'reports-to' || !known.has(from) || !known.has(to) || parented.has(from)) continue;
    const siblings = children.get(to) ?? [];
    children.set(to, [...siblings, from]);
    parented.add(from);
  }
  const seen = new Set<string>();
  const outline: OutlineMember[] = [];
  const roots = ids.filter(id => !parented.has(id));
  // Visiting leftovers also displays drafts with a cycle or a disconnected member.
  for (const root of [...roots, ...ids]) {
    const stack = [{ id: root, depth: 0 }];
    while (stack.length) {
      const row = stack.pop()!;
      if (seen.has(row.id)) continue;
      seen.add(row.id);
      outline.push(row);
      for (const child of [...(children.get(row.id) ?? [])].reverse()) {
        stack.push({ id: child, depth: row.depth + 1 });
      }
    }
  }
  return outline;
}

interface GraphNode { id: string; x: number; y: number; external: boolean }
interface GraphEdge { relation: TeamRelation; path: string }

export function teamGraph(outline: readonly OutlineMember[], width: number, relations: readonly TeamRelation[]) {
  const graphWidth = Math.max(width, NODE_WIDTH + 2 * INSET);
  const columns = Math.max(1, Math.floor((graphWidth - 2 * INSET + COLUMN_GAP) / (NODE_WIDTH + COLUMN_GAP)));
  const tiers = new Map<number, string[]>();
  for (const { id, depth } of outline) {
    const tier = tiers.get(depth) ?? [];
    tier.push(id);
    tiers.set(depth, tier);
  }
  const nodes: GraphNode[] = [];
  let y = FIRST_ROW;
  const place = (ids: string[], external: boolean) => {
    for (let first = 0; first < ids.length; first += columns) {
      const row = ids.slice(first, first + columns);
      const left = (graphWidth - row.length * (NODE_WIDTH + COLUMN_GAP) + COLUMN_GAP) / 2;
      row.forEach((id, index) => nodes.push({ id, external, x: left + index * (NODE_WIDTH + COLUMN_GAP), y }));
      y += NODE_HEIGHT + ROW_GAP;
    }
  };
  for (const depth of [...tiers.keys()].sort((left, right) => left - right)) {
    place(tiers.get(depth)!, false);
  }
  const externalIds = [...new Set(relations.filter(relation => relation.targetTeam === 'workspace').map(relation => relation.to))];
  place(externalIds, true);

  const local = new Map(nodes.filter(node => !node.external).map(node => [node.id, node]));
  const external = new Map(nodes.filter(node => node.external).map(node => [node.id, node]));
  const pairCounts = new Map<string, number>();
  const edges: GraphEdge[] = [];
  relations.forEach(relation => {
    const from = local.get(relation.from);
    const to = (relation.targetTeam === 'workspace' ? external : local).get(relation.to);
    if (!from || !to) return;
    const pair = [relation.from, relation.to].sort().join('/');
    const count = pairCounts.get(pair) ?? 0;
    pairCounts.set(pair, count + 1);
    const offset = count === 0 ? 0 : (count % 2 ? 1 : -1) * Math.min(20, 7 * Math.ceil(count / 2));
    edges.push({ relation, path: edgePath(from, to, offset) });
  });
  return { nodes, edges, width: graphWidth, height: Math.max(204, y - ROW_GAP + INSET), nodeWidth: NODE_WIDTH, nodeHeight: NODE_HEIGHT };
}

function edgePath(from: GraphNode, to: GraphNode, offset: number): string {
  const middleX = from.x + NODE_WIDTH / 2;
  const middleY = from.y + NODE_HEIGHT / 2;
  if (from === to) {
    return `M ${from.x + NODE_WIDTH} ${middleY + 10} c 24 0 24 -20 2 -20`;
  }
  if (from.y === to.y) {
    const rightward = to.x > from.x;
    const x = from.x + (rightward ? NODE_WIDTH : 0);
    const endX = to.x + (rightward ? 0 : NODE_WIDTH);
    const lane = middleY + offset;
    if (Math.abs(to.x - from.x) <= NODE_WIDTH + COLUMN_GAP) return `M ${x} ${lane} H ${endX}`;
    const rail = from.y - 20 - offset / 2;
    return `M ${middleX} ${from.y} V ${rail} H ${to.x + NODE_WIDTH / 2} V ${to.y - 2}`;
  }
  const downward = to.y > from.y;
  const y = from.y + (downward ? NODE_HEIGHT : 0);
  const endY = to.y + (downward ? 0 : NODE_HEIGHT);
  const x = middleX + offset;
  const endX = to.x + NODE_WIDTH / 2 + offset;
  const bend = y + (downward ? 1 : -1) * (ROW_GAP / 2 + offset / 2);
  if (Math.abs(endY - y) <= ROW_GAP) return `M ${x} ${y} C ${x} ${bend}, ${endX} ${bend}, ${endX} ${endY}`;

  const rail = from.x < to.x ? to.x - COLUMN_GAP / 2 : to.x + NODE_WIDTH + COLUMN_GAP / 2;
  const approach = endY + (downward ? -1 : 1) * ROW_GAP / 4;
  return `M ${x} ${y} V ${bend} H ${rail} V ${approach} H ${endX} V ${endY}`;
}
