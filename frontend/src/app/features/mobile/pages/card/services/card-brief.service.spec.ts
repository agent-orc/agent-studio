import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { FakeDeviceCopy } from '../../../services/device-copy.fake';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import type { CardBrief } from '../models/card-brief.model';
import { CardBriefService } from './card-brief.service';

const url = (key: string) => `/api/operator/cards/${key}/brief`;
const answer = (key: string) => ({ key, title: key }) as CardBrief;
const settle = () => new Promise(resolve => setTimeout(resolve));

describe('CardBriefService', () => {
  const copy = new FakeDeviceCopy();
  let service: CardBriefService;
  let http: HttpTestingController;
  let stop: () => void = () => undefined;

  beforeEach(() => {
    copy.entries.clear();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), CardBriefService, { provide: DeviceCopyStore, useValue: copy },
    ] });
    service = TestBed.inject(CardBriefService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => { stop(); TestBed.resetTestingModule(); });

  it('ignores a refusal waiting for storage when a second refresh has already succeeded', async () => {
    stop = service.show('AGT-1');
    http.expectOne(url('AGT-1')).flush(null, { status: 403, statusText: 'Forbidden' });
    service.refresh();
    http.expectOne(url('AGT-1')).flush(answer('AGT-1'));
    await settle();
    expect(service.response()).toEqual(answer('AGT-1'));
    expect(service.failed()).toBe(false);
    expect(service.refused()).toBe(false);
  });

  it('shows the copy of the card first and replaces it with the answer', async () => {
    void copy.writeOpened('card', 'AGT-1', { ...answer('AGT-1'), title: 'Old' });
    stop = service.show('agt-1');
    await settle();
    expect([service.response()?.title, service.fromCopy()]).toEqual(['Old', true]);
    http.expectOne(url('agt-1')).flush(answer('AGT-1'));
    expect([service.response()?.title, service.fromCopy()]).toEqual(['AGT-1', false]);
    expect(copy.entries.get('card:AGT-1')?.value).toEqual(answer('AGT-1'));
  });

  it('never shows one card under the address of another', async () => {
    void copy.writeOpened('card', 'AGT-1', answer('AGT-1'));
    service.show('AGT-1')();
    stop = service.show('AGT-2');
    await settle();
    expect(service.response()).toBeNull();
    http.match(url('AGT-1'));
    http.expectOne(url('AGT-2')).flush(answer('AGT-2'));
    expect(service.response()?.key).toBe('AGT-2');
  });

  it('forgets a card that is gone or may not be opened, and keeps it when the server only fails', async () => {
    stop = service.show('AGT-1');
    http.expectOne(url('AGT-1')).flush(answer('AGT-1'));
    service.refresh();
    http.expectOne(url('AGT-1')).flush('', { status: 503, statusText: 'Warming' });
    expect([service.response()?.key, service.failed(), service.refused()]).toEqual(['AGT-1', true, false]);
    service.refresh();
    http.expectOne(url('AGT-1')).flush('', { status: 403, statusText: 'Forbidden' });
    await settle();
    expect([service.response(), service.refused()]).toEqual([null, true]);
    expect(copy.entries.size).toBe(0);
  });
});
