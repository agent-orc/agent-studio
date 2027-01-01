import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ApplicationRef, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { TaskService } from '../../../../../services/task.service';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundSetupService } from './round-setup.service';

describe('RoundSetupService', () => {
  afterEach(() => vi.restoreAllMocks());

  it('keeps the finished run and its budget when an earlier refresh arrives last', async () => {
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(), RoundSetupService,
      { provide: MorningRoundService, useValue: { project: signal({ name: 'Studio' }) } },
      { provide: TaskService, useValue: {} },
    ] });
    const setup = TestBed.inject(RoundSetupService);
    const http = TestBed.inject(HttpTestingController);
    const root = '/api/projects/Studio/morning-round';
    const settings = { enabled: true, days: 'working', start: '07:00', memberBudgets: [], nextRunUtc: null };
    TestBed.tick();
    http.expectOne(root + '/settings').flush(settings);
    http.expectOne(root + '/runs?limit=20').flush([]);
    http.expectOne(root + '/skills').flush([]);
    http.expectOne(root + '/board').flush({ members: [] });
    await TestBed.inject(ApplicationRef).whenStable();

    const refresh = () => {
      document.dispatchEvent(new Event('visibilitychange'));
      return { runs: http.expectOne(root + '/runs?limit=20'), settings: http.expectOne(root + '/settings') };
    };
    const earlier = refresh();
    const later = refresh();
    const finished = {
      id: 'one', startedAtUtc: '2026-12-31T08:00:00Z', finishedAtUtc: '2026-12-31T08:30:00Z',
      startedBy: { kind: 'schedule', name: '' }, tokens: 100, members: [],
    };
    const updated = { ...settings, memberBudgets: [{ instanceId: 'one', roleId: 'quality-lead', tokensLeft: 100 }] };
    later.runs.flush([finished]);
    later.settings.flush(updated);
    earlier.runs.flush([{ ...finished, finishedAtUtc: null }]);
    earlier.settings.flush(settings);
    expect(setup.runs()).toEqual({ state: 'ready', value: [finished] });
    expect(setup.settings()).toEqual({ state: 'ready', value: updated });

    // Each read can fail independently. A later failure still lets the earlier budget through.
    const pending = refresh();
    const partial = refresh();
    partial.runs.flush([]);
    partial.settings.flush(null, { status: 503, statusText: 'Unavailable' });
    pending.runs.flush([finished]);
    pending.settings.flush(settings);
    expect(setup.runs()).toEqual({ state: 'ready', value: [] });
    expect(setup.settings()).toEqual({ state: 'ready', value: settings });
    http.verify();
  });
});
