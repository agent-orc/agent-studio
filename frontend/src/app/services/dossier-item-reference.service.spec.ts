import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DossierItemReferenceService } from './dossier-item-reference.service';

describe('DossierItemReferenceService', () => {
  let references: DossierItemReferenceService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    references = TestBed.inject(DossierItemReferenceService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  it('shares an index across pages after one closes and retries a failed read on the next visit', () => {
    vi.useFakeTimers();
    const url = '/api/projects/Demo/dossier-item-references';
    const seen = vi.fn();
    const first = references.index('Demo').subscribe();
    references.index('demo').subscribe(seen);
    first.unsubscribe();
    http.expectOne(url).error(new ProgressEvent('error'));
    expect(seen).toHaveBeenCalledExactlyOnceWith(null);

    vi.advanceTimersByTime(5_000);
    http.expectNone(url);
    const index = { projectName: 'Demo', dossiers: [], prefixes: {}, ambiguousPrefixes: [] };
    references.index('Demo').subscribe(seen);
    http.expectOne(url).flush(index);
    references.index('Demo').subscribe(seen);
    expect(seen.mock.calls).toEqual([[null], [index], [index]]);
  });

  it('retries unavailable decisions on a later pass and caches a successful empty list', () => {
    vi.useFakeTimers();
    const url = '/api/projects/Demo/workbenches/design/decision-references';
    const seen = vi.fn();
    references.decisions('Demo', 'design').subscribe(seen);
    http.expectOne(url).flush({}, { status: 503, statusText: 'Unavailable' });
    expect(seen).toHaveBeenCalledExactlyOnceWith([]);
    expect(references.loadedDecisions('Demo').has('design')).toBe(false);

    references.decisions('Demo', 'design').subscribe();
    http.expectNone(url);
    vi.advanceTimersByTime(5_000);
    http.expectNone(url);
    references.decisions('Demo', 'design').subscribe(seen);
    http.expectOne(url).flush([]);
    expect(references.loadedDecisions('Demo').get('design')).toEqual([]);
    references.decisions('Demo', 'design').subscribe(seen);
    expect(seen).toHaveBeenCalledTimes(3);
  });
});
