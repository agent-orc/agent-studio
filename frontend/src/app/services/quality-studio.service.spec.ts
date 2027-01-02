import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { QualityStudioService } from './quality-studio.service';

describe('QualityStudioService', () => {
  const url = '/api/integrations/quality-studio/status?project=Demo';
  const ready = { state: 'ready', configured: true, owner: true, repositoryId: 'new' };
  let quality: QualityStudioService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    quality = TestBed.inject(QualityStudioService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  it('reads the saved repository even when two pages share a pending status read', () => {
    quality.ensure('Demo');
    quality.ensure('Demo');
    const old = http.expectOne(url);
    const done = vi.fn();
    quality.setRepository('Demo', 'new', done);
    http.expectOne('/api/integrations/quality-studio/projects/Demo/repository').flush(null);
    expect(done).toHaveBeenCalledOnce();
    if (!old.cancelled) old.flush({ ...ready, repositoryId: 'old' });
    http.expectOne(url).flush(ready);
    expect(quality.status('Demo')).toEqual(ready);
  });

  it('keeps the original read when saving the mapping fails', () => {
    quality.ensure('Demo');
    const pending = http.expectOne(url);
    const done = vi.fn();
    quality.setRepository('Demo', 'new', done);
    http.expectOne('/api/integrations/quality-studio/projects/Demo/repository')
      .flush({}, { status: 503, statusText: 'Unavailable' });
    expect(done).toHaveBeenCalledExactlyOnceWith('Could not save the repository mapping.');
    pending.flush({ ...ready, repositoryId: 'old' });
    expect(quality.status('Demo')?.repositoryId).toBe('old');
  });

  it('refreshes a first read still pending when the connection changes', () => {
    quality.ensure('Demo');
    const old = http.expectOne(url);
    quality.connectionChanged();
    if (!old.cancelled) old.flush({}, { status: 503, statusText: 'Unavailable' });
    http.expectOne(url).flush(ready);
    expect(quality.status('Demo')).toEqual(ready);
  });
});
