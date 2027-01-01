import { describe, expect, it } from 'vitest';
import {
  benchLights, benchTotals, formatCost, formatDuration, formatSignedTokens, formatTokens, latestScreenshotPhase, phaseScreenshot,
  screenshotUrl, tokenDifferences, type BenchRun,
} from './bench-run';
import { FIXTURE_RUN_IDS, fixtureBenchRuns } from '../testing/bench-fixtures';

const byId = (id: string): BenchRun => fixtureBenchRuns().find(run => run.id === id)!;
const tones = (run: BenchRun) => Object.fromEntries(benchLights(run).map(light => [light.id, light.tone]));

describe('Benchmark board model (AGT-5182)', () => {
  it('sums tokens as input plus output plus cache, cost, work plus wait time and interventions from run.json', () => {
    expect(benchTotals(byId(FIXTURE_RUN_IDS.pilot))).toEqual({
      tokens: 9_000_000, costUsd: 30.625, seconds: 13_500, interventions: 0, passedChecks: 17, checks: 17,
    });
    expect(benchTotals(byId(FIXTURE_RUN_IDS.sonnet))).toMatchObject({ tokens: 12_600_000, seconds: 5_400, interventions: 2, passedChecks: 8, checks: 10 });
    expect(benchTotals(byId(FIXTURE_RUN_IDS.fable))).toEqual({
      tokens: 0, costUsd: 0, seconds: 0, interventions: 1, passedChecks: 0, checks: 0,
    });
  });

  it('lights each gate green when all pass, orange for one failure, red for more, grey before the phase ran', () => {
    expect(tones(byId(FIXTURE_RUN_IDS.pilot))).toEqual({
      function: 'success', change: 'success', incident: 'success', security: 'success', operations: 'success', quality: 'success',
    });
    // G1: F all pass, Q2 and Q3 fail; G2: A2 fails; G3 still running; G4 and G5 pending.
    expect(tones(byId(FIXTURE_RUN_IDS.opus))).toEqual({
      function: 'success', change: 'warning', incident: 'neutral', security: 'neutral', operations: 'neutral', quality: 'danger',
    });
    const opus = benchLights(byId(FIXTURE_RUN_IDS.opus));
    expect(opus.find(light => light.id === 'quality')).toMatchObject({ passed: 1, total: 3, detail: 'G1: 1 of 3 passed, failed Q2, Q3' });
    expect(opus.find(light => light.id === 'incident')!.detail).toBe('G3 has not run');
    // A retrying gate shows its latest checks: two failures are red.
    expect(tones(byId(FIXTURE_RUN_IDS.sonnet))['change']).toBe('danger');
    expect(new Set(Object.values(tones(byId(FIXTURE_RUN_IDS.fable))))).toEqual(new Set(['neutral']));
  });

  it('matches check ids to their light by prefix, ignoring checks of other lights', () => {
    const run: BenchRun = {
      id: 'r', variant: { id: 'v' }, state: 'running', createdAt: '2026-12-20T00:00:00Z', phases: [{
        id: 'P1', gate: 'G1', version: 'v1', state: 'passed',
        checks: [{ id: 'f1', passed: true }, { id: 'S9', passed: false }, { id: 'lesson', passed: false }],
      }],
    };
    expect(tones(run)).toMatchObject({ function: 'success', quality: 'neutral' });
    expect(benchLights(run).find(light => light.id === 'quality')!.detail).toBe('G1 recorded no Q checks');
  });

  it('takes the tile picture from the last phase with screenshots and builds the screenshot route', () => {
    const opus = byId(FIXTURE_RUN_IDS.opus);
    expect(latestScreenshotPhase(opus)).toBe('P2');
    expect(latestScreenshotPhase(byId(FIXTURE_RUN_IDS.fable))).toBeNull();
    const shot = phaseScreenshot(opus, 'P2', 1400)!;
    expect(shot.path).toBe('P2/round-1-1400.png');
    expect(screenshotUrl(opus, shot)).toBe(`/api/bench/runs/${FIXTURE_RUN_IDS.opus}/screenshots/P2/round-1-1400.png`);
    expect(phaseScreenshot(opus, 'P3', 1400)).toBeNull();
  });

  it('lists token differences per phase with a total row first and every member of either run', () => {
    const rows = tokenDifferences(byId(FIXTURE_RUN_IDS.pilot), byId(FIXTURE_RUN_IDS.opus));
    const p1 = rows.filter(row => row.phase === 'P1');
    expect(p1.map(row => row.member)).toEqual([null, 'developer', 'product-manager', 'review-lead']);
    expect(p1[0]).toEqual({ phase: 'P1', member: null, left: 3_600_000, right: 3_600_000, difference: 0 });
    const p4 = rows.filter(row => row.phase === 'P4');
    expect(p4[0]).toEqual({ phase: 'P4', member: null, left: 900_000, right: 0, difference: -900_000 });
    expect(p4.find(row => row.member === 'developer')).toMatchObject({ left: 685_000, right: 0 });
    const fable = tokenDifferences(byId(FIXTURE_RUN_IDS.fable), byId(FIXTURE_RUN_IDS.fable));
    expect(fable.map(row => row.phase)).toEqual(['P1', 'P2', 'P3', 'P4', 'P5']);
  });

  it('formats figures for the tiles', () => {
    expect(formatTokens(9_000_000)).toBe('9 M');
    expect(formatTokens(6_300_000)).toBe('6.3 M');
    expect(formatTokens(685_000)).toBe('685 k');
    expect(formatSignedTokens(-900_000)).toBe('−900 k');
    expect(formatSignedTokens(1_800_000)).toBe('+1.8 M');
    expect(formatCost(30.625)).toBe('$30.63');
    expect(formatDuration(13_500)).toBe('3 h 45 min');
    expect(formatDuration(900)).toBe('15 min');
  });
});
