import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { JOURNAL_SINCE, journalEntriesFixture, journalPageFixture } from '../../../journal/testing/journal-fixtures';
import { MobileRouteService } from '../../services/mobile-route.service';
import { MobileJournalPageComponent } from './journal';

const DECISION = 'decision:card|DEMO-52|0';

describe('MobileJournalPageComponent (AGT-5599)', () => {
  const originalHash = window.location.hash;
  let fixture: ComponentFixture<MobileJournalPageComponent>;
  let http: HttpTestingController;
  let root: HTMLElement;

  function mount(hash: string): void {
    window.history.replaceState(null, '', hash);
    TestBed.configureTestingModule({
      imports: [MobileJournalPageComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(MobileJournalPageComponent);
    root = fixture.nativeElement as HTMLElement;
    fixture.detectChanges();
    http.expectOne('/api/journal/visit').flush({ since: JOURNAL_SINCE });
  }
  async function settle(): Promise<void> {
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    fixture.detectChanges();
  }
  const list = () => http.expectOne(request => request.url === '/api/journal');
  const single = () => http.expectOne(request => request.url === '/api/journal/entry');
  const all = (id: string) => Array.from(root.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const text = (id: string) => all(id)[0]?.textContent?.replace(/\s+/g, ' ').trim();

  afterEach(() => {
    window.history.replaceState(null, '', window.location.pathname + originalHash);
  });

  it('shows the list with the line, and one entry on its own screen', async () => {
    mount('#/m/journal');
    list().flush(journalPageFixture());
    await settle();
    expect(all('journal-row').length).toBe(7);
    expect(text('journal-line-new')).toBe('New since your last visit');
    expect(all('journal-entry')).toEqual([]);

    all('journal-row')[1].querySelector('a')!.click();
    await settle();
    expect(TestBed.inject(MobileRouteService).subPath()).toEqual([DECISION]);
    expect(all('journal-row')).toEqual([]);
    expect(text('mobile-page-title')).toContain('or after the yearly backup check?');
    expect(all('journal-decide').map(link => link.getAttribute('href'))).toEqual(['#/m/decide/card%7CDEMO-52%7C0']);
    http.expectNone(request => request.url === '/api/journal/entry');
  });

  it('reads an entry that only the address names, and says when it is gone', async () => {
    mount('#/m/journal/' + encodeURIComponent(DECISION));
    list().flush(journalPageFixture([]));
    const read = single();
    expect(read.request.params.get('id')).toBe(DECISION);
    read.flush(journalEntriesFixture()[1]);
    await settle();
    expect(all('journal-entry').length).toBe(1);

    TestBed.inject(MobileRouteService).open('journal', ['deploy:gone']);
    await settle();
    single().flush({}, { status: 404, statusText: 'Not found' });
    await settle();
    expect(text('mobile-state-empty')).toContain('This entry is no longer in the journal.');
  });

  it('offers a failed list again and says when nothing is there', async () => {
    mount('#/m/journal');
    list().flush({}, { status: 500, statusText: 'Failed' });
    await settle();
    all('mobile-state-retry')[0].click();
    list().flush(journalPageFixture([]));
    await settle();
    expect(text('mobile-state-empty')).toContain('Nothing here yet.');
  });
});
