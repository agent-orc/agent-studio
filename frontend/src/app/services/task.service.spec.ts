import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { HttpRequest, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TaskService, orchestratorContextChatSegment } from './task.service';
import { ErrorDialogService } from './error-dialog.service';
import { JobsHubClient, type JobsHubHandlers } from './jobs-hub-client.service';
import { AuthSessionState } from './auth.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { TaskDetail, TaskInfo } from '../models/task.model';

class ErrorDialogServiceStub {
  show(): void { return undefined; }
}

class JobsHubClientStub {
  readonly connected = signal(false);
  handlers: JobsHubHandlers | null = null;
  start(handlers: JobsHubHandlers): void {
    this.handlers = handlers;
  }
  stop(): void { return undefined; }
}

/**
 * The board poll is a conditional GET (AGT-2703) that also declares this client
 * knows the ADR-0025 lane names, so it never matches on a bare URL.
 */
const groupedRequest = (request: HttpRequest<unknown>) =>
  request.url === '/api/v1/studio/board'
  && request.params.get('includeLegacyReviewLane') === 'false';

const emptyGrouped = {
  backlog: [],
  preparation: [],
  orchestratorPrep: [],
  ready: [],
  progress: [],
  failedPickup: [],
  codeNotComplete: [],
  autoReview: [],
  humanReview: [],
  escalated: [],
  review: [],
  completed: [],
  archive: [],
};

describe('TaskService', () => {
  let service: TaskService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ErrorDialogService, useClass: ErrorDialogServiceStub },
        { provide: JobsHubClient, useClass: JobsHubClientStub },
      ],
    });

    service = TestBed.inject(TaskService);
    TestBed.inject(AuthSessionState).status.set({
      profile: 'local', bootstrapRequired: false, authenticated: true,
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
  });

  it('sends hard and preference pin modes with card routing mutations', () => {
    service.setJobModel('card', 'claude-sonnet-5', undefined, 'hard').subscribe();
    const model = http.expectOne('/api/tasks/card/model');
    expect(model.request.body).toEqual({ model: 'claude-sonnet-5', pinMode: 'hard' });
    model.flush({});
    service.setJobThinkingLevel('card', 'high', undefined, 'hard').subscribe();
    const thinking = http.expectOne('/api/tasks/card/thinking-level');
    expect(thinking.request.body).toEqual({ thinkingLevel: 'high', pinMode: 'hard' });
    thinking.flush({});
    service.setJobCliType('card', 'codex', undefined, false, 'preference').subscribe();
    const cli = http.expectOne('/api/tasks/card/cli-type');
    expect(cli.request.body).toEqual({ cliType: 'codex', useOwnSession: false, pinMode: 'preference' });
    cli.flush({});
  });

  it('opens the empty standalone board with its timestamp outside the task lanes', () => {
    service.refresh();
    http.expectOne(groupedRequest).flush({ backlog: [], ready: [], generatedAt: '2026-11-29T12:00:00Z' });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: [] });
    expect(service.grouped()).toEqual(emptyGrouped);
    expect(service.jobs()).toEqual([]);
  });

  it('discovers registry projects while their watch paths catch up', () => {
    let paths: unknown;
    service.getProjectPaths().subscribe(value => { paths = value; });
    http.expectOne('/api/watch-paths').flush([{ name: 'Existing', path: '/store/first', rootPath: '/repo/first' }]);
    expect(paths).toBeUndefined();
    http.expectOne('/api/v1/projects').flush([
      { displayName: 'Existing', storageLocation: '/store/first', rootPath: '/repo/first' },
      { displayName: 'New project', storageLocation: '/store/new', repositoryPath: '/repo/new' },
      { displayName: 'Archived', storageLocation: '/store/old', archived: true },
      { projectId: 'remote', name: 'Remote', workspaceId: 'ws', taskKeyPrefix: 'REM' },
    ]);
    expect(paths).toEqual([
      { name: 'Existing', path: '/store/first', rootPath: '/repo/first' },
      { name: 'New project', path: '/store/new', rootPath: '/repo/new' },
    ]);
  });

  it('retries a warming detail reply before delivering a TaskDetail', () => {
    vi.useFakeTimers();
    try {
      let selected: TaskDetail | undefined;
      service.getDetail('AGT-1', 'C:/watch').subscribe(detail => { selected = detail; });
      const url = '/api/v1/projects/-/tasks/AGT-1';
      http.expectOne(request => request.url === url && request.params.get('watchPath') === 'C:/watch')
        .flush({ state: 'warming', reason: 'task-index-warming' },
          { status: 202, statusText: 'Accepted' });
      expect(selected).toBeUndefined();
      vi.advanceTimersByTime(100);
      http.expectOne(request => request.url === url && request.params.get('watchPath') === 'C:/watch')
        .flush({ info: { id: 'AGT-1' } } as unknown as TaskDetail);
      expect(selected?.info.id).toBe('AGT-1');
    } finally {
      vi.useRealTimers();
    }
  });

  it('retries a warming project detail reply', () => {
    vi.useFakeTimers();
    try {
      let selected: TaskDetail | undefined;
      service.getDetailByProject('AGT-1', 'project-1').subscribe(detail => { selected = detail; });
      const url = '/api/v1/projects/project-1/tasks/AGT-1';
      http.expectOne(request => request.url === url && request.params.get('project') === 'project-1')
        .flush({ state: 'warming' }, { status: 202, statusText: 'Accepted' });
      expect(selected).toBeUndefined();
      vi.advanceTimersByTime(100);
      http.expectOne(request => request.url === url && request.params.get('project') === 'project-1')
        .flush({ info: { id: 'AGT-1' } } as unknown as TaskDetail);
      expect(selected?.info.id).toBe('AGT-1');
    } finally {
      vi.useRealTimers();
    }
  });

  it('reads the fresh local task detail for Human Review integration', () => {
    vi.useFakeTimers();
    try {
      let selected: TaskDetail | undefined;
      service.getFreshDetail('AGT-1', 'project-1').subscribe(detail => { selected = detail; });
      const read = () => http.expectOne(request => request.url === '/api/tasks/AGT-1'
        && request.params.get('project') === 'project-1');
      read().flush({ state: 'warming' }, { status: 202, statusText: 'Accepted' });
      expect(selected).toBeUndefined();
      vi.advanceTimersByTime(100);
      read().flush({ info: { id: 'AGT-1', integration: { status: 'not-applicable' } } } as unknown as TaskDetail);
      expect(selected?.info.integration?.status).toBe('not-applicable');
    } finally {
      vi.useRealTimers();
    }
  });

  it('stops retrying a detail that never leaves warming', () => {
    vi.useFakeTimers();
    try {
      let failure: Error | undefined;
      service.getDetail('AGT-1').subscribe({ error: error => { failure = error; } });
      const url = '/api/v1/projects/-/tasks/AGT-1';
      for (let attempt = 0; attempt <= 20; attempt++) {
        http.expectOne(url).flush({ state: 'warming' },
          { status: 202, statusText: 'Accepted' });
        if (attempt < 20)
          vi.advanceTimersByTime(100 + 50 * attempt);
      }
      expect(failure?.message).toContain('still warming');
      expect(http.match(url)).toHaveLength(0);
    } finally {
      vi.useRealTimers();
    }
  });

  it('decodes job file content from UTF-8 bytes', () => {
    const expected = 'Lücken / gehört / für / „Anführung"';
    let actual = '';

    service.readJobFile('demo-job', 'prompt.md', 'C:/projects/demo').subscribe((text) => {
      actual = text;
    });

    const req = http.expectOne((request) =>
      request.url === '/api/tasks/demo-job/files/prompt.md' &&
      request.params.get('watchPath') === 'C:/projects/demo');
    expect(req.request.responseType).toBe('arraybuffer');

    req.flush(utf8Buffer(expected), {
      headers: { 'Content-Type': 'text/plain' },
    });

    expect(actual).toBe(expected);
  });

  it('loads task detail by project handle and falls back to watchPath', () => {
    let detailId = '';
    service.getDetailByProject('task-a', 'PROJ-002', 'C:/projects/demo').subscribe((detail) => {
      detailId = detail.info.id;
    });

    const projectRequest = http.expectOne((request) =>
      request.url === '/api/v1/projects/PROJ-002/tasks/task-a' &&
      request.params.get('project') === 'PROJ-002' &&
      !request.params.has('watchPath'));
    projectRequest.flush(null, { status: 404, statusText: 'Not Found' });

    const fallbackRequest = http.expectOne((request) =>
      request.url === '/api/v1/projects/-/tasks/task-a' &&
      request.params.get('watchPath') === 'C:/projects/demo' &&
      !request.params.has('project'));
    fallbackRequest.flush({ info: { id: 'task-a' } });

    expect(detailId).toBe('task-a');
  });

  it('decodes raw diff endpoints from UTF-8 bytes', () => {
    const expected = '+überarbeitete Zeile';
    let actual = '';

    service.getGitDiff('demo-job', 'src/file.ts', 'C:/projects/demo').subscribe((text) => {
      actual = text;
    });

    const req = http.expectOne((request) =>
      request.url === '/api/tasks/demo-job/git/diff' &&
      request.params.get('watchPath') === 'C:/projects/demo' &&
      request.params.get('path') === 'src/file.ts');
    expect(req.request.responseType).toBe('arraybuffer');

    req.flush(utf8Buffer(expected), {
      headers: { 'Content-Type': 'text/plain' },
    });

    expect(actual).toBe(expected);
  });

  it('rehydrates runner status through the SignalR reconnect hook', () => {
    const hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;

    service.startLiveUpdates();
    http.expectOne('/api/projects/settings?view=board').flush({});

    expect(hub.handlers?.reconnected).toBeTruthy();
    // The first connect follows the board read of the page; every later one reads again.
    hub.handlers?.reconnected?.();
    http.expectNone(groupedRequest);
    hub.handlers?.reconnected?.();

    http.expectOne(groupedRequest).flush(emptyGrouped);
    http.expectNone('/api/tasks');
    http.expectOne('/api/v1/studio/runner/status').flush({
      projects: {
        demo: {
          projectName: 'demo',
          mode: 'auto-continuous',
          activeJobId: 'job-1',
          activeExecution: null,
          queuedJobIds: ['job-2'],
        },
      },
    });

    expect(service.runnerStatus().projects['demo'].activeJobId).toBe('job-1');
    expect(service.runnerStatus().projects['demo'].mode).toBe('auto-continuous');
    service.stopLiveUpdates();
  });

  it('loads the board without runner or settings requests for a Product session', () => {
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'product', username: 'product', displayName: 'Product', role: 'contributor',
        projects: ['demo'], disabled: false, mustChangePassword: false },
    });
    service.refresh();
    http.expectOne(groupedRequest).flush(emptyGrouped);
    http.expectNone('/api/v1/studio/runner/status');
    http.expectNone('/api/projects/settings?view=board');
  });

  it('reads a Product project tree from the binding-filtered workspace list', () => {
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'product', username: 'product', displayName: 'Product', role: 'contributor',
        projects: ['PROJ-1'], disabled: false, mustChangePassword: false },
    });
    let workspaceIds: string[] = [];
    let projectIds: string[] = [];
    service.getRegistryWorkspaces().subscribe(workspaces => {
      workspaceIds = workspaces.map(workspace => workspace.id);
      projectIds = workspaces.flatMap(workspace => workspace.projects.map(project => project.id));
    });
    http.expectOne('/api/workspaces').flush([
      { id: 'ws-one', displayName: 'One', projects: [{ id: 'PROJ-1', displayName: 'Demo App' }] },
      { id: 'ws-two', displayName: 'Two', projects: [{ id: 'PROJ-2', displayName: 'Next App' }] },
    ]);
    expect(workspaceIds).toEqual(['ws-one', 'ws-two']);
    expect(projectIds).toEqual(['PROJ-1', 'PROJ-2']);
    http.expectNone('/api/v1/workspaces');
  });

  it('does not open an error dialog for a refused background runner read', () => {
    const show = vi.spyOn(TestBed.inject(ErrorDialogService), 'show');
    service.refreshRunnerStatus();
    http.expectOne('/api/v1/studio/runner/status').flush(
      { error: 'role-denied' }, { status: 403, statusText: 'Forbidden' });
    expect(show).not.toHaveBeenCalled();
  });

  it('builds flat and grouped board state from one grouped request', () => {
    const task = {
      id: 'job-1',
      taskKey: 'DEMO-1',
      watchPath: 'C:/projects/demo/.orchestrator/jobs',
      state: '4-auto-review',
      title: 'Single snapshot',
    } as TaskInfo;

    service.refresh();

    const grouped = {
      ...emptyGrouped,
      autoReview: [task],
      review: [task],
    };
    http.expectOne(groupedRequest).flush(grouped);
    http.expectNone('/api/tasks');
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    expect(service.grouped().autoReview).toEqual([task]);
    expect(service.jobs()).toEqual([task]);
    expect(service.loading()).toBe(false);
  });

  it('never asks for installation-wide runner status from a Product session (AGT-3668)', () => {
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'usr-1', username: 'carla', displayName: 'Carla', role: 'contributor', projects: ['PROJ-1'],
        disabled: false, mustChangePassword: false },
    });

    service.refreshRunnerStatus();

    http.expectNone('/api/v1/studio/runner/status');
  });

  it('restores the task key a board card leaves out as watchPath::id', () => {
    const slim = { id: 'job-2', watchPath: 'C:/projects/demo', state: '2-ready', title: 'Slim' } as TaskInfo;
    const explicit = { id: 'job-3', taskKey: 'other::job-3', watchPath: 'C:/projects/demo', state: '2-ready', title: 'Kept' } as TaskInfo;

    service.refresh();
    http.expectOne(groupedRequest).flush({ ...emptyGrouped, ready: [slim, explicit] });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    expect(service.grouped().ready.map(job => job.taskKey)).toEqual(['C:/projects/demo::job-2', 'other::job-3']);
    expect(service.jobs().map(job => job.taskKey)).toEqual(['C:/projects/demo::job-2', 'other::job-3']);
  });

  it('restores the defaults a board card leaves out before the board publishes it', () => {
    const slim = {
      id: 'job-4', watchPath: 'C:/projects/demo', state: '5-human-review', title: 'Slim',
      tokenSummary: { inputTokens: 10, outputTokens: 5, cacheReadTokens: 2, lastModel: null, lastUpdate: null },
      mergeSignal: { inIntegration: true },
      waitsOn: { blocked: true, cycleDetected: false, items: [{ key: 'AGT-1' }, { key: 'AGT-2', resolved: false }] },
    } as unknown as TaskInfo;

    service.refresh();
    http.expectOne(groupedRequest).flush({ ...emptyGrouped, humanReview: [slim] });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    const card = service.jobs()[0];
    expect(card.tokenSummary).toMatchObject({ totalTokens: 17, allModelsPriced: true });
    expect(card.mergeSignal).toMatchObject({ inIntegration: true, inRelease: false });
    expect(card.waitsOn?.items.map(item => item.resolved)).toEqual([true, false]);
  });

  it('restores the task key and card defaults on a pushed card', () => {
    const hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;
    service.startLiveUpdates();
    http.expectOne('/api/projects/settings?view=board').flush({});

    hub.handlers?.jobUpdated?.({
      id: 'job-5', watchPath: 'C:/projects/demo', state: '2-ready', title: 'Pushed',
      tokenSummary: { inputTokens: 10, outputTokens: 5, cacheReadTokens: 2, lastModel: null, lastUpdate: null },
    } as unknown as TaskInfo);

    expect(service.jobs().map(job => job.taskKey)).toEqual(['C:/projects/demo::job-5']);
    expect(service.grouped().ready.map(job => job.taskKey)).toEqual(['C:/projects/demo::job-5']);
    expect(service.jobs()[0].tokenSummary).toMatchObject({ totalTokens: 17, allModelsPriced: true });
    service.stopLiveUpdates();
  });

  it('polls the board conditionally and keeps the last payload on 304', () => {
    const task = {
      id: 'job-1',
      taskKey: 'DEMO-1',
      watchPath: 'C:/projects/demo/.orchestrator/jobs',
      state: '4-auto-review',
      title: 'Single snapshot',
    } as TaskInfo;

    service.refresh();

    // First poll: nothing is held yet, so no validator is offered.
    const first = http.expectOne(groupedRequest);
    expect(first.request.headers.has('If-None-Match')).toBe(false);
    first.flush(
      { ...emptyGrouped, autoReview: [task] },
      { headers: { ETag: '"board-v1"' } });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    expect(service.grouped().autoReview).toEqual([task]);

    // Second poll: the held snapshot is offered and the board has not moved.
    service.refresh(true);
    const second = http.expectOne(groupedRequest);
    expect(second.request.headers.get('If-None-Match')).toBe('"board-v1"');
    second.flush(null, { status: 304, statusText: 'Not Modified', headers: { ETag: '"board-v1"' } });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    // The rendered board survives the empty body untouched.
    expect(service.grouped().autoReview).toEqual([task]);
    expect(service.error()).toBeNull();

    // Third poll: the board moved, so a full payload replaces it.
    service.refresh(true);
    const third = http.expectOne(groupedRequest);
    expect(third.request.headers.get('If-None-Match')).toBe('"board-v1"');
    third.flush(emptyGrouped, { headers: { ETag: '"board-v2"' } });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    expect(service.grouped().autoReview).toEqual([]);

    service.refresh(true);
    const fourth = http.expectOne(groupedRequest);
    expect(fourth.request.headers.get('If-None-Match')).toBe('"board-v2"');
    fourth.flush(emptyGrouped);
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
  });

  it('drops the board validator when a response is rejected or fails', () => {
    service.refresh();
    http.expectOne(groupedRequest).flush(emptyGrouped, { headers: { ETag: '"board-v1"' } });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    // An in-flight optimistic persist makes the service discard the snapshot.
    // The rendered board then matches no server tag, so offering one would let
    // the next 304 pin the board to a payload that was never applied.
    service.beginOptimisticPersist();
    service.refresh(true);
    const rejected = http.expectOne(groupedRequest);
    expect(rejected.request.headers.get('If-None-Match')).toBe('"board-v1"');
    rejected.flush(emptyGrouped, { headers: { ETag: '"board-v2"' } });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    service.refresh();
    const afterReject = http.expectOne(groupedRequest);
    expect(afterReject.request.headers.has('If-None-Match')).toBe(false);
    // A failed read leaves nothing to validate against either.
    afterReject.flush(null, { status: 500, statusText: 'Server Error' });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    service.refresh();
    const afterFailure = http.expectOne(groupedRequest);
    expect(afterFailure.request.headers.has('If-None-Match')).toBe(false);
    afterFailure.flush(emptyGrouped);
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
  });

  describe('grouped reads racing push deltas', () => {
    const watchPath = 'C:/projects/demo';
    const original = {
      id: 'job-1', taskKey: `${watchPath}::job-1`, watchPath, state: '2-ready', title: 'Old title',
    } as TaskInfo;
    const deleted = { ...original, id: 'job-2', taskKey: `${watchPath}::job-2`, title: 'Deleted card' };
    const updated = { ...original, state: '3-progress', title: 'New title' };
    const created = { ...original, id: 'job-3', taskKey: `${watchPath}::job-3`, title: 'Created card' };
    const initial = { ...emptyGrouped, ready: [original, deleted] };
    const latest = { ...emptyGrouped, ready: [created], progress: [updated] };
    let handlers: JobsHubHandlers;

    beforeEach(() => {
      const hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;
      service.startLiveUpdates();
      http.expectOne('/api/projects/settings?view=board').flush({});
      handlers = hub.handlers!;
      handlers.reconnected?.();
    });

    afterEach(() => {
      service.stopLiveUpdates();
    });

    function startRead(silent: boolean) {
      service.refresh(silent);
      http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
      return http.expectOne(groupedRequest);
    }

    it.each([false, true])('keeps update, create and delete pushes across a stale 200 (silent=%s)', (silent) => {
      startRead(false).flush(initial, { headers: { ETag: '"board-v1"' } });
      const events: string[] = [];
      service.taskEvents.subscribe(event => events.push(event.kind));
      const stale = startRead(silent);
      expect(stale.request.headers.get('If-None-Match')).toBe('"board-v1"');

      handlers.jobUpdated?.(updated);
      handlers.jobCreated?.(created);
      handlers.jobDeleted?.(deleted);
      http.expectNone(groupedRequest);

      stale.flush(initial, { headers: { ETag: '"board-stale"' } });
      expect(service.jobs()).toEqual([updated, created]);
      expect(service.grouped().progress).toEqual([updated]);
      expect(service.grouped().ready).toEqual([created]);
      expect(events).toEqual(['upserted', 'upserted', 'deleted']);
      expect(service.loading()).toBe(!silent);
      expect(service.error()).toBeNull();

      const reconciliation = http.expectOne(groupedRequest);
      expect(reconciliation.request.headers.has('If-None-Match')).toBe(false);
      const discovered = { ...original, id: 'job-4', taskKey: `${watchPath}::job-4`, title: 'Discovered in reconciliation' };
      reconciliation.flush({ ...latest, ready: [created, discovered] }, { headers: { ETag: '"board-v2"' } });
      expect(service.grouped().ready).toEqual([created, discovered]);
      expect(service.jobs()).toHaveLength(3);
      expect(events).toEqual(['upserted', 'upserted', 'deleted', 'snapshot']);
      expect(service.loading()).toBe(false);
      http.expectNone(groupedRequest);

      const validation = startRead(true);
      expect(validation.request.headers.get('If-None-Match')).toBe('"board-v2"');
      validation.flush(null, { status: 304, statusText: 'Not Modified' });
      expect(service.grouped().ready).toEqual([created, discovered]);
    });

    it('coalesces a raced 304 with a queued reconnect and a pending push hint', () => {
      startRead(false).flush(initial, { headers: { ETag: '"board-v1"' } });
      const stale = startRead(true);
      vi.useFakeTimers();
      try {
        handlers.jobUpdated?.(updated);
        handlers.jobsReordered?.({ projectName: 'demo', lane: '2-ready' });
        handlers.reconnected?.();
        http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
        stale.flush(null, { status: 304, statusText: 'Not Modified', headers: { ETag: '"board-v1"' } });

        const reconciliation = http.expectOne(groupedRequest);
        expect(reconciliation.request.headers.has('If-None-Match')).toBe(false);
        http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
        vi.advanceTimersByTime(1000);
        reconciliation.flush({ ...latest, ready: [deleted] }, { headers: { ETag: '"board-v2"' } });
        http.expectNone(groupedRequest);
        http.expectNone('/api/v1/studio/runner/status');
        expect(service.grouped().progress).toEqual([updated]);
      } finally {
        vi.useRealTimers();
      }

      handlers.jobCreated?.(created);
      const afterIdlePush = startRead(true);
      expect(afterIdlePush.request.headers.has('If-None-Match')).toBe(false);
      afterIdlePush.flush({ ...latest, ready: [deleted, created] });
    });

    it('honours a delete push for a card that has yet to appear in the initial snapshot', () => {
      const stale = startRead(false);
      handlers.jobDeleted?.(deleted);
      stale.flush({ ...emptyGrouped, ready: [deleted] }, { headers: { ETag: '"board-stale"' } });

      expect(service.jobs()).toEqual([]);
      expect(service.grouped().ready).toEqual([]);
      http.expectOne(groupedRequest).flush(emptyGrouped);
      http.expectNone(groupedRequest);
    });

    it.each([false, true])('settles after a raced reconciliation and recovers on the next refresh (silent=%s)', (silent) => {
      const showError = vi.spyOn(TestBed.inject(ErrorDialogService), 'show');
      startRead(false).flush(initial, { headers: { ETag: '"board-v1"' } });
      const stale = startRead(silent);
      handlers.jobUpdated?.(updated);
      stale.flush(initial, { headers: { ETag: '"board-stale"' } });

      const reconciliation = http.expectOne(groupedRequest);
      expect(reconciliation.request.headers.has('If-None-Match')).toBe(false);
      handlers.jobDeleted?.(deleted);
      handlers.jobCreated?.(created);
      reconciliation.flush({ ...latest, ready: [deleted] }, { headers: { ETag: '"board-raced"' } });

      expect(service.jobs()).toEqual([updated, created]);
      expect(service.grouped()).toMatchObject({ ready: [created], progress: [updated] });
      expect(service.loading()).toBe(false);
      expect(service.error()).toBeNull();
      expect(showError).not.toHaveBeenCalled();
      http.expectNone(groupedRequest);

      const next = startRead(true);
      expect(next.request.headers.has('If-None-Match')).toBe(false);
      next.flush(latest, { headers: { ETag: '"board-v2"' } });
      const validation = startRead(true);
      expect(validation.request.headers.get('If-None-Match')).toBe('"board-v2"');
      validation.flush(null, { status: 304, statusText: 'Not Modified' });
    });

    it('honours an independent foreground refresh queued during a raced reconciliation', () => {
      const showError = vi.spyOn(TestBed.inject(ErrorDialogService), 'show');
      const stale = startRead(true);
      handlers.jobCreated?.(created);
      stale.flush(emptyGrouped);
      const reconciliation = http.expectOne(groupedRequest);
      service.refresh();
      http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
      handlers.jobUpdated?.(updated);
      reconciliation.flush({ ...emptyGrouped, ready: [created] });

      expect(service.loading()).toBe(true);
      http.expectOne(groupedRequest).flush({ error: 'Board temporarily unavailable' }, {
        status: 503, statusText: 'Service Unavailable',
      });
      expect(service.jobs()).toEqual([created, updated]);
      expect(service.error()).toBe('Board temporarily unavailable');
      expect(service.loading()).toBe(false);
      expect(showError).toHaveBeenCalledTimes(1);
      http.expectNone(groupedRequest);
    });

    it.each([false, true])('reports a failed reconciliation with the original refresh mode (silent=%s)', (silent) => {
      const showError = vi.spyOn(TestBed.inject(ErrorDialogService), 'show');
      const stale = startRead(silent);
      handlers.jobCreated?.(created);
      stale.flush(emptyGrouped, { headers: { ETag: '"board-stale"' } });
      expect(showError).not.toHaveBeenCalled();
      expect(service.error()).toBeNull();

      http.expectOne(groupedRequest).flush({ error: 'Board temporarily unavailable' }, {
        status: 503, statusText: 'Service Unavailable',
      });
      expect(service.jobs()).toEqual([created]);
      expect(service.error()).toBe('Board temporarily unavailable');
      expect(service.loading()).toBe(false);
      expect(showError).toHaveBeenCalledTimes(silent ? 0 : 1);
      http.expectNone(groupedRequest);

      const retry = startRead(silent);
      expect(retry.request.headers.has('If-None-Match')).toBe(false);
      retry.flush({ ...emptyGrouped, ready: [created] });
      expect(service.error()).toBeNull();
    });
  });

  it.each(['board', 'runner'])('coalesces overlapping refreshes when %s finishes first', (firstEndpoint) => {
    service.refresh();
    const firstGrouped = http.expectOne(groupedRequest);
    const firstRunner = http.expectOne('/api/v1/studio/runner/status');

    service.refresh(true);
    service.refresh(true);
    http.expectNone(groupedRequest);
    http.expectNone('/api/v1/studio/runner/status');

    const finishBoard = () => {
      firstGrouped.flush(emptyGrouped, { headers: { ETag: '"board-v1"' } });
      expect(service.loading()).toBe(false);
      const trailing = http.expectOne(groupedRequest);
      expect(trailing.request.headers.get('If-None-Match')).toBe('"board-v1"');
      trailing.flush(null, { status: 304, statusText: 'Not Modified' });
      http.expectNone(groupedRequest);
    };
    const finishRunner = () => {
      firstRunner.flush({ projects: {} });
      http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
      http.expectNone('/api/v1/studio/runner/status');
    };

    if (firstEndpoint === 'board') {
      finishBoard();
      http.expectNone('/api/v1/studio/runner/status');
      finishRunner();
    } else {
      finishRunner();
      http.expectNone(groupedRequest);
      expect(service.loading()).toBe(true);
      finishBoard();
    }
  });

  it('drains queued foreground refreshes after silent HTTP failures and resets both queues', () => {
    const show = vi.spyOn(TestBed.inject(ErrorDialogService), 'show');
    const runnerUrl = '/api/v1/studio/runner/status';
    const unavailable = { status: 503, statusText: 'Service Unavailable' };
    service.refresh(true);
    const firstGrouped = http.expectOne(groupedRequest);
    const firstRunner = http.expectOne(runnerUrl);

    service.refresh(true);
    service.refresh();
    service.refresh(true);
    http.expectNone(groupedRequest);
    http.expectNone(runnerUrl);
    expect(service.loading()).toBe(true);

    firstGrouped.flush({ error: 'Board temporarily unavailable' }, unavailable);
    firstRunner.flush(null, unavailable);
    expect(service.error()).toBe('Board temporarily unavailable');
    expect(show).not.toHaveBeenCalled();
    expect(service.loading()).toBe(true);

    http.expectOne(runnerUrl).flush(null, unavailable);
    expect(service.error()).toBe('Board temporarily unavailable');
    expect(service.loading()).toBe(true);
    http.expectOne(groupedRequest).flush({ error: 'Board still unavailable' }, unavailable);
    expect(service.error()).toBe('Board still unavailable');
    expect(service.loading()).toBe(false);
    expect(show).toHaveBeenCalledTimes(2);
    expect(show).toHaveBeenNthCalledWith(1, expect.anything(), expect.objectContaining({ source: 'Runner status' }));
    expect(show).toHaveBeenNthCalledWith(2, expect.anything(), expect.objectContaining({ source: 'Board refresh' }));
    http.expectNone(groupedRequest);
    http.expectNone(runnerUrl);

    service.refresh(true);
    service.refresh(true);
    http.expectOne(groupedRequest).flush(emptyGrouped);
    http.expectOne(runnerUrl).flush({ projects: {} });
    expect(service.loading()).toBe(false);
    http.expectOne(groupedRequest).flush(emptyGrouped);
    http.expectOne(runnerUrl).flush(null, unavailable);
    expect(service.error()).toBeNull();
    expect(show).toHaveBeenCalledTimes(2);
  });

  it('keeps reconnects during the boot read to one conditional follow-up', () => {
    const hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;
    service.startLiveUpdates();
    http.expectOne('/api/projects/settings?view=board').flush({});

    // The boot read is in flight when the hub connects, drops and connects again.
    service.refresh();
    const boot = http.expectOne(groupedRequest);
    expect(boot.request.headers.has('If-None-Match')).toBe(false);
    hub.handlers?.reconnected?.();
    hub.handlers?.reconnected?.();
    http.expectNone(groupedRequest);

    boot.flush(emptyGrouped, { headers: { ETag: '"board-boot"' } });
    for (const runner of http.match('/api/v1/studio/runner/status')) runner.flush({ projects: {} });

    // Exactly one trailing read, and it revalidates the snapshot just stored.
    const trailing = http.expectOne(groupedRequest);
    expect(trailing.request.headers.get('If-None-Match')).toBe('"board-boot"');
    trailing.flush(null, { status: 304, statusText: 'Not Modified', headers: { ETag: '"board-boot"' } });
    for (const runner of http.match('/api/v1/studio/runner/status')) runner.flush({ projects: {} });
    http.expectNone(groupedRequest);
    service.stopLiveUpdates();
  });

  describe('the board read of a page (AGT-5641)', () => {
    const card = { id: 'job-1', taskKey: 'C:/projects/demo::job-1', watchPath: 'C:/projects/demo', state: '2-ready', title: 'Card' } as TaskInfo;
    const settings = '/api/projects/settings?view=board';
    const params = () => {
      const request = http.expectOne(groupedRequest);
      for (const runner of http.match('/api/v1/studio/runner/status')) runner.flush({ projects: {} });
      return { request, view: request.request.params.get('view'), full: request.request.params.get('full') };
    };

    it('reads the small board and no settings for a page without cards, and both once for the first page with cards', () => {
      service.readSlimBoard();
      const slim = params();
      expect([slim.view, slim.full]).toEqual(['brief', null]);
      service.startLiveUpdates();
      http.expectNone(settings);
      slim.request.flush({ ...emptyGrouped, ready: [card], laneTotals: { ready: 1 } });
      expect([service.slimBoard(), service.grouped().ready.length]).toEqual([true, 1]);

      service.readBoardCards(false);
      const cards = params();
      expect([cards.view, cards.full]).toEqual([null, null]);
      http.expectOne(settings).flush({});
      cards.request.flush({ ...emptyGrouped, ready: [card] });
      expect(service.slimBoard()).toBe(false);

      // Back on a page without cards the feed keeps them.
      service.readSlimBoard();
      const kept = params();
      expect(kept.view).toBeNull();
      kept.request.flush(emptyGrouped);
      service.stopLiveUpdates();
    });

    it('gives a reader of every card the first read of a filtered board, then pages again', () => {
      const early = vi.fn();
      service.readBoardCards(true);
      service.getFullBoard().subscribe(early);
      const whole = params();
      expect([whole.view, whole.full]).toEqual([null, 'true']);
      whole.request.flush({ ...emptyGrouped, ready: [card] });
      expect(early.mock.calls[0][0].ready).toEqual([expect.objectContaining({ id: 'job-1' })]);
      expect(service.wholeBoard()).toBe(true);
      const late = vi.fn();
      service.getFullBoard().subscribe(late);
      expect(late).toHaveBeenCalledOnce();
      http.expectNone(groupedRequest);

      service.refresh(true);
      const next = params();
      expect(next.full).toBeNull();
      next.request.flush({ ...emptyGrouped, ready: [card], laneTotals: { ready: 1 } });
      expect(service.wholeBoard()).toBe(false);
      service.getFullBoard().subscribe(late);
      http.expectOne(groupedRequest).flush(emptyGrouped);
    });

    it('tells a waiting reader that the read of every card failed, and lets the next one ask itself', () => {
      const failed = vi.fn();
      service.readBoardCards(true);
      service.getFullBoard().subscribe({ error: failed });
      params().request.flush({}, { status: 503, statusText: 'Unavailable' });
      expect(failed).toHaveBeenCalledOnce();
      service.getFullBoard().subscribe();
      expect(params().full).toBe('true');
    });

    it('does not repeat the board on the first connect, but reads it on each later one', () => {
      const hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;
      service.readBoardCards(false);
      service.startLiveUpdates();
      http.expectOne(settings).flush({});
      params().request.flush(emptyGrouped);
      hub.handlers?.reconnected?.();
      http.expectNone(groupedRequest);
      hub.handlers?.reconnected?.();
      params().request.flush(emptyGrouped);
      service.stopLiveUpdates();
    });

    it('reads the board again when the first connect comes late', () => {
      const hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;
      service.readBoardCards(false);
      service.startLiveUpdates();
      http.expectOne(settings).flush({});
      params().request.flush(emptyGrouped);
      const now = vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 11_000);
      hub.handlers?.reconnected?.();
      now.mockRestore();
      params().request.flush(emptyGrouped);
      service.stopLiveUpdates();
    });
  });

  it('calls the file-source history endpoints with encoded paths and source params', () => {
    let historyCount = 0;
    service
      .getTaskFileHistory('demo-job', 'results/review note.md', 'C:/projects/demo', 'workspace')
      .subscribe((entries) => {
        historyCount = entries.length;
      });

    const historyReq = http.expectOne((request) =>
      request.url === '/api/tasks/demo-job/files/results/review%20note.md/history' &&
      request.params.get('watchPath') === 'C:/projects/demo' &&
      request.params.get('scope') === 'workspace');
    historyReq.flush([{ sha: 'abcdef1', at: '2026-06-09T12:00:00Z', message: 'capture', author: 'A', provenance: { source: 'workspace', path: 'results/review note.md' } }]);
    expect(historyCount).toBe(1);

    let version = '';
    service
      .readTaskFileAt('demo-job', 'results/review note.md', 'abcdef1', 'C:/projects/demo', 'workspace')
      .subscribe((text) => {
        version = text;
      });

    const versionReq = http.expectOne((request) =>
      request.url === '/api/tasks/demo-job/files/results/review%20note.md' &&
      request.params.get('watchPath') === 'C:/projects/demo' &&
      request.params.get('scope') === 'workspace' &&
      request.params.get('at') === 'abcdef1');
    expect(versionReq.request.responseType).toBe('arraybuffer');
    versionReq.flush(utf8Buffer('# Old review\n'));
    expect(version).toBe('# Old review\n');
  });

  // ASS-1727: the paged Archive read endpoint. The board's grouped.archive is
  // intentionally empty, so the Archive view reads here. Verify the query is
  // built correctly (offset/limit/trimmed search) and the envelope passes
  // through untouched.
  it('pages the archive endpoint with offset/limit and a trimmed search term', () => {
    let total = -1;
    let ids: string[] = [];
    service.getArchivedTasks({ offset: 50, limit: 25, search: '  migration  ' }).subscribe((res) => {
      total = res.total;
      ids = res.items.map((i) => i.id);
    });

    const req = http.expectOne((request) =>
      request.url === '/api/tasks/archive' &&
      request.params.get('offset') === '50' &&
      request.params.get('limit') === '25' &&
      request.params.get('search') === 'migration');
    req.flush({
      items: [{ id: 'arch-1', taskKey: 't::arch-1', title: 'Archived', state: '7-archive' }],
      total: 873,
      offset: 50,
      limit: 25,
    });

    expect(total).toBe(873);
    expect(ids).toEqual(['arch-1']);
  });

  it('omits empty optional params from the archive query', () => {
    service.getArchivedTasks().subscribe();

    const req = http.expectOne((request) => request.url === '/api/tasks/archive');
    expect(req.request.params.has('offset')).toBe(false);
    expect(req.request.params.has('limit')).toBe(false);
    expect(req.request.params.has('search')).toBe(false);
    expect(req.request.params.has('watchPath')).toBe(false);
    req.flush({ items: [], total: 0, offset: 0, limit: 50 });
  });

  // MC-2 (Concept §4): per-context transcript history. The side sheet derives
  // a `project:<PROJ>` / `task:<PROJ>/<KEY>` context key from navigation and
  // reads it through GET /api/runner/{contextKey}/orchestrator-chat.
  it('reads a project-context transcript by context key', () => {
    let received: string[] = [];
    service.getOrchestratorChatByContext('project:Agent Studio').subscribe((r) => {
      received = r.turns.map((t) => t.text);
    });

    const req = http.expectOne('/api/runner/project:Agent%20Studio/orchestrator-chat');
    expect(req.request.method).toBe('GET');
    req.flush({
      project: 'Agent Studio',
      turns: [{ id: '1', ts: '2026-07-09T00:00:00Z', role: 'user', text: 'board' }],
    });

    expect(received).toEqual(['board']);
  });

  it('reads a task-context transcript with proj + key as separate segments', () => {
    service.getOrchestratorChatByContext('task:Agent Studio/AGT-1916').subscribe();

    const req = http.expectOne('/api/runner/task:Agent%20Studio/AGT-1916/orchestrator-chat');
    expect(req.request.method).toBe('GET');
    req.flush({ project: 'Agent Studio', turns: [] });
  });

  it('sends a task-context message to the streamed turns route of its own thread', () => {
    let turnId = '';
    service
      .sendOrchestratorChatByContext('task:Agent Studio/AGT-1916', { text: 'where do you stand?' })
      .subscribe((accepted) => {
        turnId = accepted.turnId;
      });

    const req = http.expectOne('/api/runner/task:Agent%20Studio/AGT-1916/orchestrator-chat/turns');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ text: 'where do you stand?' });
    req.flush({ contextKey: 'task:Agent Studio/AGT-1916', turnId: 'turn-1', status: 'running' });

    expect(turnId).toBe('turn-1');
  });

  it('replays and stops a streamed turn on the context routes', () => {
    service.getOrchestratorChatTurnEvents('task:Agent Studio/AGT-1916', 'turn-1', 4).subscribe();
    const replay = http.expectOne(request =>
      request.url === '/api/runner/task:Agent%20Studio/AGT-1916/orchestrator-chat/turns/turn-1/events');
    expect(replay.request.method).toBe('GET');
    expect(replay.request.params.get('after')).toBe('4');
    replay.flush({ contextKey: 'task:Agent Studio/AGT-1916', turnId: 'turn-1', status: 'running', lastSeq: 4, droppedEvents: 0, events: [] });

    service.stopOrchestratorChatTurn('task:Agent Studio/AGT-1916', 'turn-1').subscribe();
    const stop = http.expectOne('/api/runner/task:Agent%20Studio/AGT-1916/orchestrator-chat/turns/turn-1/stop');
    expect(stop.request.method).toBe('POST');
    stop.flush({ contextKey: 'task:Agent Studio/AGT-1916', turnId: 'turn-1', status: 'stopped' });
  });

  it('reads a project-scoped orchestrator context digest with safe path encoding', () => {
    let digest = '';
    service.getOrchestratorContextDigest('project:Agent Studio').subscribe(value => {
      digest = value.digest;
    });

    const req = http.expectOne('/api/v1/studio/orchestrator/context/project:Agent%20Studio');
    expect(req.request.method).toBe('GET');
    req.flush({
      contextKey: 'project:Agent Studio',
      capturedAt: '2026-07-11T10:00:00Z',
      digest: 'lanes: ready=2',
      sources: [],
    });

    expect(digest).toBe('lanes: ready=2');
  });

  it('force-refreshes global and task orchestrator context digests explicitly', () => {
    service.refreshOrchestratorContextDigest('global').subscribe();
    const global = http.expectOne('/api/v1/studio/orchestrator/context/global/refresh');
    expect(global.request.method).toBe('POST');
    expect(global.request.body).toBeNull();
    global.flush({
      contextKey: 'global',
      capturedAt: '2026-07-11T10:00:00Z',
      digest: 'workspace',
      sources: [],
    });

    service.refreshOrchestratorContextDigest('task:Agent Studio/AGT-2047').subscribe();
    const task = http.expectOne('/api/v1/studio/orchestrator/context/task:Agent%20Studio/AGT-2047/refresh');
    expect(task.request.method).toBe('POST');
    task.flush({
      contextKey: 'task:Agent Studio/AGT-2047',
      capturedAt: '2026-07-11T10:01:00Z',
      digest: 'task focus',
      sources: [],
    });
  });

  it('sends an operator decision reason through the existing move request', () => {
    service
      .moveJob(
        'AGT-2355',
        '6-completed',
        'C:/projects/demo',
        undefined,
        'Decision icon-source: selected "Keep current glyphs".',
      )
      .subscribe();

    const req = http.expectOne((request) =>
      request.url === '/api/v1/projects/-/tasks/AGT-2355/move'
      && request.params.get('watchPath') === 'C:/projects/demo');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({
      targetState: '6-completed',
      reason: 'Decision icon-source: selected "Keep current glyphs".',
      runIntent: 'revoke',
    });
    req.flush({});
  });

  it('sends the explicit integration override only when requested', () => {
    service
      .moveJob(
        'AGT-2543',
        '6-completed',
        'C:/projects/demo',
        undefined,
        'No delivery branch is expected.',
        true,
      )
      .subscribe();

    const req = http.expectOne((request) =>
      request.url === '/api/v1/projects/-/tasks/AGT-2543/move'
      && request.params.get('watchPath') === 'C:/projects/demo');
    expect(req.request.body).toEqual({
      targetState: '6-completed',
      reason: 'No delivery branch is expected.',
      operatorOverride: true,
      runIntent: 'revoke',
    });
    req.flush({});
  });

  it('sends an explicit steer intent only when the caller requests it', () => {
    service.moveJob('AGT-3021', '2-ready', undefined, undefined, undefined, false, 'steer').subscribe();

    const req = http.expectOne('/api/v1/projects/-/tasks/AGT-3021/move');
    expect(req.request.body).toEqual({ targetState: '2-ready', runIntent: 'steer' });
    req.flush({});
  });

  it('shows the server sentence when a move cannot stop a started merge, and nothing otherwise', () => {
    const sentence = 'This delivery is already being merged into develop. Moving the card does not stop it.';
    const shown = TestBed.inject(NotificationService).notifications;

    service.moveJob('AGT-5487', '5e-escalated').subscribe();
    http.expectOne('/api/v1/projects/-/tasks/AGT-5487/move').flush(null);
    expect(shown()).toEqual([]);

    service.moveJob('AGT-5487', '5e-escalated').subscribe();
    http.expectOne('/api/v1/projects/-/tasks/AGT-5487/move').flush({ message: sentence });
    expect(shown()).toHaveLength(1);
    expect(shown()[0]).toMatchObject({ kind: 'warning', title: 'AGT-5487', message: sentence, durationMs: 0 });

    service.archiveWithOverride('AGT-5488', 'Superseded.').subscribe();
    http.expectOne('/api/v1/projects/-/tasks/AGT-5488/move').flush({ message: sentence });
    expect(shown().map(item => item.title)).toEqual(['AGT-5487', 'AGT-5488']);
  });

  it('queues a batch move and reads its progress by handle', () => {
    const items = [
      { jobId: 'alpha', watchPath: 'C:/projects/demo', targetState: '7-archive' },
      { jobId: 'beta', watchPath: 'C:/projects/demo', targetState: '7-archive' },
    ];
    let batchId = '';

    service.startBatchMove(items).subscribe((job) => { batchId = job.id; });
    const start = http.expectOne('/api/tasks/batch-move');
    expect(start.request.method).toBe('POST');
    expect(start.request.body).toEqual({ items: items.map((item) => ({ ...item, runIntent: 'revoke' })) });
    start.flush({ id: 'batch-123', status: 'queued', total: 2, completed: 0, results: [] });
    expect(batchId).toBe('batch-123');

    service.getBatchMove(batchId).subscribe();
    const progress = http.expectOne('/api/tasks/batch-move/batch-123');
    expect(progress.request.method).toBe('GET');
    progress.flush({ id: batchId, status: 'running', total: 2, completed: 1, results: [] });
  });

  it('preserves an explicit steer intent for a batch move item', () => {
    service.startBatchMove([
      { jobId: 'alpha', watchPath: '/project', targetState: '2-ready', runIntent: 'steer' },
    ]).subscribe();

    const request = http.expectOne('/api/tasks/batch-move');
    expect(request.request.body.items[0].runIntent).toBe('steer');
    request.flush({ id: 'batch-steer', status: 'queued', total: 1, completed: 0, results: [] });
  });
});

describe('orchestratorContextChatSegment', () => {
  it('encodes each id part while preserving the prefix and structural slash', () => {
    expect(orchestratorContextChatSegment('project:Agent Studio')).toBe('project:Agent%20Studio');
    expect(orchestratorContextChatSegment('task:Agent Studio/AGT-1916')).toBe(
      'task:Agent%20Studio/AGT-1916',
    );
  });

  it('encodes a workbench (Dossier) key the same way as a task key, as two route segments', () => {
    expect(orchestratorContextChatSegment('workbench:Agent Studio/AGT-W43')).toBe(
      'workbench:Agent%20Studio/AGT-W43',
    );
  });

  it('falls back to a single encoded segment for unrecognized shapes', () => {
    expect(orchestratorContextChatSegment('global')).toBe('global');
    expect(orchestratorContextChatSegment('task:no-slash')).toBe('task%3Ano-slash');
    expect(orchestratorContextChatSegment('workbench:no-slash')).toBe('workbench%3Ano-slash');
  });
});

function utf8Buffer(value: string): ArrayBuffer {
  const bytes = new TextEncoder().encode(value);
  const buffer = new ArrayBuffer(bytes.byteLength);
  new Uint8Array(buffer).set(bytes);
  return buffer;
}
