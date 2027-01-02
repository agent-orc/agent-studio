import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import type { BenchRun } from '../models/bench-run';
import { FIXTURE_RUN_IDS, fixtureBenchRuns } from '../testing/bench-fixtures';
import { BenchBoardComponent } from './bench-board';

const PATH = '/api/bench/runs';

describe('BenchBoardComponent (AGT-5182)', () => {
  let fixture: ComponentFixture<BenchBoardComponent>;
  let http: HttpTestingController;
  let root: HTMLElement;

  async function mount(runs: BenchRun[] | { status: number }): Promise<void> {
    TestBed.configureTestingModule({
      imports: [BenchBoardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(BenchBoardComponent);
    root = fixture.nativeElement as HTMLElement;
    const request = http.expectOne(PATH);
    if (Array.isArray(runs)) request.flush(runs);
    else request.flush({ error: 'refused' }, { status: runs.status, statusText: 'Refused' });
    await settle();
  }

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  afterEach(() => http.verify());

  const all = (id: string, scope: ParentNode = root) => Array.from(scope.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const text = (id: string, scope: ParentNode = root) => all(id, scope)[0]?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
  const tile = (id: string) => root.querySelector<HTMLElement>(`[data-testid="bench-tile"][data-run="${id}"]`)!;

  it('renders one tile per run, newest first, with tokens, cost, time, interventions and check lights', async () => {
    await mount(fixtureBenchRuns());
    expect(all('bench-tile').map(node => node.dataset['run'])).toEqual([
      FIXTURE_RUN_IDS.fable, FIXTURE_RUN_IDS.opus, FIXTURE_RUN_IDS.sonnet, FIXTURE_RUN_IDS.pilot,
    ]);
    expect(text('bench-meta')).toContain('4 runs');

    const pilot = tile(FIXTURE_RUN_IDS.pilot);
    expect(text('bench-tile-variant', pilot)).toBe('pilot');
    expect(text('bench-tile-tokens', pilot)).toBe('9 M');
    expect(text('bench-tile-cost', pilot)).toBe('$30.63');
    expect(text('bench-tile-time', pilot)).toBe('3 h 45 min');
    expect(text('bench-tile-interventions', pilot)).toBe('0');
    expect(text('bench-tile-checks', pilot)).toBe('17 of 17 checks passed');

    const opus = tile(FIXTURE_RUN_IDS.opus);
    const lights = all('bench-light', opus);
    expect(lights.map(node => [node.dataset['light'], node.dataset['tone']])).toEqual([
      ['function', 'success'], ['change', 'warning'], ['incident', 'neutral'],
      ['security', 'neutral'], ['operations', 'neutral'], ['quality', 'danger'],
    ]);
    expect(lights.map(node => node.querySelector('app-status-indicator')!.textContent!.trim()))
      .toEqual(['Function', 'Change', 'Incident', 'Security', 'Operations', 'Quality']);
    expect(text('bench-tile-interventions', tile(FIXTURE_RUN_IDS.sonnet))).toBe('2');
  });

  it('shows the latest 1400 px screenshot on the tile and a placeholder for a run without screenshots', async () => {
    await mount(fixtureBenchRuns());
    const shots = all('bench-tile-shot', tile(FIXTURE_RUN_IDS.opus));
    expect(shots).toHaveLength(1);
    expect(shots[0].querySelector('img')!.getAttribute('src'))
      .toBe(`/api/bench/runs/${FIXTURE_RUN_IDS.opus}/screenshots/P2/round-1-1400.png`);
    expect(text('bench-tile-latest', tile(FIXTURE_RUN_IDS.opus))).toBe('Latest: P2 at 1400 px');
    expect(all('bench-tile-no-shot', tile(FIXTURE_RUN_IDS.fable))).toHaveLength(1);
  });

  it('keeps the latest desktop capture when the next phase only recorded a phone screenshot', async () => {
    const run = fixtureBenchRuns().find(entry => entry.id === FIXTURE_RUN_IDS.opus)!;
    const phases = run.phases!.map(phase => phase.id === 'P2'
      ? { ...phase, screenshots: phase.screenshots!.filter(shot => shot.width === 390) }
      : phase);
    await mount([{ ...run, phases }]);
    expect(text('bench-tile-latest')).toBe('Latest: P1 at 1400 px');
    expect(all('bench-tile-shot')[0].querySelector('img')!.getAttribute('src')).toContain('/P1/round-0-1400.png');
    all('bench-phase-P2')[0].click();
    await settle();
    expect(all('bench-tile-shot').map(shot => shot.dataset['width'])).toEqual(['390']);
  });

  it('switches a tile to one phase at both widths with the phase chips', async () => {
    await mount(fixtureBenchRuns());
    const pilot = tile(FIXTURE_RUN_IDS.pilot);
    all('bench-phase-P3', pilot)[0].click();
    await settle();
    expect(all('bench-tile-shots', pilot)[0].dataset['phase']).toBe('P3');
    expect(all('bench-tile-shot', pilot).map(node => [node.dataset['width'], node.querySelector('img')!.getAttribute('src')])).toEqual([
      ['1400', `/api/bench/runs/${FIXTURE_RUN_IDS.pilot}/screenshots/P3/round-0-1400.png`],
      ['390', `/api/bench/runs/${FIXTURE_RUN_IDS.pilot}/screenshots/P3/round-0-390.png`],
    ]);
    // A phase without screenshots cannot be picked.
    expect(all('bench-phase-P4', tile(FIXTURE_RUN_IDS.opus))[0].hasAttribute('disabled')).toBe(true);
  });

  it('plots tokens against passed checks and names variant and run id on hover', async () => {
    await mount(fixtureBenchRuns());
    const dots = all('bench-scatter-dot');
    expect(dots).toHaveLength(4);
    const pilot = dots.find(node => node.dataset['run'] === FIXTURE_RUN_IDS.pilot)!;
    const sonnet = dots.find(node => node.dataset['run'] === FIXTURE_RUN_IDS.sonnet)!;
    const fable = dots.find(node => node.dataset['run'] === FIXTURE_RUN_IDS.fable)!;
    // Axis maximum: 20 M tokens and 17 checks.
    expect(pilot.style.left).toBe('45%');
    expect(pilot.style.bottom).toBe('100%');
    expect(sonnet.style.left).toBe('63%');
    expect(fable.style.left).toBe('0%');
    expect(fable.style.bottom).toBe('0%');

    pilot.dispatchEvent(new MouseEvent('mouseenter'));
    await settle();
    expect(text('bench-scatter-tip')).toContain('pilot');
    expect(text('bench-scatter-tip')).toContain(FIXTURE_RUN_IDS.pilot);
    pilot.dispatchEvent(new MouseEvent('mouseleave'));
    await settle();
    expect(all('bench-scatter-tip')).toHaveLength(0);
  });

  it('compares two picked runs side by side and drops the older pick for a third', async () => {
    await mount(fixtureBenchRuns());
    expect(all('bench-compare')).toHaveLength(0);
    all('bench-tile-compare', tile(FIXTURE_RUN_IDS.pilot))[0].click();
    await settle();
    expect(text('bench-compare-hint')).toContain('Pick one more run');
    all('bench-scatter-dot').find(node => node.dataset['run'] === FIXTURE_RUN_IDS.opus)!.click();
    await settle();

    const compare = all('bench-compare')[0];
    expect(compare.dataset['phase']).toBe('P2');
    expect(all('bench-compare-side').map(node => node.dataset['run'])).toEqual([FIXTURE_RUN_IDS.pilot, FIXTURE_RUN_IDS.opus]);
    expect(all('bench-compare-shot').map(node => node.getAttribute('src'))).toEqual([
      `/api/bench/runs/${FIXTURE_RUN_IDS.pilot}/screenshots/P2/round-0-1400.png`,
      `/api/bench/runs/${FIXTURE_RUN_IDS.opus}/screenshots/P2/round-1-1400.png`,
    ]);
    expect(all('bench-lights', compare)).toHaveLength(2);
    const p4Total = compare.querySelector<HTMLElement>('[data-testid="bench-compare-row"][data-phase="P4"][data-member="total"]')!;
    expect(text('bench-compare-difference', p4Total)).toBe('−900 k');
    expect(tile(FIXTURE_RUN_IDS.pilot).dataset['compared']).toBe('true');

    // Phase P3: the running opus run has no screenshot yet.
    all('bench-compare-phase-P3', compare)[0].click();
    await settle();
    expect(all('bench-compare-shot')).toHaveLength(1);
    expect(all('bench-compare-no-shot')).toHaveLength(1);

    all('bench-tile-compare', tile(FIXTURE_RUN_IDS.sonnet))[0].click();
    await settle();
    expect(all('bench-compare-side').map(node => node.dataset['run'])).toEqual([FIXTURE_RUN_IDS.opus, FIXTURE_RUN_IDS.sonnet]);
    expect(tile(FIXTURE_RUN_IDS.pilot).dataset['compared']).toBeUndefined();

    all('bench-compare-close')[0].click();
    await settle();
    expect(all('bench-compare')).toHaveLength(0);
  });

  it('names the action in the empty state when no run exists', async () => {
    await mount([]);
    expect(all('bench-tile')).toHaveLength(0);
    expect(all('bench-scatter')).toHaveLength(0);
    expect(text('bench-empty')).toContain('No benchmark runs yet');
    expect(text('bench-empty')).toContain('POST /api/bench/runs');
  });

  it('reports a refused read', async () => {
    await mount({ status: 403 });
    expect(text('bench-error')).toBe('Benchmark runs are for owner and operator sessions.');
  });

  it('reads the runs again on Refresh', async () => {
    await mount(fixtureBenchRuns());
    all('bench-refresh')[0].click();
    http.expectOne(PATH).flush(fixtureBenchRuns().slice(0, 1));
    await settle();
    expect(all('bench-tile')).toHaveLength(1);
  });
});
