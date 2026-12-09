import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ProductStateAvailability, ProductStateResponse } from '../models/product-state.model';
import {
  PRODUCT_STATE_MAX_SUBJECTS,
  PRODUCT_STATE_WARMING_DELAY_MS,
  PRODUCT_STATE_WARMING_RETRIES,
  ProductStateService,
} from './product-state.service';

function response(availability: ProductStateAvailability): ProductStateResponse {
  return {
    project: 'Demo', availability, detail: null, computedAtUtc: null, branch: null, tip: null,
    environments: [], releases: [], cards: [], documents: [], paths: [],
  };
}

describe('ProductStateService', () => {
  let http: HttpTestingController;
  let service: ProductStateService;

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    service = TestBed.inject(ProductStateService);
  });

  afterEach(() => {
    http.verify();
    vi.useRealTimers();
  });

  it('asks for every object of a list in one request', () => {
    const received: ProductStateResponse[] = [];
    service.read('Demo', { cards: ['DEMO-1', 'DEMO-2'], documents: ['plan'], paths: ['docs/a.md'], releases: true })
      .subscribe(value => received.push(value));

    const request = http.expectOne(candidate => candidate.url === '/api/product-state');
    expect(['project', 'cards', 'documents', 'paths', 'releases'].map(name => request.request.params.get(name)))
      .toEqual(['Demo', 'DEMO-1,DEMO-2', 'plan', 'docs/a.md', 'true']);
    request.flush(response('complete'));

    expect(received.map(value => value.availability)).toEqual(['complete']);
  });

  it('splits a long list into bounded requests and merges the answers in request order', () => {
    const documents = Array.from({ length: PRODUCT_STATE_MAX_SUBJECTS + 5 }, (_, index) => `doc-${index}`);
    const received: ProductStateResponse[] = [];
    service.read('Demo', { documents, releases: true }).subscribe(value => received.push(value));

    const requests = http.match(candidate => candidate.url === '/api/product-state');
    expect(requests.map(request => request.request.params.get('documents')?.split(',').length))
      .toEqual([PRODUCT_STATE_MAX_SUBJECTS, 5]);
    expect(requests.map(request => request.request.params.get('releases'))).toEqual(['true', null]);
    requests.forEach((request, index) => request.flush({
      ...response(index === 0 ? 'complete' : 'partial'),
      documents: (request.request.params.get('documents') ?? '').split(',').map(subject => ({
        subject, kind: 'document', state: 'planned', changedAfterRelease: false, environments: [], plannedNotDeployed: [],
      })),
    }));

    expect(received).toHaveLength(1);
    expect(received[0].availability).toBe('partial');
    expect(received[0].documents.map(entry => entry.subject)).toEqual(documents);
  });

  it('waits for the first background read while the project warms, then answers once', () => {
    const received: ProductStateResponse[] = [];
    service.read('Demo', { documents: ['plan'] }).subscribe(value => received.push(value));

    http.expectOne(candidate => candidate.url === '/api/product-state').flush(response('warming'));
    expect(received).toEqual([]);
    vi.advanceTimersByTime(PRODUCT_STATE_WARMING_DELAY_MS);
    http.expectOne(candidate => candidate.url === '/api/product-state').flush(response('partial'));

    expect(received.map(value => value.availability)).toEqual(['partial']);
  });

  it('gives up after a bounded number of warming answers', () => {
    const received: ProductStateResponse[] = [];
    service.read('Demo', { paths: ['docs/a.md'] }).subscribe(value => received.push(value));

    for (let attempt = 0; attempt <= PRODUCT_STATE_WARMING_RETRIES; attempt++) {
      http.expectOne(candidate => candidate.url === '/api/product-state').flush(response('warming'));
      vi.advanceTimersByTime(PRODUCT_STATE_WARMING_DELAY_MS);
    }

    expect(received.map(value => value.availability)).toEqual(['warming']);
  });
});
