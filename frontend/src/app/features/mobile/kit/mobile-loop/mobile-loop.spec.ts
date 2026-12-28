import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import type { BriefState, ProjectLoop } from '../../models/project-brief';
import { LoopViewService } from '../../services/loop-view.service';
import { MobileLoopComponent } from './mobile-loop';

const KEY = 'atp.studio.mobile.stages';

describe('MobileLoopComponent', () => {
  let stored: string | null;
  beforeEach(() => {
    stored = localStorage.getItem(KEY);
    localStorage.removeItem(KEY);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  });
  afterEach(() => {
    if (stored === null) localStorage.removeItem(KEY); else localStorage.setItem(KEY, stored);
    TestBed.resetTestingModule();
  });

  async function draw(loop: ProjectLoop): Promise<SVGElement> {
    const fixture = TestBed.createComponent(MobileLoopComponent);
    fixture.componentRef.setInput('loop', loop);
    await fixture.whenStable();
    return (fixture.nativeElement as HTMLElement).querySelector('svg')!;
  }
  const all = (state: BriefState): readonly BriefState[] => Array.from({ length: 5 }, () => state);
  const classes = (sign: SVGElement) => [...sign.querySelectorAll('path')].map(path => path.getAttribute('class'));

  it.each([
    ['ok', 'fine'], ['warning', 'needs a look'], ['none', 'not measured'],
  ] as const)('draws and names a stage that is %s', async (state, word) => {
    for (let index = 0; index < 5; index++) {
      const other: BriefState = state === 'ok' ? 'none' : 'ok';
      const stages = all(other).map((value, at) => at === index ? state : value);
      const sign = await draw({ stages, verdict: 'yes' });
      expect(classes(sign).slice(0, 5)).toEqual(stages);
      const parts = sign.getAttribute('aria-label')!.replace('Successful. ', '').split(', ');
      expect(parts[index]).toBe(`${['Build', 'Release', 'Run', 'Use', 'Learn'][index]}: ${word}`);
      expect(parts).toHaveLength(5);
    }
  });

  it.each([
    ['yes', 'in in--ok', 'Successful.'],
    ['no', 'in in--warning', 'Misses its target.'],
    ['no-measure', 'in in--none', 'No measure for success.'],
    ['not-measured', 'in in--none', 'The measure of success is not measured.'],
  ] as const)('draws and names the measure of success: %s', async (verdict, shown, text) => {
    const sign = await draw({ stages: all('ok'), verdict });
    expect(classes(sign)[5]).toBe(shown);
    expect(sign.getAttribute('role')).toBe('img');
    expect(sign.getAttribute('aria-label')).toBe(`${text} Build: fine, Release: fine, Run: fine, Use: fine, Learn: fine`);
  });

  it('starts at the top and goes clockwise', async () => {
    const starts = [...(await draw({ stages: all('ok'), verdict: 'yes' })).querySelectorAll('path')].slice(0, 5)
      .map(path => path.getAttribute('d')!.match(/^M([\d.]+) ([\d.]+)/)!.slice(1).map(Number))
      .map(([x, y]) => (Math.atan2(x - 22, 22 - y) * 180 / Math.PI + 360) % 360);
    expect(starts).toEqual([...starts].sort((a, b) => a - b));
    expect(starts[0]).toBeLessThan(10);
  });

  it('keeps the sign and the whole text when the person chose the line with names', async () => {
    TestBed.inject(LoopViewService).set('line');
    const sign = await draw({ stages: all('ok'), verdict: 'no' });
    expect(classes(sign)).toEqual(['in in--warning']);
    expect(sign.getAttribute('aria-label')).toContain('Learn: fine');
    expect(localStorage.getItem(KEY)).toBe('line');
  });
});
