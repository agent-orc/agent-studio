import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { PostMergeCoverage } from '../../../../models/task.model';
import { ProjectOperationsComponent } from './project-operations';
import { ratio, type ProjectOperations } from './project-operations.model';

const snapshot: ProjectOperations = {
  project: 'demo', since: '2026-09-20T00:00:00Z', until: '2026-10-20T00:00:00Z',
  environments: [{ environment: { id: 'prod', name: 'Production', kind: 'production' },
    telemetryAvailable: false, metrics: null,
    markers: [{ deploymentId: 'run-1', releaseId: 'rel-1', version: '2026.10.20.1',
      atUtc: '2026-10-20T00:00:00Z', trigger: 'rollback', state: 'succeeded', cardKeys: ['CARD-1'] }] }],
  dora: { successfulProductionDeploys: 2, deploysPerWeek: 0.5, medianCardToProductionHours: 12,
    cardsMeasured: 2, changeFailureRate: 0.25, medianRecoveryHours: 3, recoveriesMeasured: 1 },
};

describe('ProjectOperationsComponent', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectOperationsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  it('shows host restarts and crash output when application telemetry is absent', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/projects/demo/deploy/operations').flush({
      ...snapshot, environments: [{ ...snapshot.environments[0], observed: {
        state: 'crash-loop', restarts: 102, crashOutput: ['FATAL: missing configuration'],
      } }],
    });
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('[data-testid="operations-host-restarts"]')?.textContent).toContain('102');
    expect(host.querySelector('[data-testid="operations-crash-output"]')?.textContent).toContain('FATAL: missing configuration');
    expect(host.querySelector<HTMLElement>('[data-testid="operations-host-state"]')?.dataset['tone']).toBe('danger');
  });

  it('shows slow traces, their span waterfall, and a log link to the same trace', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.match('/api/develop-states').forEach(request => request.flush([]));
    requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
    await fixture.whenStable();
    fixture.componentInstance.searchTraces();
    requests.expectOne(req => req.url.endsWith('/environments/prod/telemetry/traces')).flush([
      { traceId: '11111111111111111111111111111111', startedAt: '2026-10-20T00:00:00Z',
        durationMs: 900, failed: true, name: 'GET /checkout', spanCount: 2 },
    ]);
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('GET /checkout');
    fixture.componentInstance.search();
    requests.expectOne(req => req.url.endsWith('/deploy/operations/logs')).flush({ telemetryAvailable: true,
      lines: [{ at: '2026-10-20T00:00:00Z', level: 'ERROR', message: 'Timeout', releaseId: null,
        traceId: '11111111111111111111111111111111' }] });
    await fixture.whenStable();
    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('[data-testid="operations-log-trace"]')!.click();
    requests.expectOne(req => req.url.endsWith('/traces/11111111111111111111111111111111')).flush([
      { spanId: '2222222222222222', parentSpanId: null, name: 'GET /checkout', kind: 'SERVER',
        startedAt: '2026-10-20T00:00:00Z', durationMs: 900, failed: true, attributes: {} },
      { spanId: '3333333333333333', parentSpanId: '2222222222222222', name: 'inventory HTTP', kind: 'CLIENT',
        startedAt: '2026-10-20T00:00:00.100Z', durationMs: 780, failed: true, attributes: {} },
    ]);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelectorAll('[data-testid="operations-span-waterfall"] li')).toHaveLength(2);
    expect(host.textContent).toContain('inventory HTTP');
  });

  it('shows the overdue post-merge window with its admission reason', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.expectOne('/api/develop-states').flush([{ project: 'demo', pendingWindow: {
      starved: true, openedAtUtc: '2026-11-22T00:00:00Z', admissionReason: '2 occupied slots',
    } }]);
    requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
    await fixture.whenStable();
    const alert = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="operations-starved-window"]');
    expect(alert?.textContent).toContain('Post-merge tests overdue');
    expect(alert?.textContent).toContain('2 occupied slots');
  });

  it('keeps an overdue nightly separate from the missing post-merge warning across refreshes', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    const host = fixture.nativeElement as HTMLElement;
    const coverage: PostMergeCoverage = {
      project: 'demo', strategy: 'fast', state: 'missing', developTipSha: 'a'.repeat(40),
      lastReportedTipSha: null, lastReportedAtUtc: null, missing: true,
      message: 'No post-merge run was ever reported for demo, while develop moved to aaaaaaaaaaaa.',
    };
    async function respond(postMergeCoverage: PostMergeCoverage) {
      requests.match('/api/develop-states').forEach(request => request.flush([]));
      requests.expectOne('/api/projects/demo/testing').flush({ strategy: 'fast', postMergeCoverage });
      requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
      await fixture.whenStable();
    }
    await respond(coverage);
    const warning = () => host.querySelector('[data-testid="operations-post-merge-warning"]');
    expect(warning()?.textContent).toContain('No post-merge run was ever reported for demo');
    expect(warning()?.querySelector('a')?.getAttribute('href')).toBe('#/projects/demo/settings/review');

    fixture.componentInstance.load('demo');
    const current: PostMergeCoverage = { ...coverage, state: 'current', missing: false, message: 'covered' };
    const overdue = { ...current, lastNightlyResultAtUtc: '2026-10-19T02:15:00Z', nightlyOverdue: true };
    await respond(overdue);
    expect(fixture.componentInstance.postMergeCoverage()).toEqual(overdue);
    expect(warning()).toBeNull();

    fixture.componentInstance.load('demo');
    await respond({ ...current, lastNightlyResultAtUtc: null, nightlyOverdue: false });
    expect(fixture.componentInstance.postMergeCoverage()?.nightlyOverdue).toBe(false);
    expect(fixture.componentInstance.postMergeCoverage()?.lastNightlyResultAtUtc).toBeNull();
    expect(warning()).toBeNull();

    fixture.componentInstance.load('demo');
    await respond(current);
    expect(fixture.componentInstance.postMergeCoverage()?.nightlyOverdue).toBeUndefined();
    expect(fixture.componentInstance.postMergeCoverage()?.lastNightlyResultAtUtc).toBeUndefined();
    expect(warning()).toBeNull();
  });

  it('shows unavailable telemetry without invented numbers and links a rollback to release and card', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).match('/api/develop-states').forEach(request => request.flush([]));
    TestBed.inject(HttpTestingController).expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.textContent).toContain('Telemetry is turned off in this Studio');
    expect(host.textContent).toContain('rollback · succeeded');
    expect(host.querySelector<HTMLElement>('[data-testid="operations-marker-state"]')?.dataset['tone']).toBe('success');
    expect(host.textContent).toContain('0.5 per week');
    expect(host.textContent).toContain('25%');
    const releases: string[] = [];
    const cards: string[] = [];
    fixture.componentInstance.openRelease.subscribe(id => releases.push(id));
    fixture.componentInstance.openCard.subscribe(id => cards.push(id));
    host.querySelector<HTMLButtonElement>('[data-testid="operations-release-rel-1"]')!.click();
    [...host.querySelectorAll<HTMLButtonElement>('.project-operations__markers button')][1].click();
    expect(releases).toEqual(['rel-1']);
    expect(cards).toEqual(['CARD-1']);
  });

  it('passes environment, time, level, release and text filters to bounded log search', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.match('/api/develop-states').forEach(request => request.flush([]));
    requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
    await fixture.whenStable();
    const view = fixture.componentInstance;
    view.since.set('2026-10-19T10:00'); view.until.set('2026-10-20T10:00');
    view.level.set('error'); view.release.set('rel-1'); view.searchText.set('timeout');
    view.search();
    const request = requests.expectOne(req => req.url.endsWith('/deploy/operations/logs'));
    expect(request.request.params.get('environmentId')).toBe('prod');
    expect(request.request.params.get('since')).toContain('2026-10-19');
    expect(request.request.params.get('until')).toContain('2026-10-20');
    expect(request.request.params.get('level')).toBe('error');
    expect(request.request.params.get('releaseId')).toBe('rel-1');
    expect(request.request.params.get('text')).toBe('timeout');
    request.flush({ telemetryAvailable: false, lines: [] });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="operations-logs-empty"]')).not.toBeNull();
  });

  it('opens the incident window from an Operations link', async () => {
    const previousHash = window.location.hash;
    window.history.replaceState(null, '', '#/projects/PROJ-002/deploy?view=operations&environmentId=prod&since=2026-10-19T08%3A00%3A00Z');
    try {
      const fixture = TestBed.createComponent(ProjectOperationsComponent);
      fixture.componentRef.setInput('projectName', 'demo');
      fixture.detectChanges();
      const requests = TestBed.inject(HttpTestingController);
      requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
      const logs = requests.expectOne(req => req.url.endsWith('/deploy/operations/logs'));
      expect(logs.request.params.get('environmentId')).toBe('prod');
      expect(logs.request.params.get('since')).toBe('2026-10-19T08:00:00.000Z');
      logs.flush({ telemetryAvailable: true, lines: [] });
      fixture.destroy();
    } finally {
      window.history.replaceState(null, '', previousHash || '/');
    }
  });

  it('marks the after-merge run that a link names and says when it is gone', async () => {
    const previousHash = window.location.hash;
    window.history.replaceState(null, '', '#/projects/PROJ-002/deploy?view=operations&run=run-2');
    const previousScroll = Object.getOwnPropertyDescriptor(Element.prototype, 'scrollIntoView');
    const scrolled: (string | null)[] = [];
    Object.defineProperty(Element.prototype, 'scrollIntoView', {
      configurable: true, value(this: Element) { scrolled.push(this.getAttribute('data-run')); },
    });
    try {
      const fixture = TestBed.createComponent(ProjectOperationsComponent);
      fixture.componentRef.setInput('projectName', 'demo');
      fixture.detectChanges();
      const run = (id: string) => ({ id, kind: 'window', status: 'red', tipSha: 'a'.repeat(40), startedAtUtc: '2026-12-24T09:00:00Z', executionHost: null });
      TestBed.inject(HttpTestingController).expectOne('/api/projects/demo/post-merge-runs').flush([run('run-1'), run('run-2')]);
      fixture.detectChanges();
      const host = fixture.nativeElement as HTMLElement;
      expect([...host.querySelectorAll('tr[aria-current]')].map(row => row.getAttribute('data-run'))).toEqual(['run-2']);
      expect(host.querySelector('[data-testid="after-merge-run-missing"]')).toBeNull();
      expect(scrolled).toEqual(['run-2']);

      // A refresh builds the rows again and keeps the mark, but does not move the page.
      fixture.componentInstance.load('demo');
      fixture.detectChanges();
      TestBed.inject(HttpTestingController).expectOne('/api/projects/demo/post-merge-runs').flush([run('run-3'), run('run-2')]);
      fixture.detectChanges();
      expect(host.querySelector('tr[aria-current]')?.getAttribute('data-run')).toBe('run-2');
      expect(scrolled).toEqual(['run-2']);

      window.history.replaceState(null, '', '#/projects/PROJ-002/deploy?view=operations&run=run-9');
      window.dispatchEvent(new HashChangeEvent('hashchange'));
      fixture.detectChanges();
      expect(host.querySelector('tr[aria-current]')).toBeNull();
      expect(host.querySelector('[data-testid="after-merge-run-missing"]')?.textContent).toContain('run-9');
      fixture.destroy();
    } finally {
      if (previousScroll) Object.defineProperty(Element.prototype, 'scrollIntoView', previousScroll);
      else Reflect.deleteProperty(Element.prototype, 'scrollIntoView');
      window.history.replaceState(null, '', previousHash || '/');
    }
  });

  it('loads another log page without losing the first page and names a failed store read', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.match('/api/develop-states').forEach(request => request.flush([]));
    requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
    await fixture.whenStable();
    const view = fixture.componentInstance;
    view.search();
    requests.expectOne(req => req.url.endsWith('/deploy/operations/logs')).flush({
      telemetryAvailable: true, nextCursor: 'page-2',
      lines: [{ at: '2026-10-20T10:00:00Z', level: 'ERROR', message: 'First error', releaseId: null }],
    });
    await fixture.whenStable();
    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('[data-testid="operations-more-logs"]')!.click();
    const next = requests.expectOne(req => req.url.endsWith('/deploy/operations/logs'));
    expect(next.request.params.get('cursor')).toBe('page-2');
    next.flush({ telemetryAvailable: true, nextCursor: null,
      lines: [{ at: '2026-10-20T09:00:00Z', level: 'ERROR', message: 'Second error', releaseId: null }] });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('First error');
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Second error');
    view.search();
    requests.expectOne(req => req.url.endsWith('/deploy/operations/logs')).flush(
      { error: 'Operations telemetry store read failed.' }, { status: 503, statusText: 'Service Unavailable' });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Operations telemetry store read failed.');
  });

  it('searches logs for a long-running release whose arrival predates the trend window', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.match('/api/develop-states').forEach(request => request.flush([]));
    requests.expectOne('/api/projects/demo/deploy/operations').flush(snapshot);
    await fixture.whenStable();
    const release = (fixture.nativeElement as HTMLElement).querySelector<HTMLInputElement>('[data-testid="operations-log-release"]')!;
    release.value = 'rel-from-last-year';
    release.dispatchEvent(new Event('input'));
    fixture.componentInstance.since.set('2026-10-19T00:00');
    fixture.componentInstance.search();
    const request = requests.expectOne(req => req.url.endsWith('/deploy/operations/logs'));
    expect(request.request.params.get('releaseId')).toBe('rel-from-last-year');
    expect(request.request.params.get('since')).toBe(new Date('2026-10-19T00:00').toISOString());
    request.flush({ telemetryAvailable: true, lines: [{ at: '2026-10-20T00:00:00Z', level: 'info',
      message: 'Still serving', releaseId: 'rel-from-last-year' }] });
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Still serving');
  });

  it('clears shown logs on environment and filter changes and ignores an in-flight older search', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    requests.match('/api/develop-states').forEach(request => request.flush([]));
    requests.expectOne('/api/projects/demo/deploy/operations').flush({ ...snapshot, environments: [
      ...snapshot.environments, { ...snapshot.environments[0], environment: { id: 'stage', name: 'Staging', kind: 'staging' } },
    ] });
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const view = fixture.componentInstance;
    const result = { telemetryAvailable: true, lines: [{ at: '2026-10-20T00:00:00Z', level: 'error',
      message: 'Old production error', releaseId: null }] };
    view.search();
    requests.expectOne(req => req.url.endsWith('/deploy/operations/logs')).flush(result);
    await fixture.whenStable();
    expect(host.textContent).toContain('Old production error');

    const environment = host.querySelector<HTMLSelectElement>('[data-testid="operations-log-environment"]')!;
    environment.value = 'stage'; environment.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    expect(host.textContent).not.toContain('Old production error');
    view.search();
    const oldRequest = requests.expectOne(req => req.url.endsWith('/deploy/operations/logs'));
    const text = host.querySelector<HTMLInputElement>('input[type="search"]')!;
    text.value = 'new'; text.dispatchEvent(new Event('input'));
    oldRequest.flush(result);
    await fixture.whenStable();
    expect(host.textContent).not.toContain('Old production error');

    view.search();
    const current = requests.expectOne(req => req.url.endsWith('/deploy/operations/logs'));
    expect(current.request.params.get('environmentId')).toBe('stage');
    expect(current.request.params.get('text')).toBe('new');
    current.flush({ telemetryAvailable: true, lines: [{ ...result.lines[0], message: 'New stage error' }] });
    await fixture.whenStable();
    expect(host.textContent).toContain('New stage error');
  });

  it('renders telemetry measurements, daily anonymous usage and marked trend curves', async () => {
    const fixture = TestBed.createComponent(ProjectOperationsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const metrics = {
      responseP50Ms: 20, responseP95Ms: 80, errorRate: 0.02, restarts: 1,
      requests: 500, sessions: 80, activeUsers: 50,
      cpuCores: 1, cpuReservedCores: 2,
      memoryBytes: 1024, memoryReservedBytes: 2048,
      diskBytes: 4096, diskReservedBytes: 8192, networkBytes: 5000,
      topEndpoints: [{ path: '/health', requests: 120 }],
      dailyUsage: [{ day: '2026-10-20', requests: 500, sessions: 80, activeUsers: 50 }],
      samples: [{ at: '2026-10-19T00:00:00Z', responseP95Ms: 80, errorRate: 0.02,
        requests: 500, cpuCores: 1, memoryBytes: 1024, diskBytes: 4096 }],
    };
    TestBed.inject(HttpTestingController).match('/api/develop-states').forEach(request => request.flush([]));
    TestBed.inject(HttpTestingController).expectOne('/api/projects/demo/deploy/operations')
      .flush({ ...snapshot, environments: [{ ...snapshot.environments[0], telemetryAvailable: true, metrics }] });
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.textContent).toContain('Response p95');
    expect(host.textContent).toContain('80 ms');
    expect(host.textContent).toContain('1 cores / 2 cores');
    expect(host.textContent).toContain('Daily usage');
    expect(host.textContent).toContain('/health');
    expect(host.querySelectorAll('.trend__marker').length).toBe(6);
    const releases: string[] = [];
    fixture.componentInstance.openRelease.subscribe(id => releases.push(id));
    host.querySelector<SVGGElement>('.trend__marker-link')!.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    expect(releases).toEqual(['rel-1']);
  });

  it('shows used CPU and memory when the intake reports no reservation', () => {
    expect(ratio(0.25, null, ' cores')).toBe('0.3 cores');
    expect(ratio(null, 2, ' cores')).toBe('No data');
    expect(ratio(1, 2, ' cores')).toBe('1 cores / 2 cores');
  });
});
