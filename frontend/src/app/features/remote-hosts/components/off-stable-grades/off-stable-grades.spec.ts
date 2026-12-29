import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it, vi } from 'vitest';
import { OffStableGradesComponent, type OffStableGradedCard } from './off-stable-grades';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';

const URL = '/api/v1/management/host-releases/off-stable-grades';
const CARD: OffStableGradedCard = {
  taskKey: 'BH3-1', id: 'BH3-1', projectName: 'Batch', title: 'Header calm-down',
  lane: '5-human-review', attemptId: 'review_bh3', gradedAt: '2026-11-05T22:15:17Z',
  workerReleaseId: '20261105T1059Z-review-b9a3a90d6895',
  notice: 'graded by release 20261105T1059Z-review-b9a3a90d6895 (commit b9a3a90), which differs from Stable 0.9.5 (38b28d1)',
};

async function mount(reply: OffStableGradedCard[] | 'error') {
  const open = vi.fn();
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [OffStableGradesComponent],
    providers: [
      provideZonelessChangeDetection(),
      provideHttpClient(),
      provideHttpClientTesting(),
      { provide: TaskReferenceNavigationService, useValue: { openReferenceOrNotify: open } },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(OffStableGradesComponent);
  const http = TestBed.inject(HttpTestingController);
  fixture.detectChanges();
  const request = http.expectOne(URL);
  if (reply === 'error') request.flush(null, { status: 500, statusText: 'Failed' });
  else request.flush(reply);
  fixture.detectChanges();
  http.verify();
  const host = fixture.nativeElement as HTMLElement;
  const click = (testId: string) => {
    host.querySelector<HTMLButtonElement>(`[data-testid="${testId}"]`)!.click();
    fixture.detectChanges();
  };
  return { host, open, click, fixture, http };
}

const rowKeys = (host: HTMLElement) => [...host.querySelectorAll<HTMLElement>('[data-testid="off-stable-grade-row"]')]
  .map(row => row.dataset['taskKey']);

describe('OffStableGradesComponent (AGT-3845)', () => {
  it('lists each card a non-Stable review role graded, with a link to the card', async () => {
    const { host, open, click } = await mount([CARD]);
    click('off-stable-grades-toggle');
    expect(host.querySelector('[data-testid="off-stable-grades-toggle"]')?.textContent?.trim()).toMatch(/1$/);
    const row = host.querySelector('[data-testid="off-stable-grade-row"]')!;
    expect(row.getAttribute('data-task-key')).toBe('BH3-1');
    expect(row.querySelector('[data-testid="off-stable-grade-notice-text"]')?.textContent).toContain('differs from Stable 0.9.5');
    const link = row.querySelector<HTMLAnchorElement>('[data-testid="off-stable-grade-card"]')!;
    expect(link.getAttribute('href')).toBe('#/tasks/BH3-1');
    link.click();
    expect(open).toHaveBeenCalledWith('BH3-1');
  });

  it('renders nothing when no card was graded off Stable or the read failed', async () => {
    for (const reply of [[], 'error'] as const) {
      const { host } = await mount(reply === 'error' ? 'error' : [...reply]);
      expect(host.querySelector('[data-testid="off-stable-grades"]')).toBeNull();
    }
  });

  it('stays folded and names the number of cards on its closed line (AGT-5680)', async () => {
    const { host, click } = await mount([CARD, { ...CARD, taskKey: 'BH3-2', lane: '6-completed' }]);
    const toggle = host.querySelector('[data-testid="off-stable-grades-toggle"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(toggle.textContent).toContain('Graded outside Stable');
    expect(toggle.textContent?.trim()).toMatch(/2$/);
    expect(rowKeys(host)).toEqual([]);
    click('off-stable-grades-toggle');
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(rowKeys(host)).toEqual(['BH3-1']);
    click('off-stable-grades-toggle');
    expect(rowKeys(host)).toEqual([]);
  });

  it('lists 20 cards at a time that are not accepted or archived, newest grade first, and counts the others (AGT-5680)', async () => {
    const lanes = ['5-human-review', '6-completed', '5e-escalated', '7-archive'];
    // 90 cards in the server's order, newest grade first: 45 can still be reviewed again.
    const cards = Array.from({ length: 90 }, (_, index) => ({ ...CARD, taskKey: `BH3-${index}`, lane: lanes[index % 4],
      gradedAt: new Date(Date.parse(CARD.gradedAt!) - index * 60_000).toISOString() }));
    const open = cards.filter((_, index) => index % 2 === 0).map(card => card.taskKey);
    const { host, click } = await mount(cards);
    const more = () => host.querySelector('[data-testid="off-stable-grades-more"]')?.textContent?.trim();
    click('off-stable-grades-toggle');
    expect(rowKeys(host)).toEqual(open.slice(0, 20));
    expect(host.querySelector('[data-testid="off-stable-grades-settled"]')?.textContent?.trim())
      .toBe('45 accepted or archived cards are not listed.');
    expect(more()).toBe('Show 20 more');
    click('off-stable-grades-more');
    expect(rowKeys(host)).toEqual(open.slice(0, 40));
    expect(more()).toBe('Show 5 more');
    click('off-stable-grades-more');
    expect(rowKeys(host)).toEqual(open);
    expect(more()).toBeUndefined();
  });

  it('returns to the first page after folding and after a new response', async () => {
    const cards = Array.from({ length: 42 }, (_, index) => ({ ...CARD, taskKey: `review-${index}` }));
    const { host, click, fixture, http } = await mount(cards);
    click('off-stable-grades-toggle');
    click('off-stable-grades-more');
    expect(rowKeys(host)).toHaveLength(40);
    click('off-stable-grades-toggle');
    click('off-stable-grades-toggle');
    expect(rowKeys(host)).toHaveLength(20);

    click('off-stable-grades-more');
    fixture.componentRef.setInput('reloadToken', 1);
    fixture.detectChanges();
    const refreshed = [...cards].reverse();
    http.expectOne(URL).flush(refreshed);
    fixture.detectChanges();
    expect(rowKeys(host)).toEqual(refreshed.slice(0, 20).map(card => card.taskKey));
    http.verify();
  });

  it('shows only the count when every card is accepted (AGT-5680)', async () => {
    const { host, click } = await mount([{ ...CARD, lane: '6-completed' }]);
    click('off-stable-grades-toggle');
    expect(rowKeys(host)).toEqual([]);
    expect(host.querySelector('[data-testid="off-stable-grades-settled"]')?.textContent?.trim())
      .toBe('1 accepted or archived card is not listed.');
  });
});
