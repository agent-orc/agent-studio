import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { OrchestratorLogEntry } from '../../models/orchestrator.model';
import { FeedEntryTextLoader } from './feed-entry-text';

describe('FeedEntryTextLoader (AGT-5413)', () => {
  const entry: OrchestratorLogEntry = {
    ts: '2026-12-27T08:00:00.1234567Z', kind: 'action', topic: 'gate', project: 'Demo', summary: 'Short…',
    reasoning: 'Why…', truncated: true, textId: 'abc',
  };
  const url = '/api/runner/orchestrator-feed/entry';
  let loader: FeedEntryTextLoader;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [FeedEntryTextLoader, provideHttpClient(), provideHttpClientTesting()] });
    loader = TestBed.inject(FeedEntryTextLoader);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  it('keeps the shortened text until the full text is here and loads it once', () => {
    loader.open(entry);
    loader.open(entry);
    const request = http.expectOne(item => item.url === url);
    expect(['project', 'ts', 'topic', 'textId'].map(name => request.request.params.get(name)))
      .toEqual(['Demo', entry.ts, 'gate', 'abc']);
    expect(loader.text(entry).summary).toBe('Short…');
    request.flush({ summary: 'The full summary', reasoning: 'The full reason' });
    expect(loader.text(entry)).toEqual({ summary: 'The full summary', reasoning: 'The full reason' });
    loader.open({ ...entry });
    expect(loader.failed(entry)).toBe(false);
  });

  it('keeps the shortened text after a failure and repeats the request when opened again', () => {
    loader.open(entry);
    http.expectOne(item => item.url === url).flush(null, { status: 500, statusText: 'Error' });
    expect(loader.failed(entry)).toBe(true);
    expect(loader.text(entry).summary).toBe('Short…');
    loader.open(entry);
    http.expectOne(item => item.url === url).flush({ summary: 'Full', reasoning: null });
    expect(loader.failed(entry)).toBe(false);
  });

  it('requests nothing for an entry the list did not shorten', () => {
    loader.open({ ...entry, truncated: undefined });
    http.expectNone(item => item.url === url);
  });
});
