import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import type { QuickChangeFigureView } from '../../state/quick-change-figure.model';
import {
  quickChangeEstimateFixture, quickChangeFigureFixture, quickChangeShortEstimateFixture, quickChangeShortPeriodFixture,
} from '../../testing/quick-change-figure-fixtures';
import { ProjectQuickChangeFigureComponent } from './project-quick-change-figure';

const VIEW = '/api/projects/Website/deploy/quick-changes/figure';

function render(answer: QuickChangeFigureView | unknown[], status = 200) {
  TestBed.configureTestingModule({
    imports: [ProjectQuickChangeFigureComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(ProjectQuickChangeFigureComponent);
  fixture.componentRef.setInput('project', 'Website');
  fixture.componentRef.setInput('now', 1);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  const show = (value: QuickChangeFigureView | unknown[], code = 200) => {
    http.expectOne(VIEW).flush(value, { status: code, statusText: 'Answer' });
    fixture.detectChanges();
  };
  show(answer, status);
  const text = (id: string) => (fixture.nativeElement as HTMLElement).querySelector(`[data-testid="${id}"]`)
    ?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  return { fixture, show, text };
}

describe('ProjectQuickChangeFigureComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('shows the figure, the open changes and the last full check, and reads them again with the clock', () => {
    const { fixture, show, text } = render(quickChangeFigureFixture());
    expect(text('quick-figure-target')).toBe('97 % sure Meets the goal 3 open changes');
    expect(text('quick-figure-limits')).toBe('Goal 95 %. A change waits when the figure would be below 90 %');
    expect(text('quick-figure-check')).toMatch(/^19 Oct 2026, \d\d:15$/);
    expect(text('quick-figure-rate')).toBe('0.9 %. 6 of 640 changes in the last 60 days had a fault');
    expect(text('quick-figure')).not.toContain('estimate');
    expect(text('quick-figure-basis')).toBeNull();

    fixture.componentRef.setInput('now', 2);
    fixture.detectChanges();
    expect(text('quick-figure-target')).toContain('97 %');
    show(quickChangeFigureFixture({ targets: [{ target: 'beta', name: 'Beta', percent: 94, open: 6, waiting: 0 }] }));
    expect(text('quick-figure-target')).toBe('94 % sure Below the goal 6 open changes');
  });

  it('marks an estimate and says that a change waits', () => {
    const { text } = render(quickChangeEstimateFixture());
    expect(text('quick-figure-target')).toBe('90 % sure estimate Waits for the full check 5 open changes, 1 waits');
    expect(text('quick-figure-rate')).toBe('2 %. An estimate until 200 changes of the last 60 days have a full check; now 48');
  });

  it('names the period next to the figure when the kept test runs cover less than 60 days', () => {
    const { fixture, show, text } = render(quickChangeShortPeriodFixture());
    expect(text('quick-figure-target')).toBe('97 % sure test runs of 23 days Meets the goal 3 open changes');
    expect(text('quick-figure-rate')).toBe('1 %. 3 of 300 changes in the last 23 days had a fault');

    fixture.componentRef.setInput('now', 2);
    fixture.detectChanges();
    show(quickChangeFigureFixture({ rate: { percent: 1, changes: 300, faults: 3, estimate: false, coveredDays: 1 } }));
    expect(text('quick-figure-basis')).toBe('test runs of 1 day');
    expect(text('quick-figure-rate')).toBe('1 %. 3 of 300 changes in the last day had a fault');
  });

  it('names the covered period of an estimate next to the figure and in the fault rate', () => {
    const { text } = render(quickChangeShortEstimateFixture());
    expect(text('quick-figure-target')).toBe('94 % sure estimate, test runs of 12 days Below the goal 3 open changes');
    expect(text('quick-figure-rate')).toBe('2 %. An estimate until 200 changes of the last 12 days have a full check; now 48');
  });

  it('shows a target without an open change and without a full check', () => {
    const { text } = render(quickChangeFigureFixture({
      lastFullCheckAtUtc: null, targets: [{ target: 'beta', name: 'Beta', percent: 100, open: 0, waiting: 0 }],
    }));
    expect(text('quick-figure-target')).toBe('100 % sure Meets the goal No open change');
    expect(text('quick-figure-check')).toBe('No full check yet');
  });

  it('gives no percentage before the changes are counted', () => {
    const { text } = render(quickChangeFigureFixture({
      rate: null, targets: [{ target: 'master', name: 'Master', percent: null, open: 1, waiting: 0 }],
    }));
    expect(text('quick-figure-target')).toBe('Not counted yet 1 open change');
    expect(text('quick-figure-rate')).toBeNull();
  });

  it.each([
    ['a project without quick changes', quickChangeFigureFixture({ targets: [] }), 200],
    ['an older server', [], 404],
    ['an answer that is no figure', [], 200],
  ] as const)('shows nothing for %s', (_, answer, status) => {
    const { text } = render(answer as QuickChangeFigureView, status);
    expect(text('quick-figure')).toBeNull();
    expect(text('quick-figure-notice')).toBeNull();
  });

  it('says when the figure could not be loaded', () => {
    expect(render([], 500).text('quick-figure-notice')).toContain('Quick changes: ');
  });
});
