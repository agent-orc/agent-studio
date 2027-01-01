import type { SourceFile, Address } from '../quality-data';
import { catalog } from '../metrics/catalog';
import { district, measures, type Answer, type Report } from './questions';

export interface Arc {
  from: string;
  to: string;
  weight: number;
  kind: 'uses' | 'used' | 'apart' | 'cut';
}
interface Building {
  file: SourceFile;
  reason: string;
  height: number;
  tone: string;
}
export interface Picture {
  buildings: Building[];
  tags: string[];
  arcs: Arc[];
  selected: string | null;
  flat: boolean;
}

export function connections(files: SourceFile[], file: SourceFile) {
  const me = district(file),
    byPath = new Map(files.map((f) => [f.path, f]));
  const linked = new Map<string, Arc>();
  for (const source of files) {
    const from = district(source);
    const visited = new Set<string>();
    for (const path of source.uses) {
      const target = byPath.get(path);
      if (!target) continue;
      const to = district(target);
      if (from === to || visited.has(to) || (from !== me && to !== me)) continue;
      visited.add(to);
      const key = from + '→' + to;
      const edge = linked.get(key) ?? { from, to, weight: 0, kind: from === me ? 'uses' : 'used' };
      edge.weight++;
      linked.set(key, edge);
    }
  }
  return [...linked.values()].sort((a, b) => b.weight - a.weight).slice(0, 5);
}

function questionArcs(report: Report): Arc[] {
  return report.rows.flatMap((row): Arc[] => {
    if (row.cut) return [{ ...row.cut, weight: row.score, kind: 'cut' }];
    if (row.files.length === 2)
      return [{ from: row.files[0].path, to: row.files[1].path, weight: row.score, kind: 'apart' }];
    return [];
  });
}
export function dimension(key: string | null) {
  const builtIn = measures.find((m) => m.key === key);
  if (builtIn) return builtIn;
  // Older city links stored the catalog display name in colour and height.
  const metric = catalog.find((m) => m.rank && (m.id === key || m.name === key));
  return metric?.rank ? { key: metric.id, label: metric.name, value: metric.rank } : measures[0];
}
export function ownRanking(files: SourceFile[], height: string | null) {
  const measure = dimension(height);
  return files
    .flatMap((file): Answer[] => {
      const value = measure.value(file);
      return value == null || !Number.isFinite(value)
        ? []
        : [
            {
              files: [file],
              score: value,
              reason: measure.label + ' · ' + Number(value.toFixed(2)),
            },
          ];
    })
    .sort((a, b) => b.score - a.score)
    .slice(0, 14);
}
export function picture(
  files: SourceFile[],
  report: Report,
  selected: SourceFile | undefined,
  route: Address,
  own: boolean,
  links: Arc[],
  rows: Answer[],
): Picture {
  const colour = dimension(route.colour ?? route.metric),
    height = dimension(route.height ?? route.metric);
  const hits = report.hits;
  const ramp = report.id === 'good' ? 'good' : 'ramp';
  const peak = own ? files.reduce((v, f) => Math.max(v, colour.value(f) ?? 0), 1) : 1;
  const ranks = new Map([...hits.keys()].map((path, i) => [path, i]));
  const buildings = files.map((file) => {
    const rank = ranks.get(file.path);
    const value = own ? height.value(file) : file.branches;
    const size = Math.min(19, Math.sqrt(Math.max(0, value ?? 0)) * 0.96);
    const tone = own
      ? 'ramp-' + Math.ceil(3 * Math.sqrt(Math.max(0, colour.value(file) ?? 0) / peak))
      : rank == null
        ? 'ramp-0'
        : ramp + '-' + (rank < 7 ? 3 : rank < 40 ? 2 : 1);
    const reason = own
      ? colour.label +
        ' · ' +
        (colour.value(file) ?? 'not measured') +
        ' · ' +
        height.label +
        ' · ' +
        (value ?? 'not measured')
      : (hits.get(file.path) ?? file.branches + ' branches · ' + file.lines + ' lines');
    return {
      file,
      tone,
      reason,
      height: own ? size : rank == null ? size * 0.22 : Math.max(2.5, size),
    };
  });
  const tags = own ? rows.map((r) => r.files[0].path) : [...hits.keys()];
  return {
    buildings,
    tags: (selected ? [selected.path, ...tags.filter((p) => p !== selected.path)] : tags).slice(
      0,
      7,
    ),
    arcs: selected ? links : own ? [] : questionArcs(report),
    selected: selected?.path ?? null,
    flat: route.flat === '1',
  };
}
export function draft(report: Report) {
  const files = report.rows
    .slice(0, 3)
    .map((row) =>
      [
        row.cut ? row.cut.from + ' → ' + row.cut.to : '',
        ...(row.cut ? row.files.slice(0, 1) : row.files).map((f) => f.path),
        row.reason,
      ]
        .filter(Boolean)
        .join('\n'),
    );
  return {
    title: report.label,
    prefill: [report.label, report.finding, ...files, report.advice].join('\n\n'),
  };
}
