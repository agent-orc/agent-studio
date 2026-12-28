import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { AuthSessionState, type AuthStatus } from '../../../services/auth.service';
import { LEARNING, PRICES, STUDIO, briefOf, withMeasure } from '../testing/project-fixtures';
import { FakeDeviceCopy } from './device-copy.fake';
import { DeviceCopyStore } from './device-copy.store';
import { ProjectBriefService } from './project-brief.service';
import { ProjectGoalTitlesService } from './project-goal-titles.service';

const BRIEF = '/api/operator/projects/brief';
const MEASURE = '/api/projects/PROJ-3/success-measure';
const settle = () => new Promise(resolve => setTimeout(resolve, 0));

describe('ProjectBriefService', () => {
  let service: ProjectBriefService;
  let http: HttpTestingController;
  let copy: FakeDeviceCopy;

  beforeEach(() => {
    copy = new FakeDeviceCopy();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: DeviceCopyStore, useValue: copy }] });
    service = TestBed.inject(ProjectBriefService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => TestBed.resetTestingModule());

  it('shows the copy first, then the answer, and stores it', async () => {
    await copy.write('projects', briefOf([LEARNING]), 1000);
    const read = service.load();
    await settle();
    expect(service.pageState()).toEqual({ at: 1000, fromCopy: true, failed: false });
    http.expectOne(BRIEF).flush(briefOf([STUDIO]));
    await read;
    expect(service.brief()?.projects[0].name).toBe('Agent Studio');
    expect(service.pageState()).toMatchObject({ fromCopy: false, failed: false });
    expect(copy.entries.get('projects')?.value).toMatchObject({ projects: [{ name: 'Agent Studio' }] });
  });

  it('keeps the answer after a failure and drops it, with its copy, after a refusal', async () => {
    let read = service.load();
    http.expectOne(BRIEF).flush(briefOf([STUDIO]));
    await read;
    read = service.load();
    http.expectOne(BRIEF).error(new ProgressEvent('error'));
    await read;
    expect(service.state()).toBe('ready');
    expect(service.pageState().failed).toBe(true);
    read = service.load();
    http.expectOne(BRIEF).flush(null, { status: 403, statusText: 'Forbidden' });
    await read;
    expect(service.state()).toBe('absent');
    expect(service.brief()).toBeNull();
    expect(copy.entries.has('projects')).toBe(false);
  });

  it('refuses an answer that is no brief', async () => {
    const read = service.load();
    http.expectOne(BRIEF).flush([]);
    await read;
    expect(service.state()).toBe('error');
    expect(copy.entries.has('projects')).toBe(false);
  });

  it('stores the choice and reads again, also when an earlier read still runs', async () => {
    const early = service.load();
    const choice = service.choose(PRICES, 'finished-cards', 5);
    const put = http.expectOne(MEASURE);
    expect([put.request.method, put.request.body]).toEqual(['PUT', { id: 'finished-cards', target: 5 }]);
    put.flush({});
    await settle();
    http.expectOne(BRIEF).flush(briefOf([PRICES]));
    await early;
    await settle();
    http.expectOne(BRIEF).flush(briefOf([withMeasure(PRICES, 'finished-cards', 5)]));
    expect(await choice).toBeNull();
    expect(service.brief()?.projects[0].success?.verdict).toBe('no');
  });

  it('says why a choice did not work, and that a stored one may not show yet', async () => {
    const refused = service.choose(PRICES, 'finished-cards', 5);
    http.expectOne(MEASURE).flush(null, { status: 403, statusText: 'Forbidden' });
    expect(await refused).toBe('You do not have the right to choose the measure.');
    const lost = service.choose(PRICES, 'finished-cards', 5);
    http.expectOne(MEASURE).error(new ProgressEvent('error'));
    expect(await lost).toBe('There is no connection. The choice may not be saved.');
    const stored = service.choose(PRICES, 'finished-cards', 5);
    http.expectOne(MEASURE).flush({});
    await settle();
    http.expectOne(BRIEF).flush(null, { status: 503, statusText: 'Unavailable' });
    expect(await stored).toContain('The choice is saved');
  });

  it('forgets the projects of a person who signed out, also when an answer comes later', async () => {
    const session = TestBed.inject(AuthSessionState);
    session.status.set({ profile: 'networked', authenticated: true, bootstrapRequired: false, user: { id: 'u-1' } } as AuthStatus);
    TestBed.tick();
    const read = service.load();
    session.status.set({ profile: 'networked', authenticated: false, bootstrapRequired: false } as AuthStatus);
    TestBed.tick();
    http.expectOne(BRIEF).flush(briefOf([STUDIO]));
    await read;
    expect(service.brief()).toBeNull();
    expect(copy.entries.has('projects')).toBe(false);
  });

  it('keeps the titles of the open goals per project for a time without a connection', async () => {
    const titles = TestBed.inject(ProjectGoalTitlesService);
    const goal = (key: string, state: string, type = 'outcome') => ({ key, type, state, title: `Goal ${key}` });
    const read = titles.read('PROJ-1');
    http.expectOne('/api/projects/PROJ-1/goals').flush({ items: [goal('G1', 'active'), goal('G2', 'closed'), goal('G3', 'healthy', 'guardrail')] });
    expect(await read).toEqual({ goals: [{ key: 'G1', title: 'Goal G1' }], copyAt: null });
    await settle();
    const offline = titles.read('PROJ-1');
    http.expectOne('/api/projects/PROJ-1/goals').error(new ProgressEvent('error'));
    expect(await offline).toMatchObject({ goals: [{ key: 'G1' }], copyAt: expect.any(Number) });
    const unknown = titles.read('PROJ-2');
    http.expectOne('/api/projects/PROJ-2/goals').error(new ProgressEvent('error'));
    expect(await unknown).toBeNull();
  });
});
