import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { ProductStateResponse } from '../../../../models/product-state.model';
import { WikiPageStatesService } from './wiki-page-states.service';

/** Kestrel's default request-line limit; nginx's default large header buffer is the same 8 KB. */
const REQUEST_LINE_LIMIT = 8 * 1024;
/** `ProductStateEndpoints.MaxSubjects`. */
const SERVER_MAX_SUBJECTS = 500;

/** About as many pages, with paths as long, as PROJ-002's Wiki holds. */
const PAGES = Array.from({ length: 1005 }, (_, index) =>
  `operations/common-problems/section-${Math.floor(index / 40)}/problem-page-number-${index}.md`);

function answer(request: TestRequest): ProductStateResponse {
  const paths = (request.request.params.get('paths') ?? '').split(',').filter(Boolean);
  return {
    project: 'Demo', availability: 'complete', detail: null, computedAtUtc: null, branch: null, tip: null,
    environments: [], releases: [], cards: [], documents: [],
    paths: paths.map(subject => ({
      subject, kind: 'file', state: 'on-develop', changedAfterRelease: false, environments: [], plannedNotDeployed: [],
    })),
  };
}

describe('WikiPageStatesService', () => {
  let http: HttpTestingController;
  let service: WikiPageStatesService;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), WikiPageStatesService],
    });
    http = TestBed.inject(HttpTestingController);
    service = TestBed.inject(WikiPageStatesService);
  });

  afterEach(() => http.verify());

  it('reads the state of a whole Wiki in requests the server accepts', () => {
    service.load('Demo', PAGES);

    const requests = http.match(candidate => candidate.url === '/api/product-state');
    expect(requests.length).toBeGreaterThan(1);
    for (const request of requests) {
      const line = `GET ${request.request.urlWithParams} HTTP/1.1`;
      expect(line.length).toBeLessThan(REQUEST_LINE_LIMIT);
      expect(request.request.params.get('paths')!.split(',').length).toBeLessThanOrEqual(SERVER_MAX_SUBJECTS);
    }
    requests.forEach(request => request.flush(answer(request)));

    expect(service.states().size).toBe(PAGES.length);
    expect(service.stateOf(PAGES[PAGES.length - 1])?.state).toBe('on-develop');
  });

  it('keeps the earlier states when a read fails and reads again with the next tree', () => {
    service.load('Demo', PAGES.slice(0, 2));
    const first = http.expectOne(candidate => candidate.url === '/api/product-state');
    first.flush(answer(first));
    expect(service.states().size).toBe(2);

    service.load('Demo', PAGES.slice(0, 3));
    http.expectOne(candidate => candidate.url === '/api/product-state')
      .flush('URI Too Long', { status: 414, statusText: 'URI Too Long' });
    expect(service.states().size).toBe(2);

    service.load('Demo', PAGES.slice(0, 3));
    const retry = http.expectOne(candidate => candidate.url === '/api/product-state');
    retry.flush(answer(retry));
    expect(service.states().size).toBe(3);
  });
});
