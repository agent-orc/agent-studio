import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import recorded from '../../../../../../../testdata/project-coverage.json';
import fixture from '../../../../../../../testdata/code-quality.json';
import { CodeQualityComponent } from './code-quality';
import { catalog, groups, evidence } from './metrics/catalog';
import type { Latest } from './quality-data';

describe('Code quality', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [CodeQualityComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });
  async function open(view = 'metrics', overrides: Partial<Latest> = {}, pending = false) {
    const component = TestBed.createComponent(CodeQualityComponent);
    component.componentRef.setInput('projectName', 'North Wind');
    component.componentInstance.route.update((route) => ({ ...route, view }));
    const http = TestBed.inject(HttpTestingController);
    const root = '/api/projects/North%20Wind/code-quality/';
    const flush = (endpoint: string, value: unknown) =>
      http.expectOne((r) => r.url === root + endpoint).flush(value as object);
    component.detectChanges();
    const data = { ...fixture.latest, ...overrides };
    flush('latest', data);
    // The resource publishes the latest response before the dependent requests start.
    await Promise.resolve();
    await Promise.resolve();
    TestBed.tick();
    component.detectChanges();
    if (!pending && data.measured && ['metrics', 'rules'].includes(view))
      flush('coverage', { measured: false });
    return { component, flush, content: () => component.nativeElement.textContent as string };
  }
  afterEach(() => {
    try {
      TestBed.inject(HttpTestingController).verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  it('keeps all 46 metrics in their five groups', () => {
    expect(groups.map((g) => catalog.filter((m) => m.group === g.name).length)).toEqual([
      6, 10, 13, 13, 4,
    ]);
    expect(new Set(catalog.map((m) => m.id)).size).toBe(46);
  });
  it('renders the serialized endpoint responses and distinguishes missing coverage', async () => {
    const { component, flush, content } = await open();
    flush('files', fixture.files);
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('46 metrics');
    expect(content()).toContain('Backend');
    expect(content()).toContain('Deploy 100');
    expect(content()).toContain('83');
    expect(content()).toContain('not measured');
    expect(component.nativeElement.querySelectorAll('th[scope="row"]')).toHaveLength(16);
    component.componentInstance.route.update((route) => ({
      ...route,
      metric: 'filesOver500Lines',
    }));
    component.detectChanges();
    expect(content()).toContain(fixture.files.path[0]);
    component.componentInstance.route.update((route) => ({ ...route, view: 'rules' }));
    TestBed.tick();
    flush('dependencies', fixture.dependencies);
    flush('findings', fixture.findings);
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('File too long');
    expect(content()).toContain('0 → 2 features');
    expect(content()).toContain('Not met');
    expect(content()).toContain('530');
    expect(content()).toContain('12');
  });
  it('joins delayed serialized coverage by commit, part and file path and updates Rules', async () => {
    const { component, flush, content } = await open('metrics', {}, true);
    flush('files', { ...fixture.files, path: [recorded.files[0].path] });
    await Promise.resolve();
    TestBed.tick();
    component.detectChanges();
    expect(content()).toContain('46 metrics');
    expect(content()).toContain('not measured');
    flush('coverage', recorded);
    await component.whenStable();
    component.componentInstance.route.update((route) => ({ ...route, metric: 'changedLines' }));
    component.detectChanges();
    expect(content()).toContain('40.9 %');
    expect(content()).toContain('13 open');
    expect(content()).toContain('9.1 %');
    const host: HTMLElement = component.nativeElement;
    const row = host.querySelector('[data-testid="metric-changedLines"]')?.closest('tr');
    expect(row?.querySelector('[data-column="Backend"]')?.textContent?.trim()).toBe('9.09 %');
    expect(host.querySelector('[data-testid="metric-file"]')?.textContent).toContain('0 %');
    component.componentInstance.route.update((route) => ({ ...route, view: 'rules' }));
    TestBed.tick();
    flush('dependencies', fixture.dependencies);
    flush('findings', fixture.findings);
    await component.whenStable();
    component.detectChanges();
    const gate = Array.from(host.querySelectorAll('[data-testid="quality-gate"]')).find((el) =>
      el.textContent?.includes('80 %'),
    );
    expect(gate?.textContent).toContain('9.09 %');
    expect(gate?.textContent).toContain('Not met');
  });
  it.each(['stale', 'failed', 'unmeasured'])('keeps metrics when coverage is %s', async (state) => {
    const { component, flush, content } = await open('metrics', {}, true);
    flush('files', fixture.files);
    const request = TestBed.inject(HttpTestingController).expectOne(
      '/api/projects/North%20Wind/code-quality/coverage',
    );
    if (state === 'failed') request.flush({}, { status: 503, statusText: 'Unavailable' });
    else if (state === 'stale')
      request.flush({ ...recorded, coverageCommit: fixture.latest.baseCommit });
    else request.flush({ ...recorded, measured: false, summary: null, parts: [], files: [] });
    await component.whenStable();
    component.detectChanges();
    expect(content()).toContain('46 metrics');
    expect(content()).toContain('83');
    expect(content()).not.toContain('40.9 %');
    expect(content()).toContain('not measured');
  });
  it('displays coverage including zero hits and leaves an empty denominator unknown', async () => {
    const { component, flush, content } = await open('metrics', {}, true);
    flush('coverage', {
      ...recorded,
      summary: {
        ...recorded.summary,
        totals: {
          lines: { covered: 81, total: 100 },
          methods: { covered: 0, total: 5 },
          branches: { covered: 0, total: 0 },
          changedLines: { covered: 4, total: 5 },
        },
      },
    });
    flush('files', fixture.files);
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('81 %');
    expect(content()).toContain('19 open');
    expect(content()).toContain('5 open');
    expect(content()).toContain('80 %');
    expect(content()).toContain('not measured');
  });
  it('waits for file details before distinguishing a removed file from a fixed rule', async () => {
    const { component, flush, content } = await open('rules');
    flush('dependencies', fixture.dependencies);
    const fixed = { ...fixture.findings.items[0], isNew: false, isFixed: true };
    flush('findings', {
      ...fixture.findings,
      total: 2,
      items: [fixed, { ...fixed, path: 'src/Removed.cs' }],
    });
    await Promise.resolve();
    TestBed.tick();
    component.componentInstance.route.update((route) => ({ ...route, state: 'fixed' }));
    component.detectChanges();
    expect(content()).not.toContain('Effort to fix');

    flush('files', fixture.files);
    await component.whenStable();
    component.detectChanges();
    const rows = (component.nativeElement as HTMLElement).querySelectorAll('tbody tr');
    expect(rows[0].textContent).toContain('Fixed');
    expect(rows[1].textContent).toContain('Removed');
  });
  it.each([
    ['New', '1 new', 'Not met'],
    ['Changed', '0 new', 'Met'],
    ['Unchanged', '0 new', 'Met'],
    [undefined, 'not measured', 'Unknown'],
  ])('checks file status %s only for the added-file gate', async (status, count, label) => {
    const { component, flush, content } = await open('rules');
    flush('files', { ...fixture.files, status: status && [status] });
    flush('dependencies', fixture.dependencies);
    const finding = { ...fixture.findings.items[0], isNew: true, isFixed: false };
    flush('findings', {
      ...fixture.findings,
      total: 2,
      items: [finding, { ...finding, rule: 'no-direct-test' }],
    });
    await component.whenStable();
    component.detectChanges();
    const host: HTMLElement = component.nativeElement;
    const rows = Array.from(host.querySelectorAll('[data-testid="quality-gate"]'));
    const gate = (name: string) => rows.find((row) => row.textContent?.includes(name));
    expect(gate('No file becomes too long')?.textContent).toContain('1 new');
    const added = gate('No file without a test is added');
    expect(added?.querySelector('b')?.textContent).toBe(count);
    expect(added?.querySelector('sui-status-indicator')?.textContent?.trim()).toBe(label);
    expect(content()).toContain('New 2');
  });
  it('shows no base and no invented new findings on the first check', async () => {
    const { component, flush, content } = await open('rules', {
      baseCommit: null,
      baseLabel: null,
    });
    flush('files', fixture.files);
    flush('dependencies', { ...fixture.dependencies, baseCommit: null, baseLabel: null });
    flush('findings', {
      ...fixture.findings,
      items: fixture.findings.items.map((f) => ({ ...f, isNew: false })),
    });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('No base');
    expect(content()).toContain('Unknown');
    expect(content()).toContain('src/Widget.cs');
  });
  it('shows a growing ring and hides the selector for one part', async () => {
    const { component, flush, content } = await open('dependencies');
    const page = Object.fromEntries(
      Object.entries(fixture.files).map(([field, column]) => [
        field,
        Array.isArray(column) ? [column[0], column[0], column[0]] : column,
      ]),
    );
    flush('files', {
      ...page,
      total: 3,
      path: ['a', 'b', 'c'],
      feature: ['A', 'B', 'C'],
      uses: [['b', 'c'], ['a'], ['b']],
    });
    const ring = { part: 'Backend', features: ['A', 'B', 'C'], linksToCut: [] };
    flush('dependencies', {
      ...fixture.dependencies,
      rings: [ring],
      baseRings: [{ ...ring, features: ['A', 'B'] }],
    });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('3 of 3');
    expect(content().replace(/\s+/g, ' ')).toContain('one ring, with C new since Deploy 100.');
    expect(component.nativeElement.querySelector('sui-segmented-control')).toBeNull();
    const cell = component.nativeElement.querySelector(
      '[data-testid="dependency-cell"]',
    ) as HTMLButtonElement;
    cell.focus();
    expect(cell.getAttribute('aria-label')).toContain('A → B');
    expect(cell.getAttribute('aria-label')).toContain('B → A');
  });
  it('shows only conclusions the stored comparisons support', () => {
    const score = (changes: number, lines: number) =>
      evidence({
        ...fixture.latest,
        pointsToTrouble: [
          { metric: 'changes', score: changes },
          { metric: 'lines', score: lines },
        ],
      }).statements;
    expect(score(85, 62)).toEqual(['Change comes first.']);
    expect(score(62, 85)).toEqual([]);
  });
  it('waits for the next full check when there is no measurement', async () => {
    const { component, content } = await open('metrics', { measured: false, state: null });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('next full check');
  });
  it('explains why an unsupported commit has no measurement', async () => {
    const { component, content } = await open('metrics', {
      measured: false,
      state: 'NoSupportedCode',
    });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('No supported code');
  });
  it('waits for the next five-day period when there is one state', async () => {
    const { component, content } = await open('trend');
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('five-day');
  });
  it('uses the recorded folder key under a display label and leaves missing comparisons unknown', async () => {
    const { component, flush, content } = await open('metrics', {
      parts: [{ ...fixture.latest.parts[0], name: 'Studio server' }],
    });
    flush('files', { ...fixture.files, part: ['studio-server'], changes: [12] });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    const row = (component.nativeElement as HTMLElement)
      .querySelector('[data-testid="metric-changes"]')
      ?.closest('tr');
    expect(row?.textContent).toContain('not measured');
    expect(row?.querySelectorAll('td')[1].textContent?.trim()).toBe('1');
    expect(content()).toContain('Studio server');
  });
  it('reads part coverage, checks a growing ring and reports the changed-line threshold', async () => {
    const { component, flush, content } = await open('rules', {}, true);
    const totals = { ...recorded.summary.totals, changedLines: { total: 10, covered: 8 } };
    flush('coverage', { ...recorded, summary: { ...recorded.summary, totals } });
    const ring = fixture.dependencies.rings[0];
    flush('files', fixture.files);
    flush('dependencies', {
      ...fixture.dependencies,
      baseRings: [ring],
      rings: [{ ...ring, features: [...ring.features, 'Reports'] }],
    });
    flush('findings', fixture.findings);
    await component.whenStable();
    component.detectChanges();
    const rows = Array.from(
      (component.nativeElement as HTMLElement).querySelectorAll('[data-testid="quality-gate"]'),
    );
    const gate = (term: string) => rows.find((row) => row.textContent?.includes(term))?.textContent;
    expect(gate('80 %')).toContain('Met');
    expect(gate('ring')).toContain('2 → 3');
    expect(gate('ring')).toContain('Not met');
    expect(content()).toContain('Deploy 100');
  });
  it('rejects a stale findings page and retries with the latest report on a legacy server', async () => {
    const { component, flush, content } = await open('rules');
    flush('files', fixture.files);
    flush('dependencies', fixture.dependencies);
    flush('findings', { ...fixture.findings, total: 201, pageSize: 200 });
    flush('findings', { ...fixture.findings, page: 2, total: 201, pageSize: 200, commit: 'other' });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('Try again');
    expect(content()).not.toContain('Effort to fix');

    component.nativeElement.querySelector('[role="alert"] button').click();
    TestBed.tick();
    flush('latest', { ...fixture.latest });
    await Promise.resolve();
    await Promise.resolve();
    TestBed.tick();
    flush('coverage', { measured: false });
    flush('files', fixture.files);
    flush('dependencies', fixture.dependencies);
    flush('findings', { ...fixture.findings, commit: undefined });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('Effort to fix');
    expect(content()).toContain(fixture.findings.items[0].path);
  });
  it('reports a commit switch during paging and never mixes files', async () => {
    const { component, flush, content } = await open();
    flush('files', { ...fixture.files, total: 201, pageSize: 200 });
    flush('files', { ...fixture.files, commit: 'other', page: 2, total: 201, pageSize: 200 });
    TestBed.tick();
    await Promise.resolve();
    component.detectChanges();
    expect(content()).toContain('Try again');
    expect(component.componentInstance.files.error()).toBeTruthy();
  });
});
