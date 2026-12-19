import type { StatusTone } from '../status-indicator/status-indicator.component';

/**
 * Product state of a card, document or repository file (AGT-4785), as
 * `GET /api/product-state` returns it. Derived from delivery, never set by
 * hand. Contract: docs/system/contracts/product-state.md.
 */
export type ProductStateName = 'planned' | 'on-develop' | 'released' | 'live' | 'no-delivery' | 'unknown';

export type ProductEnvironmentStateName =
  | 'live'
  | 'older'
  | 'partial'
  | 'not-deployed'
  | 'deploying'
  | 'failed'
  | 'rolled-back'
  | 'unknown';

/** One deploy release and the product version (`VERSION` at its commit, nearest `v*` tag) it carries. */
export interface ProductStateRelease {
  id: string;
  version: string;
  commitSha: string;
  createdAtUtc: string;
  productVersion?: string | null;
  productTag?: string | null;
  commitsAfterTag?: number | null;
}

export interface ProductStateEnvironment {
  environmentId: string;
  name: string;
  kind: string;
  state: ProductEnvironmentStateName;
  release?: ProductStateRelease | null;
  sinceUtc?: string | null;
  planned: boolean;
  liveCount?: number | null;
  total?: number | null;
}

export interface ProductStateCounts {
  planned: number;
  onDevelop: number;
  released: number;
  live: number;
  noDelivery: number;
  unknown: number;
}

/** The badge input: one entry of the product-state response. */
export interface ProductStateValue {
  subject?: string;
  state: ProductStateName;
  release?: ProductStateRelease | null;
  changedAfterRelease: boolean;
  environments: readonly ProductStateEnvironment[];
  plannedNotDeployed: readonly string[];
  lastChange?: { sha: string; atUtc: string } | null;
  counts?: ProductStateCounts | null;
  files?: readonly ProductStateValue[] | null;
}

/** The environment a live object names first: Production before others, then the latest in order. */
export function productStateLiveEnvironment(value: ProductStateValue): ProductStateEnvironment | null {
  const live = value.environments.filter(environment => environment.state === 'live');
  return live.find(environment => environment.kind === 'production') ?? live[live.length - 1] ?? null;
}

/** The product version of a release, falling back to the deploy release version. */
export function productStateVersion(release: ProductStateRelease | null | undefined): string | null {
  return release?.productVersion ?? release?.version ?? null;
}

/** The compact label: "Live on Production · 0.9.5", "On develop", "Planned", "Changed on develop, not released". */
export function productStateLabel(value: ProductStateValue): string {
  const base = baseLabel(value);
  const counts = value.counts;
  if (!counts) return base;
  const counted = counts.planned + counts.onDevelop + counts.released + counts.live;
  return counts.live > 0 && counts.live < counted ? `${base} · ${counts.live} of ${counted} live` : base;
}

export function productStateTone(value: ProductStateValue): StatusTone {
  switch (value.state) {
    case 'live':
      return 'success';
    case 'released':
      return 'info';
    case 'on-develop':
      return value.changedAfterRelease ? 'warning' : 'info';
    default:
      return 'neutral';
  }
}

/** Tooltip text: the label, then one line per environment, planned environments, card counts and own files. */
export function productStateDetail(value: ProductStateValue): string {
  const lines = [productStateLabel(value)];
  for (const environment of value.environments) lines.push(environmentLine(environment));
  for (const name of value.plannedNotDeployed) lines.push(`Planned for ${name}, not deployed yet`);
  if (value.counts) {
    const parts = countParts(value.counts);
    if (parts.length > 0) lines.push(`Cards: ${parts.join(', ')}`);
  }
  if (value.lastChange) lines.push(`Last change on develop ${formatUtc(value.lastChange.atUtc)} · ${value.lastChange.sha.slice(0, 8)}`);
  for (const file of value.files ?? []) {
    const name = (file.subject ?? '').split('/').pop() || 'File';
    lines.push(`${name}: ${productStateLabel(file)}`);
  }
  return lines.join('\n');
}

/** "2026.12.07.3 = 0.9.5, 12 commits after v0.9.5". */
export function productStateReleaseText(release: ProductStateRelease): string {
  if (!release.productVersion) return `release ${release.version}`;
  const tag = release.productTag
    ? release.commitsAfterTag
      ? `, ${release.commitsAfterTag} commits after ${release.productTag}`
      : `, tagged ${release.productTag}`
    : '';
  return `release ${release.version} = ${release.productVersion}${tag}`;
}

function baseLabel(value: ProductStateValue): string {
  switch (value.state) {
    case 'live': {
      const environment = productStateLiveEnvironment(value);
      const version = productStateVersion(environment?.release ?? value.release);
      const where = environment ? `Live on ${environment.name}` : 'Live';
      return version ? `${where} · ${version}` : where;
    }
    case 'released': {
      const version = productStateVersion(value.release);
      return version ? `Released · ${version}` : 'Released';
    }
    case 'on-develop':
      return value.changedAfterRelease ? 'Changed on develop, not released' : 'On develop';
    case 'planned':
      return 'Planned';
    case 'no-delivery':
      return 'No delivery';
    default:
      return 'State unknown';
  }
}

function environmentLine(environment: ProductStateEnvironment): string {
  const release = environment.release ? ` · ${productStateReleaseText(environment.release)}` : '';
  const since = environment.sinceUtc ? ` since ${formatUtc(environment.sinceUtc)}` : '';
  const planned = environment.planned ? ' (planned)' : '';
  switch (environment.state) {
    case 'live':
      return `${environment.name}: live${since}${release}`;
    case 'older':
      return `${environment.name}: older version live${since}${release}`;
    case 'partial':
      return `${environment.name}: ${environment.liveCount ?? 0} of ${environment.total ?? 0} cards live${release}`;
    case 'not-deployed':
      return `${environment.name}: not deployed${planned}`;
    case 'rolled-back':
      return `${environment.name}: rolled back${release}`;
    default:
      return `${environment.name}: ${environment.state.replaceAll('-', ' ')}${planned}`;
  }
}

function countParts(counts: ProductStateCounts): string[] {
  return [
    [counts.live, 'live'],
    [counts.released, 'released'],
    [counts.onDevelop, 'on develop'],
    [counts.planned, 'planned'],
    [counts.noDelivery, 'without delivery'],
    [counts.unknown, 'unknown'],
  ].filter(([count]) => Number(count) > 0).map(([count, label]) => `${count} ${label}`);
}

/** "2026-12-07 14:02 UTC": the same text on every host and locale. */
function formatUtc(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`;
}
