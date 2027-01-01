import { TestBed } from '@angular/core/testing';
import fixture from '../../../../../../../../testdata/code-quality.json';
import { DependenciesComponent } from './dependencies';

describe('Dependencies', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('counts source files once per target feature and clears the focused detail on part change', () => {
    const component = TestBed.createComponent(DependenciesComponent);
    const files = [
      { part: 'backend', path: 'a', feature: 'A', uses: ['b', 'c'] },
      { part: 'backend', path: 'b', feature: 'B', uses: ['a'] },
      { part: 'backend', path: 'c', feature: 'B', uses: ['a'] },
      { part: 'client', path: 'd', feature: 'D', uses: ['e'] },
      { part: 'client', path: 'e', feature: 'E', uses: [] },
    ];
    component.componentRef.setInput('data', fixture.latest);
    component.componentRef.setInput('graph', { ...fixture.dependencies, rings: [] });
    component.componentRef.setInput('files', files);
    component.componentRef.setInput('part', 'backend');
    component.detectChanges();
    const host: HTMLElement = component.nativeElement;
    const button = host.querySelector<HTMLButtonElement>('[data-testid="dependency-cell"]')!;
    button.focus();
    component.detectChanges();
    const info = () => host.querySelector('[aria-live="polite"]')?.textContent;
    expect(info()).toContain('A → B · 1');
    expect(info()).toContain('B → A · 2');
    const refreshed = [...files].reverse().map((file) =>
      file.path === 'c' ? { ...file, uses: [] } : file,
    );
    component.componentRef.setInput('files', refreshed);
    component.detectChanges();
    expect(host.querySelector('[data-testid="dependency-cell"]')).toBe(button);
    expect(info()).toContain('B → A · 1');
    expect(info()).toContain(button.getAttribute('aria-label'));
    component.componentRef.setInput('part', 'client');
    component.detectChanges();
    expect(info()).not.toContain('B → A');
    expect(
      host.querySelector('[data-testid="dependency-cell"]')?.getAttribute('aria-label'),
    ).toContain('D → E');
  });
});
