import { TestBed } from '@angular/core/testing';
import fixture from '../../../../../../../../testdata/code-quality.json';
import { address, type Latest } from '../quality-data';
import { MetricsComponent } from './metrics';

describe('Metrics', () => {
  afterEach(() => TestBed.resetTestingModule());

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

  it('lists measured changed-line percentages in descending order, including full and zero', () => {
    const component = TestBed.createComponent(MetricsComponent);
    component.componentRef.setInput('project', 'North Wind');
    component.componentRef.setInput('route', { ...address(), metric: 'changedLines' });
    component.componentRef.setInput('data', {
      ...fixture.latest,
      coverage: { changedLines: { covered: 3, total: 6 } },
    });
    const files = [
      { path: 'none', coverage: { changedLines: { covered: 0, total: 2 } } },
      { path: 'half', coverage: { changedLines: { covered: 1, total: 2 } } },
      { path: 'full', coverage: { changedLines: { covered: 2, total: 2 } } },
      { path: 'empty', coverage: { changedLines: { covered: 0, total: 0 } } },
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
      { ...sources[0], coverage: { changedLines: { covered: 3, total: 4 } } },
    ]);
    component.detectChanges();
    const updated = host.querySelectorAll('[data-testid="metric-file"]');
    expect(updated[1]).toBe(rows[2]);
    expect(updated[1].textContent).toContain('75 %');
  });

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
