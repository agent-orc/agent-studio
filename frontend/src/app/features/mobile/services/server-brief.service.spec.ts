import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { CODING_SERVER, STUDIO_SERVER, serversOf } from '../testing/server-fixtures';
import { FakeDeviceCopy } from './device-copy.fake';
import { DeviceCopyStore } from './device-copy.store';
import { ServerBriefService } from './server-brief.service';

const BRIEF = '/api/operator/servers/brief';
const settle = () => new Promise(resolve => setTimeout(resolve, 0));

describe('ServerBriefService', () => {
  let service: ServerBriefService;
  let http: HttpTestingController;
  let copy: FakeDeviceCopy;

  beforeEach(() => {
    copy = new FakeDeviceCopy();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: DeviceCopyStore, useValue: copy }] });
    service = TestBed.inject(ServerBriefService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => TestBed.resetTestingModule());

  it('shows its own copy first, then the answer, and stores it', async () => {
    await copy.write('servers', serversOf([STUDIO_SERVER]), 1000);
    const read = service.load();
    await settle();
    expect(service.pageState()).toEqual({ at: 1000, fromCopy: true, failed: false });
    http.expectOne(BRIEF).flush(serversOf([CODING_SERVER]));
    await read;
    expect(service.brief()?.servers[0].name).toBe('Workshop');
    expect(copy.entries.get('servers')?.value).toMatchObject({ servers: [{ name: 'Workshop' }] });
  });

  it('forgets the servers after a refusal', async () => {
    await copy.write('servers', serversOf([STUDIO_SERVER]), 1000);
    const read = service.load();
    http.expectOne(BRIEF).flush(null, { status: 403, statusText: 'Forbidden' });
    await read;
    expect(service.state()).toBe('absent');
    expect(service.brief()).toBeNull();
    expect(copy.entries.has('servers')).toBe(false);
  });
});
