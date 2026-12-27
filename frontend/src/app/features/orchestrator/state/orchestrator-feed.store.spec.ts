import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ensureBrowserStorage } from '../../../../testing/browser-storage';
import { OrchestratorFeedStore } from './orchestrator-feed.store';

ensureBrowserStorage();

describe('OrchestratorFeedStore', () => {
  const seenKey = 'atp.orchestrator-feed.alerts-seen-at';

  beforeEach(() => {
    localStorage.removeItem(seenKey);
    TestBed.configureTestingModule({
      providers: [OrchestratorFeedStore, provideHttpClient(), provideHttpClientTesting()],
    });
  });

  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    TestBed.resetTestingModule();
    localStorage.removeItem(seenKey);
  });

  it('baselines historical alerts, then counts only alerts that arrive later', () => {
    const store = TestBed.inject(OrchestratorFeedStore);
    const http = TestBed.inject(HttpTestingController);
    store.refresh();
    http.expectOne(request => request.url.includes('/api/watcher/stalls')).flush({ count: 1, cases: [{ id: 'WCH-1', project: '_workspace', subject: 'host:kori', severity: 'critical', affectedCards: [] }] });
    expect(store.openStallCount()).toBe(1);
    http.expectOne(request => request.url.includes('/api/runner/orchestrator-feed')).flush({
      entries: [{ ts: '2026-07-30T08:00:00Z', kind: 'alert', topic: 'gate', summary: 'Historical alert' }],
    });
    expect(store.freshAlertCount()).toBe(0);

    store.refresh(true);
    http.expectOne(request => request.url.includes('/api/watcher/stalls')).flush({ count: 0, cases: [] });
    expect(store.openStallCount()).toBe(0);
    http.expectOne(request => request.url.includes('/api/runner/orchestrator-feed')).flush({
      entries: [
        { ts: '2026-07-30T08:05:00Z', kind: 'alert', topic: 'gate', summary: 'Fresh alert' },
        { ts: '2026-07-30T08:04:00Z', kind: 'decision', topic: 'route', summary: 'Routine decision' },
        { ts: '2026-07-30T08:00:00Z', kind: 'alert', topic: 'gate', summary: 'Historical alert' },
      ],
    });
    expect(store.freshAlertCount()).toBe(1);

    store.markAlertsSeen();
    expect(store.freshAlertCount()).toBe(0);
  });

  it('polls lane stalls on the board and resumes the feed immediately when leaving it', () => {
    vi.useFakeTimers();
    const store = TestBed.inject(OrchestratorFeedStore);
    const http = TestBed.inject(HttpTestingController);
    const stalls = (request: { url: string }) => request.url === '/api/watcher/stalls';
    const feed = (request: { url: string }) => request.url === '/api/runner/orchestrator-feed';
    try {
      store.start(false);
      http.expectOne(stalls).flush({ cases: [] });
      vi.advanceTimersByTime(10_000);
      http.expectOne(stalls).flush({ cases: [] });
      http.expectNone(feed);
      store.start(true);
      http.expectOne(feed).flush({ entries: [] });
      store.start(false);
      vi.advanceTimersByTime(10_000);
      http.expectOne(stalls).flush({ cases: [] });
      http.expectNone(feed);
    } finally {
      store.stop();
      vi.useRealTimers();
    }
  });

  it('sends the validator of the shown snapshot and keeps its entries on a 304', () => {
    const store = TestBed.inject(OrchestratorFeedStore);
    const http = TestBed.inject(HttpTestingController);
    const refresh = () => {
      store.refresh(true);
      http.expectOne(request => request.url.includes('/api/watcher/stalls')).flush({ cases: [] });
      return http.expectOne(request => request.url.includes('/api/runner/orchestrator-feed'));
    };

    const first = refresh();
    expect(first.request.headers.has('If-None-Match')).toBe(false);
    first.flush({ entries: [{ ts: '2026-07-30T08:00:00Z', kind: 'action', topic: 'gate', summary: 'Kept' }] },
      { headers: { ETag: '"one"' } });
    const shown = store.entries();

    const second = refresh();
    expect(second.request.headers.get('If-None-Match')).toBe('"one"');
    second.flush(null, { status: 304, statusText: 'Not Modified' });
    expect(store.entries()).toBe(shown);
    expect(store.error()).toBeNull();

    const third = refresh();
    expect(third.request.headers.get('If-None-Match')).toBe('"one"');
    third.flush({ entries: [] }, { headers: { ETag: '"two"' } });
    expect(store.entries()).toEqual([]);
  });
});
