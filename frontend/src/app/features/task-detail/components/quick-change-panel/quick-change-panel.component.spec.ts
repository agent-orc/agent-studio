import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import { QuickChangePanelComponent, type QuickChange } from './quick-change-panel.component';

const URL = '/api/projects/demo/deploy/quick-changes/QC-1';
const START = '2026-12-28T10:00:00Z';

function change(state: QuickChange['state'], more: Partial<QuickChange> = {}): QuickChange {
  return { state, states: [{ state: 'prepared', atUtc: START }], ...more };
}

describe('QuickChangePanelComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-28T10:02:05Z'));
    TestBed.configureTestingModule({
      imports: [QuickChangePanelComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  function render(quick: TaskInfo['quick'] = { target: 'beta', at: START, by: 'owner' }) {
    const fixture = TestBed.createComponent(QuickChangePanelComponent);
    fixture.componentRef.setInput('task', { id: 'id-1', key: 'QC-1', projectName: 'demo', state: '4-auto-review', quick } as TaskInfo);
    fixture.detectChanges();
    const element: HTMLElement = fixture.nativeElement;
    const text = (id: string) => element.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();
    const answer = (value: QuickChange | null) => {
      http.expectOne(URL).flush(value);
      fixture.detectChanges();
    };
    return { fixture, element, text, answer };
  }

  it('asks nothing for a card without the quick mark', () => {
    const { element } = render(null);
    vi.advanceTimersByTime(20_000);
    http.expectNone(() => true);
    expect(element.querySelector('section')).toBeNull();
  });

  it('shows the running check with its time and follows it until it passed', () => {
    const { fixture, element, text, answer } = render();
    answer(null);
    expect(element.querySelector('section')).toBeNull();
    vi.advanceTimersByTime(5_000);
    answer(change('checking'));
    expect(text('quick-change-state')).toBe('Short check is running');
    expect(text('quick-change-time')).toBe('Started 2m 10s ago');

    vi.advanceTimersByTime(5_000);
    answer(change('check-green', { check: { pictures: [{ name: 'board-1440.png', width: 1440 }, { name: 'board-390.png', width: 390 }] } }));
    expect(text('quick-change-state')).toBe('Short check passed');
    const pictures = [...element.querySelectorAll<HTMLElement>('[data-testid="quick-change-pictures"] li')];
    expect(pictures.map(item => item.querySelector('img')?.getAttribute('src')))
      .toEqual([`${URL}/pictures/board-1440.png`, `${URL}/pictures/board-390.png`]);
    expect(pictures[0].textContent).toContain('1440 px');
    expect(pictures[1].textContent).toContain('390 px');

    vi.advanceTimersByTime(5_000);
    answer(change('check-red'));
    vi.advanceTimersByTime(15_000);
    fixture.detectChanges();
    http.expectNone(URL);
    expect(text('quick-change-time')).toBe('Started 2m 35s ago');
  });

  it('follows a change of Studio itself to Master, shows what it waits for and shows no link', () => {
    const { fixture, element, text, answer } = render({ target: 'master', at: START, by: 'owner' });
    answer(change('check-green', { target: 'master', reason: 'A deploy is running.' }));
    expect(text('quick-change-reason')).toBe('A deploy is running.');
    vi.advanceTimersByTime(5_000);
    const live = { atUtc: '2026-12-28T10:02:00Z', address: null };
    answer(change('live', { target: 'master', live }));
    expect(text('quick-change-state')).toMatch(/^Live in Master since 12\/2\d \d\d:02 [AP]M, tests are still running$/);
    expect(element.querySelector('[data-testid="quick-change-link"]')).toBeNull();
    vi.advanceTimersByTime(5_000);
    answer(change('tested', { target: 'master', live, waitForBeta: false }));
    expect(text('quick-change-state')).toBe('Live in Master, all tests passed');
    // Studio itself has no Beta to wait for.
    vi.advanceTimersByTime(20_000);
    fixture.detectChanges();
    http.expectNone(URL);
  });

  it('keeps the Master wait reason through a retry and removes it when the switch succeeds', () => {
    const { element, text, answer } = render({ target: 'master', at: START, by: 'owner' });
    const reason = 'Wait until the active deployment in Master has finished.';
    const waiting = () => change('check-green', {
      target: 'master', reason, check: { pictures: [{ name: 'board-390.png', width: 390 }] },
    });
    answer(waiting());
    const caption = element.querySelector('[data-testid="quick-change-caption"]');
    expect(caption).not.toBeNull();
    expect(text('quick-change-state')).toBe('Short check passed');
    expect(text('quick-change-reason')).toBe(reason);
    vi.advanceTimersByTime(5_000);
    answer(waiting());
    expect(element.querySelector('[data-testid="quick-change-caption"]')).toBe(caption);
    expect(text('quick-change-reason')).toBe(reason);
    vi.advanceTimersByTime(5_000);
    answer(change('live', { target: 'master', reason: null, live: { atUtc: START, address: 'https://www.example/' } }));
    expect(text('quick-change-reason')).toBeUndefined();
  });

  it('stops asking when a tested Master has a link but no Beta to wait for', () => {
    const { answer } = render({ target: 'master', at: START, by: 'owner' });
    answer(change('tested', { target: 'master', live: { atUtc: START, address: 'https://www.example/' }, waitForBeta: false }));
    vi.advanceTimersByTime(20_000);
    http.expectNone(URL);
  });

  it('names Master for a change that went there and follows it until Beta has it too', () => {
    const { fixture, element, text, answer } = render({ target: 'master', at: START, by: 'owner' });
    answer(change('check-green', { target: 'master' }));
    vi.advanceTimersByTime(5_000);
    const live = { atUtc: '2026-12-28T10:02:00Z', address: 'https://www.example/' };
    answer(change('live', { target: 'master', live }));
    expect(text('quick-change-state')).toMatch(/^Live in Master since 12\/2\d \d\d:02 [AP]M, tests are still running$/);
    const link = element.querySelector<HTMLAnchorElement>('[data-testid="quick-change-link"]');
    expect([link?.href, link?.textContent]).toEqual(['https://www.example/', 'Open Master']);
    vi.advanceTimersByTime(5_000);
    answer(change('tested', { target: 'master', live, inBeta: null, waitForBeta: true }));
    expect(text('quick-change-state')).toBe('Live in Master, all tests passed');
    expect(text('quick-change-in-beta')).toBeUndefined();

    vi.advanceTimersByTime(5_000);
    answer(change('tested', { target: 'master', live, inBeta: { atUtc: '2026-12-28T10:03:00Z' } }));
    expect(text('quick-change-in-beta')).toMatch(/^In Beta since 12\/2\d \d\d:03 [AP]M$/);
    vi.advanceTimersByTime(20_000);
    fixture.detectChanges();
    http.expectNone(URL);
  });

  it('follows a passed check to Beta and shows the switch, the finished tests and the link', () => {
    const { fixture, element, text, answer } = render();
    answer(change('check-green', { target: 'beta' }));
    expect(element.querySelector('[data-testid="quick-change-link"]')).toBeNull();

    vi.advanceTimersByTime(5_000);
    const live = { atUtc: '2026-12-28T10:02:00Z', address: 'https://beta.example/' };
    answer(change('live', { target: 'beta', live }));
    expect(text('quick-change-state')).toMatch(/^Live in Beta since 12\/2\d \d\d:02 [AP]M, tests are still running$/);
    const link = element.querySelector<HTMLAnchorElement>('[data-testid="quick-change-link"]');
    expect(link?.href).toBe('https://beta.example/');
    expect(link?.textContent).toBe('Open Beta');

    vi.advanceTimersByTime(5_000);
    answer(change('tested', { target: 'beta', live }));
    expect(text('quick-change-state')).toBe('Live in Beta, all tests passed');
    vi.advanceTimersByTime(20_000);
    fixture.detectChanges();
    http.expectNone(URL);
  });

  it('shows why a change waits and follows it until it starts', () => {
    const { text, answer } = render();
    const waiting = { state: 'waiting' as const, atUtc: '2026-12-28T09:00:00Z' };
    answer({ state: 'waiting', reason: 'Beta would be 89 % sure. The next full check comes first.', states: [waiting] });
    expect(text('quick-change-state')).toBe('Quick change is waiting');
    expect(text('quick-change-reason')).toBe('Beta would be 89 % sure. The next full check comes first.');
    expect(text('quick-change-time')).toBeUndefined();

    vi.advanceTimersByTime(5_000);
    answer(change('prepared', { states: [waiting, { state: 'prepared', atUtc: START }] }));
    expect(text('quick-change-state')).toBe('Quick change prepared');
    expect(text('quick-change-time')).toBe('Started 2m 10s ago');
  });

  it('says once why a change was taken back and keeps the link', () => {
    const { element, text, answer } = render();
    answer(change('taken-back', {
      target: 'beta', reason: 'The build and test gate of this card is red.',
      live: { atUtc: '2026-12-28T10:02:00Z', address: 'https://beta.example/' },
    }));
    expect(text('quick-change-state')).toBe('Taken back: The build and test gate of this card is red.');
    expect(text('quick-change-reason')).toBeUndefined();
    expect(element.querySelector('[data-testid="quick-change-link"]')).not.toBeNull();
    vi.advanceTimersByTime(20_000);
    http.expectNone(URL);
  });

  it('shows the failed step, its reason and the pictures the check still left', () => {
    const { element, text, answer } = render();
    answer(change('check-red', {
      reason: 'The step "pages" of the short check failed.',
      check: { failedStep: 'pages', pictures: [{ name: 'board-390.png', width: 390 }] },
    }));
    expect(text('quick-change-state')).toBe('Short check failed. The card continues as a normal card.');
    expect(text('quick-change-failed-step')).toBe('Failed step: pages');
    expect(text('quick-change-reason')).toBe('The step "pages" of the short check failed.');
    expect(element.querySelectorAll('img').length).toBe(1);
  });

  it('keeps the last state when a read fails and never shows the change of another card', () => {
    const { fixture, element, text, answer } = render();
    answer(change('checking'));
    vi.advanceTimersByTime(5_000);
    http.expectOne(URL).flush('down', { status: 502, statusText: 'Bad Gateway' });
    fixture.detectChanges();
    expect(text('quick-change-state')).toBe('Short check is running');

    vi.advanceTimersByTime(5_000);
    const late = http.expectOne(URL);
    fixture.componentRef.setInput('task', { id: 'id-2', key: 'QC-2', projectName: 'demo', state: '4-auto-review',
      quick: { target: 'beta', at: START, by: 'owner' } } as TaskInfo);
    fixture.detectChanges();
    late.flush(change('check-green'));
    fixture.detectChanges();
    expect(element.querySelector('section')).toBeNull();
    http.expectOne('/api/projects/demo/deploy/quick-changes/QC-2').flush(null);
  });
});
