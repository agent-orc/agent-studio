import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { lineShape } from './line-geometry';
import { MobileLineChartComponent } from './mobile-line-chart';

describe('MobileLineChartComponent', () => {
  let fixture: ComponentFixture<MobileLineChartComponent>;
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    fixture = TestBed.createComponent(MobileLineChartComponent);
  });
  afterEach(() => TestBed.resetTestingModule());

  async function draw(series: readonly (number | null)[], target: number | null = null, unit = 'cards'): Promise<HTMLElement> {
    fixture.componentRef.setInput('series', series);
    fixture.componentRef.setInput('labels', series.map((_, index) => `${index + 1} Dec`));
    fixture.componentRef.setInput('unit', unit);
    fixture.componentRef.setInput('target', target);
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }
  const reading = (root: HTMLElement) => root.querySelector('[data-testid="line-chart-reading"]')!.textContent!.replace(/\s+/g, ' ').trim();
  const heights = (series: readonly (number | null)[], target: number | null = null) => lineShape(series, target)!.points.map(point => point.y);

  it('draws a flat series as a level line in the middle', async () => {
    const root = await draw([5, 5, 5]);
    expect(heights([5, 5, 5])).toEqual([50, 50, 50]);
    expect(heights([0, 0])).toEqual([50, 50]);
    expect(root.querySelectorAll('[data-testid="line-chart-line"]')).toHaveLength(1);
    expect(root.querySelector('[data-testid="line-chart-goal"]')).toBeNull();
  });

  it('keeps a small change small: the height covers a fifth of the value', () => {
    const [before, after] = heights([100, 99]);
    expect(after - before).toBeCloseTo(92 / 20, 1);
    const [low, high] = heights([10, 100]);
    expect(low - high).toBeCloseTo(92, 1);
  });

  it('shows one value and no value without a line', async () => {
    let root = await draw([12], 20);
    expect(reading(root)).toBe('12 week to 1 Dec Target 20');
    expect(root.querySelector('svg')).toBeNull();
    expect(root.querySelector('button')).toBeNull();
    root = await draw([null]);
    expect(reading(root)).toBe('Not measured week to 1 Dec');
    expect(root.querySelector('svg')).toBeNull();
  });

  it.each([[300, 'above'], [1, 'below']])('keeps a target of %s, %s all values, inside the drawing', async (target, side) => {
    const root = await draw([200, 210, 212], target);
    const goal = Number(root.querySelector('[data-testid="line-chart-goal"]')!.getAttribute('d')!.match(/^M0 ([\d.]+)H100$/)![1]);
    const line = heights([200, 210, 212], target);
    for (const y of [goal, ...line]) {
      expect(y).toBeGreaterThanOrEqual(4);
      expect(y).toBeLessThanOrEqual(96);
    }
    expect(line.every(y => side === 'above' ? y > goal : y < goal)).toBe(true);
  });

  it('shows the value and the week of a tapped point, and the newest one at first', async () => {
    const root = await draw([60, null, 70, 71], null, 'percent');
    expect(reading(root)).toBe('71 % week to 4 Dec');
    const weeks = [...root.querySelectorAll<HTMLButtonElement>('[data-testid="line-chart-week"]')];
    expect(weeks.map(week => week.getAttribute('aria-label'))).toEqual([
      'Week to 1 Dec: 60 %', 'Week to 2 Dec: Not measured', 'Week to 3 Dec: 70 %', 'Week to 4 Dec: 71 %',
    ]);
    weeks[0].click();
    await fixture.whenStable();
    expect(reading(root)).toBe('60 % week to 1 Dec');
    expect(weeks[0].getAttribute('aria-pressed')).toBe('true');
    expect(weeks[3].getAttribute('aria-pressed')).toBe('false');
    weeks[1].click();
    await fixture.whenStable();
    expect(reading(root)).toBe('Not measured week to 2 Dec');
    expect(root.querySelector('i')).toBeNull();
  });

  it('names days and a limit', async () => {
    fixture.componentRef.setInput('step', 'day');
    fixture.componentRef.setInput('limit', true);
    const root = await draw([33, 34], 90, 'percent');
    expect(reading(root)).toBe('34 % 2 Dec Target under 90 %');
    expect(root.querySelector('[role="group"]')!.getAttribute('aria-label')).toBe('The value of each day');
    expect(root.querySelector('button')!.getAttribute('aria-label')).toBe('1 Dec: 33 %');
  });

  it('leaves a gap for a week without a value and draws a lonely value as a dot', () => {
    expect(lineShape([1, null, 1, 1])!.path).toMatch(/^M12\.5 50L12\.5 50M62\.5 50L87\.5 50$/);
  });
});
