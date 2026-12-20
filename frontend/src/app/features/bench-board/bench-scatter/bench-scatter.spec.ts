import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { FIXTURE_RUN_IDS, fixtureBenchRuns } from '../testing/bench-fixtures';
import { BenchScatterComponent, niceMax } from './bench-scatter';

describe('BenchScatterComponent (AGT-5182)', () => {
  it('rounds the token axis up to 1, 2 or 5 times a power of ten', () => {
    expect(niceMax(0)).toBe(1);
    expect(niceMax(12_600_000)).toBe(20_000_000);
    expect(niceMax(9_000_000)).toBe(10_000_000);
    expect(niceMax(30_000_000)).toBe(50_000_000);
  });

  it('marks picked runs, emits a pick on click and labels each dot for screen readers', async () => {
    TestBed.configureTestingModule({ imports: [BenchScatterComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(BenchScatterComponent);
    fixture.componentRef.setInput('runs', fixtureBenchRuns());
    fixture.componentRef.setInput('selected', [FIXTURE_RUN_IDS.sonnet]);
    const picks: string[] = [];
    fixture.componentInstance.pick.subscribe(id => picks.push(id));
    fixture.detectChanges();
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const dot = (id: string) => root.querySelector<HTMLButtonElement>(`[data-testid="bench-scatter-dot"][data-run="${id}"]`)!;

    expect(dot(FIXTURE_RUN_IDS.sonnet).classList.contains('scatter__dot--selected')).toBe(true);
    expect(dot(FIXTURE_RUN_IDS.sonnet).getAttribute('aria-label')).toContain('picked for comparison');
    expect(dot(FIXTURE_RUN_IDS.pilot).classList.contains('scatter__dot--selected')).toBe(false);
    expect(dot(FIXTURE_RUN_IDS.opus).getAttribute('aria-label')).toBe('opus-solo, run 4c2d9e13: 6.3 M tokens, 7 checks passed');
    // The tip opens on keyboard focus too and flips left near the right edge.
    dot(FIXTURE_RUN_IDS.sonnet).dispatchEvent(new FocusEvent('focus'));
    fixture.detectChanges();
    const tip = root.querySelector<HTMLElement>('[data-testid="bench-scatter-tip"]')!;
    expect(tip.textContent).toContain(FIXTURE_RUN_IDS.sonnet);
    expect(tip.classList.contains('scatter__tip--left')).toBe(true);
    dot(FIXTURE_RUN_IDS.opus).click();
    expect(picks).toEqual([FIXTURE_RUN_IDS.opus]);
  });
});
