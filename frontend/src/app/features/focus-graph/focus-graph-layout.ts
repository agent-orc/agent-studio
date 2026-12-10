import type { GraphEdge, GraphNode } from './focus-graph.model';

export interface GraphPoint {
  node: GraphNode;
  x: number;
  y: number;
  angle: number;
  radius: number;
  shortTitle: string;
  labelX: number;
  labelAnchor: string;
}

interface GraphLine extends GraphEdge {
  x1: number;
  y1: number;
  x2: number;
  y2: number;
  labelX: number;
  labelY: number;
  labelTransform: string;
  direct: boolean;
}

const CENTER = { x: 460, y: 345 };
const RADII = [0, 133, 225, 304];
const TAU = Math.PI * 2;

export function layoutGraph(nodes: GraphNode[], edges: GraphEdge[]) {
  const values = nodes.flatMap(node => node.value == null ? [] : [node.value]);
  const max = Math.max(0, ...values);
  const points = new Map<string, GraphPoint>();
  const parents = new Map<string, string[]>();

  for (const { from, to } of edges) {
    parents.set(from, [...(parents.get(from) ?? []), to]);
    parents.set(to, [...(parents.get(to) ?? []), from]);
  }

  for (let ring = 0; ring < RADII.length; ring++) {
    const row = nodes.filter(node => node.ring === ring);
    const parentAngle = (node: GraphNode) => {
      const known = (parents.get(node.id) ?? []).map(id => points.get(id))
        .find(point => point && point.node.ring === ring - 1);
      return known?.angle ?? TAU;
    };
    if (ring > 1) row.sort((a, b) => parentAngle(a) - parentAngle(b));
    row.forEach((node, index) => {
      const offset = row.length <= 1 ? 0 : ring % 2 === 1 ? 0.45 : 0.12;
      const angle = TAU * index / row.length + offset;
      const distance = RADII[ring];
      const ratio = max > 0 && node.value != null ? node.value / max : 0;
      // Circle area is linear in the metric, with a minimum target for zero or missing values.
      const radius = Math.sqrt(11 ** 2 + ratio * (22 ** 2 - 11 ** 2));
      const limit = row.length > 18 ? 13 : ring === 0 ? 37 : row.length >= 7 ? 19 : 23;
      const title = row.length > 18 && node.key ? node.key : node.title;
      const displacement = distance * Math.sin(angle);
      const side = ring === 1 && row.length >= 6 && Math.abs(displacement) > 24 ? Math.sign(displacement) : 0;
      points.set(node.id, {
        node, x: CENTER.x + displacement, y: CENTER.y - distance * Math.cos(angle),
        angle, radius, shortTitle: title.length > limit ? title.slice(0, limit - 1) + '…' : title,
        labelX: side * 4, labelAnchor: side === 0 ? 'middle' : side < 0 ? 'end' : 'start',
      });
    });
  }

  const lines: GraphLine[] = [];
  for (const edge of edges) {
    const from = points.get(edge.from);
    const to = points.get(edge.to);
    if (!from || !to) continue;
    const dx = to.x - from.x;
    const dy = to.y - from.y;
    const distance = Math.hypot(dx, dy);
    if (!distance) continue;
    const angle = Math.atan2(dy, dx) * 180 / Math.PI;
    const direct = (from.node.ring === 0 && to.node.ring === 1) || (to.node.ring === 0 && from.node.ring === 1);
    const labelT = from.node.ring === 0 ? 0.57 : 0.43;
    const labelX = from.x + dx * labelT;
    const labelY = from.y + dy * labelT;
    const upright = angle > 90 || angle < -90 ? angle + 180 : angle;
    lines.push({
      ...edge, direct,
      x1: from.x + dx / distance * (from.radius + 3),
      y1: from.y + dy / distance * (from.radius + 3),
      x2: to.x - dx / distance * (to.radius + 5),
      y2: to.y - dy / distance * (to.radius + 5),
      labelX, labelY, labelTransform: `rotate(${upright} ${labelX} ${labelY})`,
    });
  }
  const rings = Math.max(0, ...nodes.map(node => node.ring));
  const size = RADII[rings] * 2 + 104;
  return { points: [...points.values()], lines, center: CENTER, size,
    rings: RADII.slice(1, rings + 1), min: values.length ? Math.min(...values) : null, max: values.length ? max : null };
}
