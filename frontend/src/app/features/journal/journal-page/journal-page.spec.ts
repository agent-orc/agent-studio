import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { JournalPage } from '../models/journal.model';
import { JOURNAL_SINCE, journalEntriesFixture, journalPageFixture } from '../testing/journal-fixtures';
import { JournalPageComponent } from './journal-page';
import { JournalStore } from '../state/journal.store';

describe('JournalPageComponent (AGT-5599)', () => {
  let fixture: ComponentFixture<JournalPageComponent>;
  let http: HttpTestingController;
  let root: HTMLElement;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [JournalPageComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(JournalPageComponent);
    root = fixture.nativeElement as HTMLElement;
    fixture.componentRef.setInput('workspace', 'ws-1');
  });
  afterEach(() => http.verify());

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    fixture.detectChanges();
  }

  /** Answers the open read of the list and returns its parameters. */
  async function answer(page: JournalPage | number): Promise<Record<string, string | null>> {
    const read = http.expectOne(request => request.url === '/api/journal');
    if (typeof page === 'number') read.flush({}, { status: page, statusText: 'Refused' });
    else read.flush(page);
    await settle();
    const { params } = read.request;
    return Object.fromEntries(params.keys().map(key => [key, params.get(key)]));
  }

  async function mount(page: JournalPage | number = journalPageFixture(), since: string | null = JOURNAL_SINCE): Promise<Record<string, string | null>> {
    fixture.detectChanges();
    const visit = http.expectOne('/api/journal/visit');
    expect(visit.request.method).toBe('POST');
    visit.flush({ since });
    return answer(page);
  }

  const all = (id: string) => Array.from(root.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const textOf = (element: Element | undefined) => element?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const text = (id: string) => textOf(all(id)[0]);
  const row = (id: string) => all('journal-row').find(element => element.dataset['entry'] === id)!;
  async function open(id: string): Promise<void> {
    row(id).click();
    await settle();
  }

  it('keeps the addressed entry when a previous address answers last', async () => {
    await mount(journalPageFixture([]));
    const store = fixture.debugElement.injector.get(JournalStore);
    const [first, second] = journalEntriesFixture();
    const older = store.open(first.id);
    const newer = store.open(second.id);
    const reads = http.match(request => request.url === '/api/journal/entry');
    reads[1].flush(second);
    await newer;
    expect(store.entry(second.id)).toEqual(second);
    reads[0].flush(first);
    await older;
    expect(store.entry(second.id)).toEqual(second);
  });

  it('lists the entries with picture, sentence and time and opens the newest one', async () => {
    expect(await mount()).toEqual({ workspace: 'ws-1' });
    expect(all('journal-row').map(element => element.dataset['kind'])).toEqual(['changed', 'waits', 'learned', 'changed', 'changed', 'learned', 'changed']);
    const first = row('deploy:d-96');
    expect(first.querySelector('img')?.getAttribute('src')).toContain('after-1440-light.png');
    for (const shown of ['The board shows which card waits for a host', 'A waiting card now names the host it needs.', 'Changed ·', 'Fixture Project']) {
      expect(textOf(first)).toContain(shown);
    }
    expect(row('deploy:d-95').querySelector('img')).toBeNull();
    expect(first.getAttribute('aria-current')).toBe('true');
    expect(text('journal-entry-title')).toBe('The board shows which card waits for a host');
    expect(Array.from(all('journal-steps')[0].querySelectorAll('li')).map(textOf))
      .toEqual(['4Fault', '0Cause', '3Proposal', '2Trial', '5Result', '1Standard']);
    expect(text('journal-steps')).toContain('15 improvements');
    expect(all('journal-more')).toEqual([]);
  });

  it('puts the line "New since your last visit" above the newer entries', async () => {
    await mount();
    expect(text('journal-line-new')).toBe('New since your last visit');
    const order = Array.from(root.querySelectorAll('[data-testid^="journal-line"], [data-testid="journal-row"]'))
      .map(element => element.getAttribute('data-testid'));
    expect(order.slice(0, 5)).toEqual(['journal-line-new', 'journal-row', 'journal-row', 'journal-line-earlier', 'journal-row']);
  });

  it('shows no line on the first visit', async () => {
    await mount(journalPageFixture(), null);
    expect(root.querySelectorAll('[data-testid^="journal-line"]').length).toBe(0);
    expect(all('journal-row').length).toBe(7);
  });

  it('opens a change with its pictures, its other cards and its sources', async () => {
    const page = journalPageFixture();
    await mount(page);
    expect(all('picture-comparison').length).toBe(1);
    expect(all('journal-cards')[0].querySelectorAll('a').length).toBe(2);
    expect(Array.from(all('journal-sources')[0].querySelectorAll('a')).map(link => [textOf(link), link.getAttribute('href')]))
      .toEqual([['Card DEMO-41', '#/tasks/DEMO-41'], ['Deploy Version 4.6', '#/delivery/history']]);
    expect(text('journal-facts')).toContain('Responsible: Release lead');

    const change = page.entries.find(entry => entry.id === 'quick:PROJ-001:DEMO-33')!;
    await open(change.id);
    const localTime = new Date(change.at).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
    expect(textOf(row(change.id))).toMatch(new RegExp(`Changed, then taken back · .*${localTime} · Fixture Project$`));
    expect(text('journal-taken-back')).toBe('Taken back');
    for (const id of ['picture-comparison', 'journal-cards', 'journal-entry-sentence', 'journal-result', 'journal-decide']) expect(all(id), id).toEqual([]);
  });

  it('opens a check with both values as bars, its outcome and the lesson when there is one', async () => {
    await mount();
    await open('improvement:PROJ-001:DEMO-30');
    const bars = Array.from(all('journal-result')[0].querySelectorAll<HTMLElement>('[data-bar]'));
    expect(bars.map(textOf)).toEqual(['Before29 min', 'After18 min']);
    expect(bars.map(bar => bar.querySelector<HTMLElement>('.bar__fill')!.style.width)).toEqual(['100%', expect.stringMatching(/^61\.5/)]);
    expect(text('journal-outcome')).toBe('Better');
    for (const shown of ['Kept as the standard', 'A check builds only the projects that changed.', 'It holds for two weeks.']) {
      expect(text('journal-lesson')).toContain(shown);
    }

    await open('improvement:PROJ-001:DEMO-21');
    expect(text('journal-outcome')).toBe('Worse');
    expect(all('journal-lesson')).toEqual([]);
  });

  it('opens a decision with its whole question and the way to the page that answers it', async () => {
    await mount();
    const waits = row('decision:card|DEMO-52|0');
    expect(textOf(waits)).toContain('second server before the…');
    waits.click();
    await settle();
    expect(text('journal-entry-title')).toBe('Should the websites move to the second server before the holidays or after the yearly backup check?');
    expect(all('journal-decide')[0].getAttribute('href')).toBe('#/decisions');
    expect(waits.getAttribute('aria-current')).toBe('true');
  });

  it('says what is missing without entries', async () => {
    await mount(journalPageFixture([]));
    expect(text('journal-empty')).toContain('Nothing here yet.');
    all('journal-filter-waits')[0].click();
    await settle();
    expect(await answer(journalPageFixture([]))).toEqual({ workspace: 'ws-1', kind: 'waits' });
    expect(text('journal-empty')).toBe('No decision waits for you.');
  });

  it('adds the next page and reads one project from the start', async () => {
    const entries = journalEntriesFixture();
    await mount(journalPageFixture(entries.slice(0, 3), { next: '42_x' }));
    all('journal-more')[0].click();
    await settle();
    expect(await answer({ entries: entries.slice(3), next: null, steps: null, unread: ['milestones'] })).toEqual({ workspace: 'ws-1', before: '42_x' });
    expect(all('journal-row').length).toBe(7);
    expect(all('journal-steps').length).toBe(1);
    expect(text('journal-unread')).toContain('milestones');

    fixture.componentRef.setInput('project', 'Fixture Project');
    await settle();
    expect(await answer(journalPageFixture(entries.slice(0, 1)))).toEqual({ workspace: 'ws-1', project: 'Fixture Project' });
    expect(textOf(row('deploy:d-96'))).not.toContain('Fixture Project');
  });

  it('keeps the entries when older ones fail, and offers a failed list again', async () => {
    await mount(500);
    expect(text('journal-error')).toContain('The journal could not be loaded.');
    all('journal-retry')[0].click();
    await answer(journalPageFixture(journalEntriesFixture().slice(0, 2), { next: '42_x' }));
    expect(all('journal-error')).toEqual([]);
    all('journal-more')[0].click();
    await answer(500);
    expect(all('journal-row').length).toBe(2);
    expect(textOf(all('journal-list')[0])).toContain('Older entries could not be loaded.');
  });

  it('asks nothing in a session that may not open the page', async () => {
    fixture.componentRef.setInput('allowed', false);
    await settle();
    expect(text('journal-not-allowed')).not.toBeNull();
  });
});
