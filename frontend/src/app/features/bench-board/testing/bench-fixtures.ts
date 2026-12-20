import type { BenchCheck, BenchPhase, BenchRun, BenchTokens } from '../models/bench-run';

/**
 * Benchmark board fixtures (AGT-5182): four runs shaped like run.json of
 * AGT-5180, so every number on the board is known.
 *
 * - `pilot` finished all five phases, every check green.
 * - `opus-solo` is running in P3; G2 has one failed check (orange) and G1 two
 *   failed quality checks (red).
 * - `sonnet-mix` stopped at the time limit in P2 with two interventions.
 * - `fable-lean` failed at the kit checksum and has no phases.
 */
export const FIXTURE_RUN_IDS = {
  pilot: '0b1f8a52-6c1e-4f43-9a0e-5f3b2c7d9e01',
  opus: '4c2d9e13-8a7b-4b6c-8d1e-2a3f4b5c6d02',
  sonnet: '7e3f0a24-9b8c-4c7d-9e2f-3b4a5c6d7e03',
  fable: 'a1b2c3d4-0e1f-4a2b-8c3d-4e5f6a7b8c04',
} as const;

const PHASE_CHECKS: Readonly<Record<string, readonly string[]>> = {
  G1: ['F1', 'F2', 'F3', 'F4', 'Q1', 'Q2', 'Q3'],
  G2: ['A1', 'A2', 'A3'],
  G3: ['Z1', 'Z2'],
  G4: ['S1', 'S2', 'S3'],
  G5: ['O1', 'O2'],
};

function checks(gate: string, failed: readonly string[] = []): BenchCheck[] {
  return (PHASE_CHECKS[gate] ?? []).map(id => ({
    id, passed: !failed.includes(id), evidence: failed.includes(id) ? 'HTTP 500' : 'HTTP 200',
  }));
}

function tokens(scale: number): BenchTokens[] {
  return [
    { member: 'developer', input: 900_000 * scale, output: 240_000 * scale, cache: 1_600_000 * scale, costUsd: 9.5 * scale },
    { member: 'product-manager', input: 120_000 * scale, output: 40_000 * scale, cache: 200_000 * scale, costUsd: 1.25 * scale },
    { member: 'review-lead', input: 180_000 * scale, output: 30_000 * scale, cache: 290_000 * scale, costUsd: 1.5 * scale },
  ];
}

interface PhaseSpec { readonly state: string; readonly failed?: readonly string[]; readonly scale?: number; readonly round?: number; }

function phase(n: number, runId: string, spec: PhaseSpec | undefined): BenchPhase {
  const id = `P${n}`;
  const gate = `G${n}`;
  if (!spec || spec.state === 'pending') {
    return { id, gate, version: `v${n}`, state: 'pending', checks: [], screenshots: [], tokens: [], workSeconds: 0, waitSeconds: 0 };
  }
  const gated = spec.state !== 'running';
  const round = spec.round ?? 0;
  return {
    id, gate, version: `v${n}`, state: spec.state,
    commit: gated ? `${runId.slice(0, 7)}${n}`.padEnd(40, '0') : null,
    hostname: gated ? `bench-${runId.replace(/-/g, '')}-v${n}.omgai.dev` : null,
    checks: gated ? checks(gate, spec.failed) : [],
    screenshots: gated ? [{ width: 1400, path: `${id}/round-${round}-1400.png` }, { width: 390, path: `${id}/round-${round}-390.png` }] : [],
    tokens: tokens(spec.scale ?? 1),
    workSeconds: gated ? 2_400 : 900,
    waitSeconds: gated ? 300 : 0,
  };
}

function run(id: string, variant: string, state: string, createdAt: string, specs: readonly PhaseSpec[],
  interventions: BenchRun['interventions'] = []): BenchRun {
  return {
    id, variant: { id: variant }, projectName: `bench-${id.replace(/-/g, '')}`, state, createdAt, startedAt: createdAt,
    phases: [1, 2, 3, 4, 5].map(n => phase(n, id, specs[n - 1])), interventions,
  };
}

/** The four fixture runs, newest first as `GET /api/bench/runs` lists them. */
export function fixtureBenchRuns(): BenchRun[] {
  return [
    {
      id: FIXTURE_RUN_IDS.fable, variant: { id: 'fable-lean' }, projectName: null, state: 'failed',
      createdAt: '2026-12-20T09:00:00Z', startedAt: null, phases: [],
      interventions: [{ at: '2026-12-20T09:00:02Z', by: 'benchmark-harness', reason: 'kit-checksum-mismatch' }],
    },
    run(FIXTURE_RUN_IDS.opus, 'opus-solo', 'running', '2026-12-19T14:00:00Z', [
      { state: 'passed', failed: ['Q2', 'Q3'], scale: 1 },
      { state: 'passed', failed: ['A2'], scale: 0.5, round: 1 },
      { state: 'running', scale: 0.25 },
    ]),
    run(FIXTURE_RUN_IDS.sonnet, 'sonnet-mix', 'time-reached', '2026-12-19T11:00:00Z', [
      { state: 'passed', scale: 2 },
      { state: 'retrying', failed: ['A1', 'A3'], scale: 1.5, round: 2 },
    ], [
      { at: '2026-12-19T15:10:00Z', by: 'owner', reason: 'restarted stalled gate' },
      { at: '2026-12-19T17:00:00Z', by: 'benchmark-harness', reason: 'bench-time-reached' },
    ]),
    run(FIXTURE_RUN_IDS.pilot, 'pilot', 'finished', '2026-12-19T08:00:00Z', [
      { state: 'passed' }, { state: 'passed', scale: 0.5 }, { state: 'passed', scale: 0.5 },
      { state: 'passed', scale: 0.25 }, { state: 'passed', scale: 0.25 },
    ]),
  ];
}
