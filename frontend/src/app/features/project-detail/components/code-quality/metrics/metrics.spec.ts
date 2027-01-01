import { TestBed } from '@angular/core/testing';
import fixture from '../../../../../../../../testdata/code-quality.json';
import { address } from '../quality-data';
import { MetricsComponent } from './metrics';

describe('Metrics', () => {
  afterEach(() => TestBed.resetTestingModule());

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
