import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { CredentialInventoryService } from '../../credentials/credential-inventory.service';
import { OperatorAttentionService } from './operator-attention.service';

const DOWN = { status: 500, statusText: 'Server Error' };
const BACKUPS = { state: 'ok', stale: false, generatedAt: '2026-12-27T05:00:00Z', warnings: [], backups: [], offHost: {} };

describe('OperatorAttentionService first state (AGT-5403)', () => {
  let http: HttpTestingController;
  let service: OperatorAttentionService;
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    service = TestBed.inject(OperatorAttentionService);
    service.refresh();
  });
  afterEach(() => http.verify());

  const states = () => [service.factsRead.state(), service.countRead.state(), service.noticesRead.state()];

  it('is not loaded until each source of a count settled, then loaded', () => {
    expect(states()).toEqual(['not-loaded', 'not-loaded', 'not-loaded']);
    http.expectOne('/api/operator/attention').flush({ items: [], count: 0 });
    expect(states()).toEqual(['loaded', 'not-loaded', 'not-loaded']);
    http.expectOne('/api/workbenches?view=index').flush({ items: [] });
    http.expectOne('/api/operator/backups').flush(BACKUPS);
    TestBed.inject(CredentialInventoryService).state.set('unsupported');
    TestBed.tick();
    expect(states()).toEqual(['loaded', 'loaded', 'loaded']);
    expect(service.complete()).toBe(true);
  });

  it('fails without facts, then loads again on retry', () => {
    http.expectOne('/api/operator/attention').flush({}, DOWN);
    http.expectOne('/api/workbenches?view=index').flush({ items: [] });
    http.expectOne('/api/operator/backups').flush(BACKUPS);
    expect([service.countRead.state(), service.countRead.loadedAt()]).toEqual(['failed', null]);
    expect(service.coverageDetail()).toContain('Attention: unavailable');
    service.countRead.retry();
    expect(service.countRead.state()).toBe('not-loaded');
    http.expectOne('/api/operator/attention').flush({ items: [], count: 0 });
    http.expectOne('/api/operator/backups').flush(BACKUPS);
    expect(service.countRead.state()).toBe('loaded');
  });

  it('drops the answer to a read that began before a change and reads again', () => {
    service.readAgain();
    const row = { id: 'team-standstill|ws|permission-ended', type: 'team-standstill', project: null, cardKey: null, cards: [],
      reason: 'It ended.', observedAt: '2026-12-23T00:00:00Z', suggestedOperations: [] };
    http.expectOne('/api/operator/attention').flush({ items: [row], count: 1 });
    expect(service.decisions()).toEqual([]);
    http.expectOne('/api/operator/attention').flush({ items: [], count: 0 });
    expect(service.decisions()).toEqual([]);
    expect(service.factsRead.state()).toBe('loaded');
    http.expectOne('/api/workbenches?view=index').flush({ items: [] });
    http.expectOne('/api/operator/backups').flush(BACKUPS);
  });

  it('keeps earlier facts as stale after a failure, and drops them when access is refused', () => {
    http.expectOne('/api/operator/attention').flush({ items: [], count: 0 });
    http.expectOne('/api/workbenches?view=index').flush({ items: [] });
    http.expectOne('/api/operator/backups').flush(BACKUPS);
    service.refresh();
    http.expectOne('/api/operator/backups').flush(BACKUPS);
    http.expectOne('/api/operator/attention').flush({}, DOWN);
    expect(service.factsRead.loadedAt()).not.toBeNull();
    expect(service.coverageDetail()).toContain('Attention: stale');
    service.refresh();
    http.expectOne('/api/operator/backups').flush(BACKUPS);
    http.expectOne('/api/operator/attention').flush({}, { status: 403, statusText: 'Forbidden' });
    expect([service.factsRead.state(), service.factsRead.loadedAt()]).toEqual(['failed', null]);
    expect(service.decisionsDenied()).toBe(true);
  });
});
