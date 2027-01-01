import { TestBed } from '@angular/core/testing';
import fixture from '../../../../../../../../testdata/code-quality.json';
import { address, type Latest } from '../quality-data';
import { MetricsComponent } from './metrics';

describe('Metrics', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('counts test files by part without including them in product metrics', () => {
    const component = TestBed.createComponent(MetricsComponent);
    const snapshot = fixture.latest.parts[0].commit;
    const commit = { ...snapshot, testFiles: 0 };
    const parts = ['Backend', 'Web client', 'Runner'].map((name) => ({
      name,
      commit: name === 'Web client' ? { ...commit, productFiles: 0 } : commit,
      base: snapshot,
    }));
    component.componentRef.setInput('data', { ...fixture.latest, parts });
    component.componentRef.setInput('project', 'North Wind');
    component.componentRef.setInput('route', { ...address(), group: 'All', metric: 'testFiles' });
    component.detectChanges();
    const host: HTMLElement = component.nativeElement;
    const row = () => host.querySelector('[data-testid="metric-testFiles"]')!.closest('tr')!;
    const count = (name: string) =>
      row().querySelector(`[data-column="${name}"]`)?.textContent?.trim();
    const initialRow = row();
    expect(count('North Wind')).toBe('0');
    expect(count('Backend')).toBe('0');

    component.componentRef.setInput(
      'files',
      [
        { part: 'backend', path: 'Service.cs', isTestFile: false, lines: 500, changes: 10 },
        { part: 'backend', path: 'First.cs', isTestFile: true, lines: 20, changes: 10 },
        { part: 'backend', path: 'Second.cs', isTestFile: true, lines: 0 },
        { part: 'web-client', path: 'client.spec.ts', isTestFile: true, lines: 30 },
      ].map((file) => ({ ...file, uses: [] })),
    );
    component.detectChanges();
    expect(row()).toBe(initialRow);
    expect(count('Backend')).toBe('2');
    expect(count('Web client')).toBe('1');
    expect(count('Runner')).toBe('0');
    expect(count('North Wind')).toBe('3');
    expect(count('Since Deploy 100')).toBe('0 unchanged');
    expect(host.querySelector('[data-testid="metric-file"]')?.textContent).toContain(
      'client.spec.ts',
    );
    const changes = host.querySelector('[data-testid="metric-changes"]')!.closest('tr')!;
    expect(changes.querySelector('[data-column="Backend"]')?.textContent?.trim()).toBe('1');
  });

  it('compares weighted coverage across all parts and skips incomplete base measurements', () => {
    const component = TestBed.createComponent(MetricsComponent);
    const snapshot = fixture.latest.parts[0].commit;
    const part = (name: string, covered: number, total: number) => ({
      name,
      commit: { ...snapshot, coverage: { changedLines: { covered: total * 0.6, total } } },
      base: { ...snapshot, coverage: { changedLines: { covered, total } } },
    });
    const server = part('Backend', 10, 10);
    const client = part('Client', 10, 90);
    component.componentRef.setInput('project', 'North Wind');
    component.componentRef.setInput('route', address());
    component.componentRef.setInput('files', [
      {
        part: 'backend',
        path: 'example',
        uses: [],
        coverage: { changedLines: { covered: 3, total: 5 } },
      },
    ]);
    const comparison = (parts: Latest['parts']) => {
      component.componentRef.setInput('data', { ...fixture.latest, parts });
      component.detectChanges();
      return (component.nativeElement as HTMLElement)
        .querySelector('[data-testid="metric-changedLines"]')
        ?.closest('tr')
        ?.querySelector('[data-column="Since Deploy 100"]')
        ?.textContent?.trim();
    };
    expect(comparison([server, client])).toBe('+40 pp better');
    expect(comparison([client, server])).toBe('+40 pp better');
    expect(comparison([server, { ...client, base: snapshot }])).toBe('not measured');
  });

  it('keeps the method median for one part and leaves a combined median unknown', () => {
    const component = TestBed.createComponent(MetricsComponent);
    const backend = fixture.latest.parts[0];
    const client = { ...backend, name: 'Client' };
    component.componentRef.setInput('project', 'North Wind');
    component.componentRef.setInput('route', { ...address(), group: 'All' });
    const host: HTMLElement = component.nativeElement;
    const show = (parts: Latest['parts']) => {
      component.componentRef.setInput('data', { ...fixture.latest, parts });
      component.detectChanges();
    };
    const median = (name: string) => {
      const row = Array.from(host.querySelectorAll('th[scope="row"]'))
        .find((header) => header.textContent?.includes('Lines in a typical method'))
        ?.closest('tr');
      return row?.querySelector(`[data-column="${name}"]`)?.textContent?.trim();
    };
    show([backend]);
    expect(median('North Wind')).toBe('10');
    show([backend, client]);
    expect(median('North Wind')).toBe('not measured');
    expect(median(backend.name)).toBe('10');
    expect(median(client.name)).toBe('10');
  });

  it.each([
    ['changedLines', 'changedLines'],
    ['lineCoverage', 'lines'],
    ['branchCoverage', 'branches'],
  ])(
    'lists measured %s percentages in descending order, including full and zero',
    (metric, key) => {
      const component = TestBed.createComponent(MetricsComponent);
      component.componentRef.setInput('project', 'North Wind');
      component.componentRef.setInput('route', { ...address(), group: 'All', metric });
      component.componentRef.setInput('data', {
        ...fixture.latest,
        coverage: { [key]: { covered: 3, total: 6 } },
      });
      const files = [
        { path: 'none', coverage: { [key]: { covered: 0, total: 2 } } },
        { path: 'half', coverage: { [key]: { covered: 1, total: 2 } } },
        { path: 'full', coverage: { [key]: { covered: 2, total: 2 } } },
        { path: 'empty', coverage: { [key]: { covered: 0, total: 0 } } },
        { path: 'unknown' },
      ];
      const sources = files.map((file) => ({ ...file, part: 'backend', uses: [] }));
      component.componentRef.setInput('files', sources);
      component.detectChanges();
      const host: HTMLElement = component.nativeElement;
      const rows = Array.from(host.querySelectorAll('[data-testid="metric-file"]'));
      expect(rows.map((file) => file.querySelector('code')?.textContent)).toEqual([
        'full',
        'half',
        'none',
      ]);
      expect(rows.map((file) => file.querySelector('b')?.textContent)).toEqual([
        '100 %',
        '50 %',
        '0 %',
      ]);
      component.componentRef.setInput('files', [
        ...sources.slice(1),
        { ...sources[0], coverage: { [key]: { covered: 3, total: 4 } } },
      ]);
      component.detectChanges();
      const updated = host.querySelectorAll('[data-testid="metric-file"]');
      expect(updated[1]).toBe(rows[2]);
      expect(updated[1].textContent).toContain('75 %');
    },
  );

  it('keeps part cells with their names on reorder and shows the six highest files', () => {
    const component = TestBed.createComponent(MetricsComponent);
    const backend = fixture.latest.parts[0];
    const client = { ...backend, name: 'Client' };
    const files = Array.from({ length: 8 }, (_, i) => ({
      part: 'backend',
      uses: [],
      path: 'file' + i,
      changes: 10 + i,
      isTestFile: false,
    }));
    component.componentRef.setInput('data', { ...fixture.latest, parts: [backend, client] });
    component.componentRef.setInput('project', 'North Wind');
    component.componentRef.setInput('files', files);
    component.componentRef.setInput('route', { ...address(), metric: 'changes' });
    component.detectChanges();
    const host: HTMLElement = component.nativeElement;
    const cell = () =>
      host
        .querySelector('[data-testid="metric-changes"]')
        ?.closest('tr')
        ?.querySelector('[data-column="Backend"]');
    const before = cell();
    expect(before?.textContent?.trim()).toBe('8');
    const rows = host.querySelectorAll('[data-testid="metric-file"]');
    expect(rows).toHaveLength(6);
    expect(rows[0].textContent).toContain('file7');
    expect(rows[5].textContent).toContain('file2');
    component.componentRef.setInput('data', { ...fixture.latest, parts: [client, backend] });
    component.detectChanges();
    expect(cell()).toBe(before);
  });
});
