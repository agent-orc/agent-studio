import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { FakeDeviceCopy } from './device-copy.fake';
import { DeviceCopyStore } from './device-copy.store';
import { ListenService } from './listen.service';

const URL = '/api/operator/daily-update/episodes';
const episode = (id: string) => ({ id, kind: 'update', date: id.slice(0, 10), writtenAt: `${id.slice(0, 10)}T06:45:00Z`, seconds: null, questions: 0, chapters: [], speakers: [], sound: 'off' });
const list = (...ids: string[]) => ({ episodes: ids.map(episode), next: '2026-12-29T06:45:00Z' });
const detail = (id: string) => ({ episode: episode(id), chapters: [] });
const TODAY = '2026-12-28-update';
const OLD = '2026-12-21-update';
const settle = () => new Promise(resolve => setTimeout(resolve, 0));

describe('ListenService', () => {
  let service: ListenService;
  let http: HttpTestingController;
  let copy: FakeDeviceCopy;

  beforeEach(() => {
    copy = new FakeDeviceCopy();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: DeviceCopyStore, useValue: copy }] });
    service = TestBed.inject(ListenService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => TestBed.resetTestingModule());

  it('keeps the list and the opened episodes on the device, and drops the ones that are gone', async () => {
    const read = service.load();
    http.expectOne(URL).flush(list(TODAY, OLD));
    await read;
    const opened = service.loadDetail(OLD);
    http.expectOne(`${URL}/${OLD}`).flush(detail(OLD));
    await opened;
    expect(copy.entries.get('listen')!.value).toMatchObject({ list: { episodes: [{ id: TODAY }, { id: OLD }] }, details: { [OLD]: { episode: { id: OLD } } } });

    const again = service.load();
    http.expectOne(URL).flush(list(TODAY));
    await again;
    expect(service.detail(OLD)).toBeNull();
  });

  it('shows the copy with its age while the server does not answer', async () => {
    copy.entries.set('listen', { at: 1000, value: { list: list(TODAY), details: { [TODAY]: detail(TODAY) } } });
    const read = service.load();
    await settle();
    expect(service.state()).toBe('ready');
    expect(service.detail(TODAY)).not.toBeNull();
    http.expectOne(URL).flush('', { status: 500, statusText: 'Failed' });
    await read;
    expect(service.pageState()).toEqual({ at: 1000, fromCopy: true, failed: true });
  });

  it('forgets everything when the person may not read the episodes', async () => {
    copy.entries.set('listen', { at: 1000, value: { list: list(TODAY), details: {} } });
    const read = service.load();
    await settle();
    http.expectOne(URL).flush({}, { status: 403, statusText: 'Forbidden' });
    await read;
    expect(service.state()).toBe('denied');
    expect(service.list()).toBeNull();
    expect(copy.entries.has('listen')).toBe(false);
  });

  it('does not take another answer for a list', async () => {
    const read = service.load();
    http.expectOne(URL).flush([]);
    await read;
    expect(service.state()).toBe('error');
  });
});
