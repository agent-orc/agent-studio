import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { exampleJournal } from '../testing/goal-page.fixture';
import { GoalJournalComponent } from './goal-journal';

const JOURNAL_URL = '/api/projects/PROJ-002/goals/MEMO-G10/journal';

describe('GoalJournalComponent', () => {
  let controller: HttpTestingController | null = null;

  async function setup() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(GoalJournalComponent);
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    fixture.componentRef.setInput('goalKey', 'MEMO-G10');
    fixture.detectChanges();
    controller = TestBed.inject(HttpTestingController);
    return { fixture, http: controller, host: fixture.nativeElement as HTMLElement };
  }

  const page = (http: HttpTestingController): TestRequest => http.expectOne(request => request.url === JOURNAL_URL);
  const rows = (host: HTMLElement) => [...host.querySelectorAll('[data-testid^="goal-journal-entry-"]')];
  const byId = (host: HTMLElement, id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);

  afterEach(() => { controller?.verify(); controller = null; });

  it('reads the first page of 50 newest first and pages with Load older', async () => {
    const { fixture, http, host } = await setup();
    const first = page(http);
    expect(first.request.params.get('limit')).toBe('50');
    expect(first.request.params.has('before')).toBe(false);
    const firstEntries = exampleJournal(50);
    first.flush({ entries: firstEntries, nextBefore: `${firstEntries[49].at}|${firstEntries[49].id}` });
    await fixture.whenStable();
    expect(rows(host)).toHaveLength(50);
    expect(rows(host)[0].getAttribute('data-testid')).toBe('goal-journal-entry-team-lead-report:0');

    byId(host, 'goal-journal-older')!.click();
    const older = page(http);
    expect(older.request.params.get('before')).toBe(`${firstEntries[49].at}|${firstEntries[49].id}`);
    expect(older.request.params.get('limit')).toBe('50');
    older.flush({ entries: exampleJournal(5, undefined, 50), nextBefore: null });
    await fixture.whenStable();
    expect(rows(host)).toHaveLength(55);
    expect(byId(host, 'goal-journal-older')).toBeNull();
    expect(byId(host, 'goal-journal-end')?.textContent).toContain('Start of the journal.');
  });

  it('filters the loaded entries by kind with the segmented control', async () => {
    const { fixture, http, host } = await setup();
    page(http).flush({ entries: exampleJournal(10), nextBefore: null });
    await fixture.whenStable();
    const filters = [...host.querySelectorAll<HTMLButtonElement>('[role="group"][aria-label="Journal kind"] button')].map(button => button.textContent?.trim());
    expect(filters).toEqual(['All', 'Reports', 'Decisions', 'Milestones']);

    for (const [testId, kind] of [['goal-journal-filter-reports', 'team-lead-report'], ['goal-journal-filter-decisions', 'decision'],
      ['goal-journal-filter-milestones', 'milestone']] as const) {
      byId(host, testId)!.click();
      await fixture.whenStable();
      expect(rows(host)).toHaveLength(2);
      expect(rows(host).every(row => row.getAttribute('data-kind') === kind)).toBe(true);
      expect(byId(host, testId)!.getAttribute('aria-pressed')).toBe('true');
    }
    expect(byId(host, 'goal-journal-count')?.textContent).toContain('2 of 10 loaded entries');
    byId(host, 'goal-journal-filter-all')!.click();
    await fixture.whenStable();
    expect(rows(host)).toHaveLength(10);
  });

  it('names a report author by label and lists refs', async () => {
    const { fixture, http, host } = await setup();
    page(http).flush({ entries: exampleJournal(2), nextBefore: null });
    await fixture.whenStable();
    const report = byId(host, 'goal-journal-entry-team-lead-report:0')!;
    expect(report.textContent).toContain('Report');
    expect(report.textContent).toContain('Hosting lead');
    expect(byId(host, 'goal-journal-entry-decision:1')!.textContent).toContain('DR-17');
  });

  it('says when a filter matches none of the loaded entries and keeps Load older', async () => {
    const { fixture, http, host } = await setup();
    page(http).flush({ entries: exampleJournal(1), nextBefore: 'cursor' });
    await fixture.whenStable();
    byId(host, 'goal-journal-filter-decisions')!.click();
    await fixture.whenStable();
    expect(byId(host, 'goal-journal-empty')?.textContent).toContain('No decisions among the loaded entries.');
    expect(byId(host, 'goal-journal-older')).not.toBeNull();
  });

  it('keeps the loaded entries when an older page fails and does not duplicate a retried page', async () => {
    const { fixture, http, host } = await setup();
    const entries = exampleJournal(3);
    page(http).flush({ entries, nextBefore: 'cursor-1' });
    await fixture.whenStable();
    byId(host, 'goal-journal-older')!.click();
    page(http).flush({}, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(rows(host)).toHaveLength(3);
    expect(byId(host, 'goal-journal-older-error')?.textContent).toContain('Older entries could not be loaded.');
    byId(host, 'goal-journal-older')!.click();
    page(http).flush({ entries: [entries[2], ...exampleJournal(2, undefined, 3)], nextBefore: null });
    await fixture.whenStable();
    expect(rows(host)).toHaveLength(5);
  });

  it('reads the first page again when the goal revision changes', async () => {
    const { fixture, http, host } = await setup();
    page(http).flush({ entries: exampleJournal(3), nextBefore: 'cursor' });
    await fixture.whenStable();
    fixture.componentRef.setInput('revision', 'r8');
    await fixture.whenStable();
    const again = page(http);
    expect(again.request.params.has('before')).toBe(false);
    again.flush({ entries: exampleJournal(4), nextBefore: null });
    await fixture.whenStable();
    expect(rows(host)).toHaveLength(4);
  });

  it('shows an empty journal and a load failure with reload', async () => {
    const { fixture, http, host } = await setup();
    page(http).flush({}, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(byId(host, 'goal-journal-error')?.textContent).toContain('The journal could not be loaded.');
    byId(host, 'goal-journal-error')!.querySelector('button')!.click();
    page(http).flush({ entries: [], nextBefore: null });
    await fixture.whenStable();
    expect(byId(host, 'goal-journal-empty')?.textContent).toContain('The journal has no entries yet.');
  });
});
