import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { JobsHubClient } from '../../../services/jobs-hub-client.service';
import { CliUsageStore } from './cli-usage.store';

describe('CliUsageStore', () => {
  let store: CliUsageStore;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: JobsHubClient, useValue: { connected: () => false } }],
    });
    store = TestBed.inject(CliUsageStore);
    http = TestBed.inject(HttpTestingController);
  });

  it('keeps live totals, both trends and an empty top list when cache reads finish last', () => {
    store.startDetail();
    const cache = http.match(req => req.url.endsWith('/cached'));
    expect(cache).toHaveLength(4);
    http.expectOne('/api/runner/token-summary-aggregate').flush({ totalInputTokens: 120 });
    for (const hours of [24, 168]) {
      http.expectOne(req => req.url.endsWith('/timeline') && req.params.get('windowHours') === String(hours))
        .flush({ windowHours: hours, cells: [] });
    }
    http.expectOne(req => req.url.endsWith('/expensive-jobs')).flush({ jobs: [] });
    for (const request of cache) {
      request.flush({ totalInputTokens: 10, cells: [{ total: 10 }], jobs: [{ totalTokens: 10 }] });
    }
    expect(store.tokens()?.totalInputTokens).toBe(120);
    expect(store.timeline24h()).toMatchObject({ windowHours: 24, cells: [] });
    expect(store.timeline7d()).toMatchObject({ windowHours: 168, cells: [] });
    expect(store.expensiveJobs()).toEqual([]);
    store.stopDetail();
  });

  it('uses the cache on a failed live read and accepts the next successful retry', () => {
    store.startDetail();
    const url = '/api/runner/token-summary-aggregate';
    http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
    http.expectOne(url + '/cached').flush({ totalInputTokens: 10 });
    expect(store.tokens()?.totalInputTokens).toBe(10);
    store.stopDetail();
    store.startDetail();
    http.expectOne(url).flush({ totalInputTokens: 120 });
    http.expectOne(url + '/cached').flush({ totalInputTokens: 10 });
    expect(store.tokens()?.totalInputTokens).toBe(120);
    store.stopDetail();
  });

  it('updates cached totals and trends on return while live reads keep failing', () => {
    const url = '/api/runner/token-summary-aggregate';
    for (const total of [10, 30]) {
      store.startDetail();
      http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
      http.expectOne(url + '/cached').flush({ totalInputTokens: total });
      for (const hours of [24, 168]) {
        http.expectOne(req => req.url.endsWith('/timeline') && req.params.get('windowHours') === String(hours))
          .flush(null, { status: 503, statusText: 'Unavailable' });
        http.expectOne(req => req.url.endsWith('/timeline/cached') && req.params.get('windowHours') === String(hours))
          .flush({ windowHours: hours, cells: [{ total }] });
      }
      expect.soft(store.tokens()?.totalInputTokens).toBe(total);
      expect.soft(store.timeline24h()?.cells).toEqual([{ total }]);
      expect.soft(store.timeline7d()?.cells).toEqual([{ total }]);
      store.stopDetail();
    }
  });

  it('accepts a pending poll after a failed refresh and permits retry', () => {
    store.fetchQuota();
    const first = http.expectOne('/api/cli/quota');
    store.fetchQuota();
    http.expectOne('/api/cli/quota').flush(null, { status: 503, statusText: 'Unavailable' });
    first.flush({ snapshots: [] });
    expect(store.report()?.snapshots).toEqual([]);
    store.fetchQuota();
    http.expectOne('/api/cli/quota').flush({ snapshots: [], ttlSeconds: 30 });
    expect(store.report()?.ttlSeconds).toBe(30);
  });

  it('keeps a refreshed quota report when the pre-probe poll finishes last', () => {
    store.ensureQuotaStarted();
    const poll = http.expectOne('/api/cli/quota');
    store.refreshOne('codex');
    http.expectOne('/api/cli/quota/refresh/codex').flush({});
    http.expectOne('/api/cli/quota').flush({
      snapshots: [{ cliType: 'codex', windows: [{ label: 'Weekly', usedPct: 95 }] }],
    });
    poll.flush({ snapshots: [] });
    expect(store.quotaRows()[0]?.primaryPct).toBe(95);
  });
});
