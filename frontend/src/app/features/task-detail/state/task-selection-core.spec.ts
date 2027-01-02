import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { HttpRequest, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import type { GroupedJobs, RegistryWorkspaceListItem, TaskInfo } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { JobsHubClient, type JobsHubHandlers } from '../../../services/jobs-hub-client.service';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskSelectionService } from './task-selection.service';
import { TaskDetailPrefetchService } from './task-detail-prefetch.service';
import { CardDeploymentService } from '../../deployments/services/card-deployment.service';
import type { TaskCore } from '../../../models/task-core.model';
import { LayoutPanesService } from '../services/layout-panes.service';
import { TaskResourceStatusComponent } from '../components/task-resource-status/task-resource-status.component';

const projectNames: Record<string, string> = { 'PROJ-A': 'Alpha', 'PROJ-B': 'Beta' };

function makeCore(projectId: string, id: string, overrides: Partial<TaskCore> = {}): TaskCore {
  return {
    state: 'ready',
    projectId,
    projectName: projectNames[projectId],
    id,
    // The server's core taskKey is the board record's taskKey.
    taskKey: `C:/${projectNames[projectId]}::${id}`,
    watchPath: `C:/${projectNames[projectId]}`,
    folderPath: `C:/${projectNames[projectId]}/${id}`,
    key: null,
    title: `${projectNames[projectId]} ${id}`,
    kind: 'task',
    taskType: 'chore',
    lane: '5-human-review',
    enteredLaneAt: '2026-09-28T10:00:00Z',
    order: 0,
    mode: 'coding',
    released: false,
    pendingIntent: false,
    pins: { modelExplicit: false, thinkingLevelExplicit: false, allowWebAccess: false, noBranchExpected: false },
    actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
    blocking: { dependencyBlocked: false, dependencyState: 'ready', dependencies: [], dependsOn: [], blockedBy: [] },
    runtime: { location: 'none', leaseState: 'none' },
    runtimeVersion: 'r0',
    statusSummary: { state: 'missing', originalBytes: 0 },
    prompt: { state: 'ready', text: `prompt of ${id}`, originalBytes: 12 },
    timeline: { state: 'missing', events: [], originalBytes: 0 },
    coreVersion: '1',
    ...overrides,
  };
}

class JobsHubClientStub {
  readonly connected = signal(false);
  handlers: JobsHubHandlers | null = null;
  start(handlers: JobsHubHandlers): void { this.handlers = handlers; }
  stop(): void { return undefined; }
}

const grouped = (r: HttpRequest<unknown>) => r.url === '/api/v1/studio/board';
const anyCore = (r: HttpRequest<unknown>) => r.url.endsWith('/core');
const core = (project: string, id: string) => (r: HttpRequest<unknown>) =>
  r.url === `/api/tasks/${id}/core` && r.params.get('project') === project;
const freshDetail = (r: HttpRequest<unknown>) => /^\/api\/tasks\/[^/]+$/.test(r.url);
const anyResource = (r: HttpRequest<unknown>) => r.url.includes('/details/');

function task(project: 'Alpha' | 'Beta', id: string, order: number): TaskInfo {
  const watchPath = `C:/${project}`;
  return {
    id, taskKey: `${watchPath}::${id}`, key: `${project.toUpperCase()}-${order}`, title: `${project} ${id}`,
    state: '5-human-review', order, watchPath, projectName: project, model: 'sonnet', modelExplicit: true,
    cliType: 'claude', useOwnSession: null, execution: null,
  } as unknown as TaskInfo;
}

/**
 * AGT-2956 navigation contract on the AGT-2955 core-first selection: a task
 * switch reads missing cores through the shared cache, warms the next
 * two pager cores, reads fresh acceptance detail for Human Review, and
 * revalidates the painted core when the board store says it changed.
 */
describe('TaskSelectionService · board record reuse', () => {
  let selection: TaskSelectionService;
  let tasks: TaskService;
  let cache: TaskDetailPrefetchService;
  let hub: JobsHubClientStub;
  let http: HttpTestingController;

  const lane = ['a', 'b', 'c', 'd'].map((id, i) => task('Alpha', id, i));
  const betaTwin = task('Beta', 'a', 0);

  beforeEach(async () => {
    // Retry and lookahead horizons are virtual; HTTP requests remain explicitly answered.
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => setTimeout(() => cb(0), 0));
    sessionStorage.clear();
    localStorage.clear();
    history.replaceState(null, '', '/');
    await TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: JobsHubClient, useClass: JobsHubClientStub },
        { provide: CardDeploymentService, useValue: { observe: () => undefined, badges: () => [] } },
        LayoutPanesService,
      ],
    }).compileComponents();
    selection = TestBed.inject(TaskSelectionService);
    tasks = TestBed.inject(TaskService);
    cache = TestBed.inject(TaskDetailPrefetchService);
    hub = TestBed.inject(JobsHubClient) as unknown as JobsHubClientStub;
    http = TestBed.inject(HttpTestingController);
    TestBed.inject(ProjectLookupService).setWorkspaces([{
      id: 'WS', displayName: 'WS', projects: [
        { id: 'PROJ-A', displayName: 'Alpha', shortCode: 'ALP', storageLocation: 'C:/Alpha' },
        { id: 'PROJ-B', displayName: 'Beta', shortCode: 'BET', storageLocation: 'C:/Beta' },
      ],
    }] as unknown as RegistryWorkspaceListItem[]);
    tasks.grouped.set({ humanReview: [...lane, betaTwin] } as unknown as GroupedJobs);
    tasks.jobs.set([...lane, betaTwin]);
    tasks.startLiveUpdates();
    http.expectOne('/api/projects/settings?view=board').flush({});
  });

  afterEach(() => {
    try {
      tasks.stopLiveUpdates();
      selection.closeDetail();
      // Enrichment of the selected task is covered by task-selection-url.service.spec.ts.
      http.match(anyResource).filter(r => !r.cancelled)
        .forEach(r => r.flush(null, { status: 503, statusText: 'Unavailable' }));
      http.match(freshDetail).filter(r => !r.cancelled)
        .forEach(r => r.flush(null, { status: 503, statusText: 'Unavailable' }));
      http.verify();
    } finally {
      vi.clearAllTimers();
      vi.useRealTimers();
      vi.unstubAllGlobals();
      TestBed.resetTestingModule();
      // The lane pager persists its snapshot; never leak it into later specs.
      sessionStorage.clear();
      localStorage.clear();
      history.replaceState(null, '', '/');
    }
  });

  function open(info: TaskInfo): void {
    selection.openDetail(info);
    TestBed.tick();
  }

  it('retries an interrupted design read, updates the choice and stops checking once answered', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    const decision = { id: 'DEC-AGT-5074', kind: 'design.rule.change', question: 'Accept the rule?',
      message: 'A decision is required.', choice: null, blocksAcceptance: true };
    http.expectOne(freshDetail).flush({ info: { ...lane[0], designDecisions: [decision] } });
    await paintDocuments();
    vi.advanceTimersByTime(30_000);
    http.expectOne(freshDetail).flush(null, { status: 503, statusText: 'Unavailable' });
    expect(selection.selected()?.info.designDecisions?.[0].blocksAcceptance).toBe(true);
    vi.advanceTimersByTime(30_000);
    http.expectOne(freshDetail).flush({ info: { ...lane[0],
      designDecisions: [{ ...decision, choice: 'accept', blocksAcceptance: false }] } });
    expect(selection.selected()?.info.designDecisions?.[0].choice).toBe('accept');
    vi.advanceTimersByTime(30_000);
    http.expectNone(freshDetail);
    answerLookahead();
  });

  it('cancels the pending design refresh when the card closes', () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    http.expectOne(freshDetail).flush({ info: { ...lane[0], designDecisions: [{ blocksAcceptance: true }] } });
    selection.closeDetail();
    vi.advanceTimersByTime(30_000);
    http.expectNone(freshDetail);
  });

  it('holds stale board integration until fresh detail arrives and ignores cached Git integration', async () => {
    open({ ...lane[0], integration: { status: 'pending', integrationBranch: 'develop' } } as TaskInfo);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    expect(selection.detailPreview()?.integration).toBeNull();

    const detailRequest = http.expectOne(freshDetail);
    expect(detailRequest.request.params.get('project')).toBe('PROJ-A');
    detailRequest.flush({ info: { ...lane[0], integration: {
      status: 'not-applicable', integrationBranch: 'develop', deliveryRef: null,
      sha: null, detail: 'Nothing to integrate',
    } } });
    expect(selection.detailPreview()?.integration?.status).toBe('not-applicable');

    await vi.waitFor(() => expect(selection.resourceStates().documents.phase).toBe('loading'));
    const documents = http.match(anyResource);
    expect(documents).toHaveLength(2);
    for (const request of documents) request.flush({
      id: 'a', taskKey: lane[0].taskKey, projectId: 'PROJ-A', attemptId: null,
      coreVersion: '1', resource: 'documents', version: '1', computedAt: null,
      state: 'ready', reason: null,
      data: { name: request.request.params.get('name'), markdown: '', summaryState: null },
    });
    expect(selection.selected()?.info.integration?.status).toBe('not-applicable');

    selection.loadResource('git');
    http.expectOne(r => r.url.endsWith('/a/details/git')).flush({
      id: 'a', taskKey: lane[0].taskKey, projectId: 'PROJ-A', attemptId: null,
      coreVersion: '1', resource: 'git', version: '1', computedAt: null,
      state: 'ready', reason: null,
      data: { integration: { status: 'pending', integrationBranch: 'develop' },
        mergeSignal: null, publishSignal: null, testEvidence: null, commit: null,
        commits: [], provenance: null },
    });
    expect(selection.selected()?.info.integration?.status).toBe('not-applicable');
  });

  it('AGT-5275: the core read carries the goal link into the painted detail', () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a', { goal: { key: 'ALP-G3', milestone: 'M2' } }));
    expect(selection.detailPreview()?.goal).toEqual({ key: 'ALP-G3', milestone: 'M2' });

    selection.closeDetail();
    open(lane[1]);
    http.expectOne(core('PROJ-A', 'b')).flush(makeCore('PROJ-A', 'b'));
    expect(selection.detailPreview()?.goal ?? null).toBeNull();
  });

  const gradedNotice = 'graded by release 20261105T1059Z-review-b9a3a90d6895 (commit b9a3a90), '
    + 'which differs from Stable 0.9.5 (38b28d1)';
  const gradedProjection = {
    attempts: [{ plane: 'Remote', attemptId: 'review_bh3', outcome: 'Pass', buildTestsResult: 'passed',
      aspects: [], reportRef: 'remote-review-grade-review_bh3.md', workerReleaseStable: gradedNotice }],
  };
  const reviewReply = (state: string, reviewProjection: unknown) => ({
    id: 'a', taskKey: lane[0].taskKey, projectId: 'PROJ-A', attemptId: null,
    coreVersion: '1', resource: 'review', version: state, computedAt: null,
    state, reason: state === 'ready' ? null : 'review-projection-pending',
    data: { reviewProjection, evidence: null },
  });
  const latestNotice = () =>
    selection.selected()?.info.reviewProjection?.attempts?.[0]?.workerReleaseStable ?? null;

  /** `match` consumes what it finds, so keep the first live request it sees. */
  async function nextRequest(predicate: (r: HttpRequest<unknown>) => boolean, timeout = 1_000) {
    let found: ReturnType<HttpTestingController['expectOne']> | undefined;
    await vi.waitFor(() => {
      found ??= http.match(predicate).find(r => !r.cancelled);
      expect(found).toBeDefined();
    }, { timeout });
    return found!;
  }

  async function paintDocuments(): Promise<void> {
    await vi.waitFor(() => expect(selection.resourceStates().documents.phase).toBe('loading'));
    for (const request of http.match(r => r.url.endsWith('/details/documents'))) request.flush({
      id: 'a', taskKey: lane[0].taskKey, projectId: 'PROJ-A', attemptId: null,
      coreVersion: '1', resource: 'documents', version: '1', computedAt: null,
      state: 'ready', reason: null,
      data: { name: request.request.params.get('name'), markdown: '', summaryState: null },
    });
  }

  it('AGT-3845: the Human Review acceptance read paints the grading-release notice', async () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    http.expectOne(freshDetail).flush({ info: { ...lane[0], reviewProjection: gradedProjection } });
    await paintDocuments();
    expect(latestNotice()).toBe(gradedNotice);
  });

  it('AGT-3845: a pending review projection is re-read until it carries the grade', async () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    http.expectOne(freshDetail).flush({ info: { ...lane[0] } });
    await paintDocuments();
    const reviewRead = (r: HttpRequest<unknown>) => r.url.endsWith('/a/details/review');
    (await nextRequest(reviewRead)).flush(reviewReply('stale', null));
    expect(selection.resourceStates().review).toEqual({ phase: 'stale', reason: 'review-projection-pending' });
    expect(latestNotice()).toBeNull();

    (await nextRequest(reviewRead, 4_000)).flush(reviewReply('ready', gradedProjection));
    expect(selection.resourceStates().review.phase).toBe('ready');
    expect(latestNotice()).toBe(gradedNotice);
    answerLookahead();
  });

  it('AGT-5127: the review banner stays steady while repeated re-reads answer the same stale state', async () => {
    TestBed.inject(LayoutPanesService).activePane.set('brief');
    const banner = TestBed.createComponent(TaskResourceStatusComponent);
    const shown = () => {
      banner.detectChanges();
      return (banner.nativeElement as HTMLElement).querySelector('[data-resource="review"]')?.textContent ?? null;
    };
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    http.expectOne(freshDetail).flush({ info: { ...lane[0] } });
    await paintDocuments();
    const reviewRead = (r: HttpRequest<unknown>) => r.url.endsWith('/a/details/review');
    for (let poll = 0; poll < 4; poll++) {
      const read = await nextRequest(reviewRead, 20_000);
      // The re-read is in flight: the banner keeps the last answered state.
      if (poll > 0) {
        expect(shown()).toContain('Review information unavailable');
        expect(shown()).toContain('The review projection is still warming.');
      }
      read.flush(reviewReply('stale', null));
      expect(shown()).toContain('Review information unavailable');
      expect(shown()).toContain('The review projection is still warming.');
    }

    // In flight once more, then ready: the banner disappears.
    const last = await nextRequest(reviewRead, 20_000);
    expect(shown()).toContain('Review information unavailable');
    last.flush(reviewReply('ready', gradedProjection));
    expect(shown()).toBeNull();
    answerLookahead();
  });


  it('AGT-3845: a lane-move detail with review evidence pending is read again until it carries the grade', async () => {
    // The shell paints the moved card's full detail at once; the settled
    // review's grade report is written right after the move.
    const token = selection.bumpOpenDetailToken();
    selection.setSelectedFromAdvance({
      info: { ...lane[0], reviewEvidencePending: true, reviewProjection: { attempts: [] } },
      promptMarkdown: null, promptHistory: [], titleHistory: [], statusMarkdown: null,
      contextUsage: null, log: [], summaryState: null, reviewEvidence: [],
    } as unknown as Parameters<TaskSelectionService['setSelectedFromAdvance']>[0], token);
    expect(latestNotice()).toBeNull();
    const reread = (r: HttpRequest<unknown>) => r.url === `/api/v1/projects/-/tasks/${lane[0].id}`;
    (await nextRequest(reread, 4_000)).flush({ info: { ...lane[0], reviewEvidencePending: false,
      reviewProjection: gradedProjection } });
    expect(latestNotice()).toBe(gradedNotice);
    await vi.advanceTimersByTimeAsync(3_500);
    expect(http.match(reread)).toHaveLength(0);
    answerLookahead();
  });

  /** Answer every live lookahead core; aborted lookahead is dropped. */
  function answerLookahead(): string[] {
    const requests = http.match(anyCore).filter(r => !r.cancelled);
    for (const r of requests) r.flush(makeCore(r.request.params.get('project')!, r.request.url.split('/')[3]));
    return requests.map(r => r.request.url);
  }

  async function waitForLookahead(): Promise<void> {
    TestBed.tick();
    await vi.advanceTimersByTimeAsync(1650);
    TestBed.tick();
  }

  it('board -> A -> B -> board reads each core once and never the grouped board', async () => {
    const board = tasks.grouped();

    open(lane[0]);
    const pinnedCore = makeCore('PROJ-A', 'a');
    pinnedCore.pins.pinMode = 'hard';
    http.expectOne(core('PROJ-A', 'a')).flush(pinnedCore);
    expect(selection.selectedCore()).toMatchObject({ id: 'a', projectId: 'PROJ-A' });
    expect(selection.detailPreview()?.pinMode).toBe('hard');
    await waitForLookahead();
    expect(answerLookahead()).toEqual(['/api/tasks/b/core', '/api/tasks/c/core']);

    open(lane[1]);
    // B was warmed by the lookahead: painted at once, no request.
    expect(selection.selectedCore()).toMatchObject({ id: 'b' });
    http.expectNone(core('PROJ-A', 'b'));
    answerLookahead();

    selection.closeDetail();
    expect(selection.selectedCore()).toBeNull();
    http.expectNone(grouped);
    // The board store was never replaced: filters, sort and scroll render
    // from the same resident snapshot.
    expect(tasks.grouped()).toBe(board);
  });

  it('pager steps reuse visited and lookahead cores without a request', async () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    await waitForLookahead();
    answerLookahead();

    selection.pagerStep(1);
    TestBed.tick();
    expect(selection.selectedCore()).toMatchObject({ id: 'b' });
    // Window is now c, d: c is resident, only d is requested.
    await waitForLookahead();
    expect(answerLookahead()).toEqual(['/api/tasks/d/core']);

    selection.pagerStep(-1);
    TestBed.tick();
    expect(selection.selectedCore()).toMatchObject({ id: 'a' });
    http.expectNone(anyCore);
    http.expectNone(grouped);
  });

  it('A -> D -> A aborts the superseded reads and paints only A', () => {
    open(lane[0]);
    const firstA = http.expectOne(core('PROJ-A', 'a'));
    answerLookahead();
    open(lane[3]);
    const coreD = http.expectOne(core('PROJ-A', 'd'));
    expect(firstA.cancelled).toBe(true);
    open(lane[0]);
    expect(coreD.cancelled).toBe(true);

    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    expect(selection.selectedCore()).toMatchObject({ id: 'a' });
    expect(cache.peekCore('PROJ-A', 'd')).toBeNull();
    answerLookahead();
    http.expectNone(grouped);
  });

  it('identical slugs in two projects select two different cores', () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a', { title: 'alpha a' }));
    answerLookahead();
    open(betaTwin);
    expect(selection.selectedCore()).toBeNull();
    http.expectOne(core('PROJ-B', 'a')).flush(makeCore('PROJ-B', 'a', { title: 'beta a' }));
    expect(selection.selectedCore()?.title).toBe('beta a');
    expect(cache.peekCore('PROJ-A', 'a')?.title).toBe('alpha a');
  });

  it('reconnect revalidates the visible core conditionally without dropping it', () => {
    hub.handlers?.reconnected?.(); // the first connect
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a', {
      pins: { model: 'sonnet', modelExplicit: true, cliType: 'claude', thinkingLevelExplicit: false,
        allowWebAccess: false, noBranchExpected: false },
    }), { headers: { ETag: '"core-a"' } });
    answerLookahead();
    const painted = selection.selectedCore();

    hub.handlers?.reconnected?.();
    // Reconnect is an actual invalidation: the board resync still runs.
    http.expectOne(grouped).flush({ humanReview: [...lane, betaTwin], gitStateAt: null, stale: false });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });
    expect(selection.selectedCore()).toBe(painted);
    const revalidate = http.match(core('PROJ-A', 'a'));
    expect(revalidate).toHaveLength(1);
    expect(revalidate[0].request.headers.get('If-None-Match')).toBe('"core-a"');
    revalidate[0].flush(null, { status: 304, statusText: 'Not Modified' });
    expect(selection.selectedCore()).toMatchObject({ id: 'a' });
    expect(cache.isCoreCurrent('PROJ-A', 'a')).toBe(true);
    answerLookahead();
  });

  it('a grouped pin change revalidates the selected core once', () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a', {
      pins: { model: 'sonnet', modelExplicit: true, cliType: 'claude', thinkingLevelExplicit: false,
        allowWebAccess: false, noBranchExpected: false },
    }), { headers: { ETag: '"core-a1"' } });
    answerLookahead();

    tasks.refresh(true);
    http.expectOne(grouped).flush({ humanReview: [{ ...lane[0], model: 'opus' }, ...lane.slice(1), betaTwin],
      gitStateAt: null, stale: false });
    http.expectOne('/api/v1/studio/runner/status').flush({ projects: {} });

    const revalidate = http.expectOne(core('PROJ-A', 'a'));
    expect(revalidate.request.headers.get('If-None-Match')).toBe('"core-a1"');
    revalidate.flush(makeCore('PROJ-A', 'a', {
      pins: { model: 'opus', modelExplicit: true, cliType: 'claude', thinkingLevelExplicit: false,
        allowWebAccess: false, noBranchExpected: false },
    }));
    expect(selection.selectedCore()?.pins.model).toBe('opus');
    http.expectNone(core('PROJ-A', 'a'));
  });

  it('a push during the selected read triggers one conditional revalidation', () => {
    open(lane[0]);
    const first = http.expectOne(core('PROJ-A', 'a'));
    hub.handlers?.jobUpdated?.({ ...lane[0], title: 'renamed' });
    first.flush(makeCore('PROJ-A', 'a'), { headers: { ETag: '"core-a1"' } });
    // The raced reply paints, but is not trusted as current.
    expect(selection.selectedCore()).toMatchObject({ id: 'a', title: 'Alpha a' });
    const revalidate = http.expectOne(core('PROJ-A', 'a'));
    expect(revalidate.request.headers.get('If-None-Match')).toBe('"core-a1"');
    revalidate.flush(makeCore('PROJ-A', 'a', { title: 'renamed' }), { headers: { ETag: '"core-a2"' } });
    expect(selection.selectedCore()?.title).toBe('renamed');
    http.expectNone(core('PROJ-A', 'a'));
    answerLookahead();
  });

  it('a deleted selected task revokes its core content', () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    answerLookahead();

    hub.handlers?.jobDeleted?.({ id: 'a', watchPath: 'C:/Alpha' });
    expect(cache.peekCore('PROJ-A', 'a')).toBeNull();
    http.expectOne(core('PROJ-A', 'a')).flush({ state: 'missing' }, { status: 404, statusText: 'Not Found' });
    expect(selection.selectedCore()).toBeNull();
    expect(selection.selected()).toBeNull();
    expect(selection.detailLoadError()).not.toBeNull();
  });

  it('denied access shows no core and evicts the project', () => {
    cache.getCore('PROJ-A', 'b', lane[1].taskKey).subscribe();
    http.expectOne(core('PROJ-A', 'b')).flush(makeCore('PROJ-A', 'b'));
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(null, { status: 403, statusText: 'Forbidden' });
    expect(selection.selectedCore()).toBeNull();
    expect(selection.detailLoadError()).not.toBeNull();
    expect(cache.peekCore('PROJ-A', 'b')).toBeNull();
    for (const r of http.match(anyCore)) r.flush(null, { status: 403, statusText: 'Forbidden' });
  });

  it('a project removed from the registry evicts and revokes the visible core', () => {
    open(lane[0]);
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a'));
    answerLookahead();

    TestBed.inject(ProjectLookupService).setWorkspaces([{
      id: 'WS', displayName: 'WS', projects: [{ id: 'PROJ-B', displayName: 'Beta', storageLocation: 'C:/Beta' }],
    }] as unknown as RegistryWorkspaceListItem[]);
    TestBed.tick();
    expect(cache.peekCore('PROJ-A', 'a')).toBeNull();
    // The revalidation is answered by the server's access check.
    for (const r of http.match(anyCore)) r.flush(null, { status: 403, statusText: 'Forbidden' });
    expect(selection.selectedCore()).toBeNull();
  });

  it('removing one project ID evicts its core even when another project has the same display name', () => {
    cache.getCore('PROJ-A', 'a', lane[0].taskKey).subscribe();
    cache.getCore('PROJ-B', 'a', betaTwin.taskKey).subscribe();
    http.expectOne(core('PROJ-A', 'a')).flush(makeCore('PROJ-A', 'a', { projectName: 'Shared' }));
    http.expectOne(core('PROJ-B', 'a')).flush(makeCore('PROJ-B', 'a', { projectName: 'Shared' }));

    TestBed.inject(ProjectLookupService).setWorkspaces([{
      id: 'WS', displayName: 'WS', projects: [{ id: 'PROJ-B', displayName: 'Shared', storageLocation: 'C:/Beta' }],
    }] as unknown as RegistryWorkspaceListItem[]);
    TestBed.tick();

    expect(cache.peekCore('PROJ-A', 'a')).toBeNull();
    expect(cache.peekCore('PROJ-B', 'a')).not.toBeNull();
  });
});
