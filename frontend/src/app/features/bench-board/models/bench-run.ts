import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/**
 * Benchmark board model (AGT-5182). The wire shape is the run record of
 * `GET /api/bench/runs` (AGT-5170) with the phase fields of run.json
 * (AGT-5180, docs/system/contracts/bench-runs.md). Every figure the board
 * shows is derived here from that record, never from the team's own claims.
 */
export interface BenchCheck { readonly id: string; readonly passed: boolean; readonly evidence?: string | null; }
interface BenchScreenshot { readonly width: number; readonly path: string; }
export interface BenchTokens {
  readonly member: string;
  readonly input: number;
  readonly output: number;
  readonly cache: number;
  readonly costUsd: number;
}
export interface BenchPhase {
  readonly id: string;
  readonly gate: string;
  readonly version: string;
  readonly state: string;
  readonly commit?: string | null;
  readonly hostname?: string | null;
  readonly checks?: readonly BenchCheck[] | null;
  readonly screenshots?: readonly BenchScreenshot[] | null;
  readonly tokens?: readonly BenchTokens[] | null;
  readonly workSeconds?: number | null;
  readonly waitSeconds?: number | null;
}
interface BenchIntervention { readonly at: string; readonly by: string; readonly reason: string; }
export interface BenchRun {
  readonly id: string;
  readonly variant: { readonly id: string };
  readonly projectName?: string | null;
  readonly state: string;
  readonly createdAt: string;
  readonly startedAt?: string | null;
  readonly phases?: readonly BenchPhase[] | null;
  readonly interventions?: readonly BenchIntervention[] | null;
}

export const BENCH_PHASE_IDS = ['P1', 'P2', 'P3', 'P4', 'P5'] as const;
export type BenchPhaseId = typeof BENCH_PHASE_IDS[number];

/** The six check lights: which gate's checks, by id prefix, feed each light. */
const BENCH_LIGHTS = [
  { id: 'function', label: 'Function', gate: 'G1', prefix: 'F' },
  { id: 'change', label: 'Change', gate: 'G2', prefix: 'A' },
  { id: 'incident', label: 'Incident', gate: 'G3', prefix: 'Z' },
  { id: 'security', label: 'Security', gate: 'G4', prefix: 'S' },
  { id: 'operations', label: 'Operations', gate: 'G5', prefix: 'O' },
  { id: 'quality', label: 'Quality', gate: 'G1', prefix: 'Q' },
] as const;

export interface BenchLight {
  readonly id: string;
  readonly label: string;
  readonly tone: StatusTone;
  readonly passed: number;
  readonly total: number;
  readonly detail: string;
}

const phases = (run: BenchRun): readonly BenchPhase[] => run.phases ?? [];
const phaseTokens = (phase: BenchPhase): readonly BenchTokens[] => phase.tokens ?? [];
const tokensOf = (run: BenchRun, phaseId: string): readonly BenchTokens[] =>
  phases(run).find(phase => phase.id === phaseId)?.tokens ?? [];
const tokenSum = (entry: BenchTokens): number => (entry.input ?? 0) + (entry.output ?? 0) + (entry.cache ?? 0);

/** A phase has run once its gate recorded checks or it reached a gate state. */
function phaseRan(phase: BenchPhase | undefined): phase is BenchPhase {
  if (!phase) return false;
  return (phase.checks?.length ?? 0) > 0 || phase.state === 'passed' || phase.state === 'failed' || phase.state === 'retrying';
}

/** Green when all pass, orange when one fails, red when more fail, grey when the phase has not run. */
export function benchLights(run: BenchRun): readonly BenchLight[] {
  return BENCH_LIGHTS.map(light => {
    const phase = phases(run).find(item => item.gate === light.gate);
    const checks = phaseRan(phase)
      ? (phase.checks ?? []).filter(check => check.id.toUpperCase().startsWith(light.prefix))
      : [];
    const failed = checks.filter(check => !check.passed);
    const passed = checks.length - failed.length;
    const base = { id: light.id, label: light.label, passed, total: checks.length };
    if (!phaseRan(phase)) return { ...base, tone: 'neutral', detail: `${light.gate} has not run` };
    if (!checks.length) return { ...base, tone: 'neutral', detail: `${light.gate} recorded no ${light.prefix} checks` };
    const failedIds = failed.map(check => check.id).join(', ');
    if (!failed.length) return { ...base, tone: 'success', detail: `${light.gate}: all ${checks.length} ${light.prefix} checks passed` };
    return {
      ...base,
      tone: failed.length === 1 ? 'warning' : 'danger',
      detail: `${light.gate}: ${passed} of ${checks.length} passed, failed ${failedIds}`,
    };
  });
}

interface BenchTotals {
  readonly tokens: number;
  readonly costUsd: number;
  readonly seconds: number;
  readonly interventions: number;
  readonly passedChecks: number;
  readonly checks: number;
}

export function benchTotals(run: BenchRun): BenchTotals {
  let tokens = 0, costUsd = 0, seconds = 0, passedChecks = 0, checks = 0;
  for (const phase of phases(run)) {
    for (const entry of phaseTokens(phase)) {
      tokens += tokenSum(entry);
      costUsd += entry.costUsd ?? 0;
    }
    seconds += (phase.workSeconds ?? 0) + (phase.waitSeconds ?? 0);
    checks += phase.checks?.length ?? 0;
    passedChecks += phase.checks?.filter(check => check.passed).length ?? 0;
  }
  return { tokens, costUsd, seconds, interventions: run.interventions?.length ?? 0, passedChecks, checks };
}

/** The screenshot of one phase at one width, or null. */
export function phaseScreenshot(run: BenchRun, phaseId: string, width: number): BenchScreenshot | null {
  return phases(run).find(phase => phase.id === phaseId)?.screenshots?.find(shot => shot.width === width) ?? null;
}

/** The last phase that has screenshots; its 1400 px capture is the tile picture. */
export function latestScreenshotPhase(run: BenchRun): string | null {
  const shot = [...phases(run)].reverse().find(phase => (phase.screenshots?.length ?? 0) > 0);
  return shot?.id ?? null;
}

export function screenshotUrl(run: BenchRun, shot: BenchScreenshot): string {
  return `/api/bench/runs/${encodeURIComponent(run.id)}/screenshots/${shot.path.split('/').map(encodeURIComponent).join('/')}`;
}

/** Phase state in plain words for the phase chip tooltip. */
export function phaseSummary(run: BenchRun, phaseId: string): string {
  const phase = phases(run).find(item => item.id === phaseId);
  if (!phase) return `${phaseId}: not part of this run`;
  const checks = phase.checks ?? [];
  const passed = checks.filter(check => check.passed).length;
  const shots = phase.screenshots?.length ? '' : ', no screenshots yet';
  return `${phaseId} ${phase.state}${checks.length ? `, ${passed} of ${checks.length} checks passed` : ''}${shots}`;
}

interface BenchTokenRow {
  readonly phase: string;
  /** Member slot, or null for the phase total. */
  readonly member: string | null;
  readonly left: number;
  readonly right: number;
  readonly difference: number;
}

/** Token differences per phase and member, with one total row per phase first. */
export function tokenDifferences(left: BenchRun, right: BenchRun): readonly BenchTokenRow[] {
  const rows: BenchTokenRow[] = [];
  for (const phaseId of BENCH_PHASE_IDS) {
    const a = tokensOf(left, phaseId);
    const b = tokensOf(right, phaseId);
    const members = [...new Set([...a, ...b].map(entry => entry.member))].sort();
    const memberRows = members.map(member => {
      const l = a.filter(entry => entry.member === member).reduce((sum, entry) => sum + tokenSum(entry), 0);
      const r = b.filter(entry => entry.member === member).reduce((sum, entry) => sum + tokenSum(entry), 0);
      return { phase: phaseId, member, left: l, right: r, difference: r - l };
    });
    const l = memberRows.reduce((sum, row) => sum + row.left, 0);
    const r = memberRows.reduce((sum, row) => sum + row.right, 0);
    rows.push({ phase: phaseId, member: null, left: l, right: r, difference: r - l }, ...memberRows);
  }
  return rows;
}

const RUN_STATE_TONES: Readonly<Record<string, StatusTone>> = {
  created: 'neutral',
  running: 'running',
  finished: 'success',
  failed: 'danger',
  'budget-reached': 'warning',
  'time-reached': 'warning',
};

export function runStateTone(state: string): StatusTone {
  return RUN_STATE_TONES[state] ?? 'neutral';
}

export function runStateLabel(state: string): string {
  const text = state.replace(/-/g, ' ');
  return text.charAt(0).toUpperCase() + text.slice(1);
}

export function shortRunId(id: string): string {
  return id.replace(/-/g, '').slice(0, 8);
}

export function formatTokens(value: number): string {
  if (Math.abs(value) >= 1_000_000) return `${(value / 1_000_000).toFixed(value % 1_000_000 === 0 ? 0 : 1)} M`;
  if (Math.abs(value) >= 1_000) return `${Math.round(value / 1_000)} k`;
  return `${value}`;
}

export function formatSignedTokens(value: number): string {
  if (value === 0) return '0';
  return `${value > 0 ? '+' : '−'}${formatTokens(Math.abs(value))}`;
}

export function formatCost(value: number): string {
  return `$${value.toFixed(2)}`;
}

export function formatDuration(seconds: number): string {
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} min`;
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min`;
}
