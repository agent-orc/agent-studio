import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { WorkspaceOverlaysService } from '../../../../../core/workspace/workspace-overlays.service';
import { ProjectLookupService } from '../../../../../services/project-lookup.service';
import { AllProjectsComponent } from './all-projects';

async function render(section: 'overview' | 'standards', size = 3) {
  TestBed.configureTestingModule({
    imports: [AllProjectsComponent],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const http = TestBed.inject(HttpTestingController);
  TestBed.inject(WorkspaceOverlaysService).section.set(section);
  const fixture = TestBed.createComponent(AllProjectsComponent);
  fixture.componentRef.setInput('watchPaths', Array.from({ length: size }, (_, i) => ({ name: 'Project ' + i })));
  fixture.detectChanges();
  const reads = http.match(() => true);
  expect(reads.map(read => read.request.method + ' ' + read.request.url)).toEqual(['GET /api/settings/standards']);
  reads[0].flush({ version: 3, settings: [
    { id: 'testing', type: 'string', standard: 'fast', following: size - 1, own: [{ project: 'Project 1', value: 'strict' }] },
    { id: 'maxParallelism', type: 'integer', standard: 1, following: size, own: [] },
    { id: 'batchGate', type: 'object', standard: { enabled: true, maximumSize: 8 }, following: size, own: [] },
  ] });
  await fixture.whenStable();
  fixture.detectChanges();
  http.verify();
  return { fixture, root: fixture.nativeElement as HTMLElement };
}

describe('AllProjectsComponent', () => {
  it.each([3, 30])('reads all %i projects once and renders only own values', async size => {
    const { root } = await render('overview', size);
    const rows = root.querySelectorAll('tbody tr');
    expect(rows.length).toBe(size + 1);
    expect(rows[1].querySelectorAll('td button')).toHaveLength(0);
    expect(Array.from(rows[1].querySelectorAll('td'), cell => cell.textContent.trim())).toEqual(['As standard', 'As standard', 'As standard']);
    expect(Array.from(rows[2].querySelectorAll('td button'), button => button.textContent.trim())).toEqual(['Strict']);
    expect(root.querySelector('thead tr:last-child')?.textContent).toContain('Fast');
  });

  it('opens the projects and values for the selected standard', async () => {
    const { root, fixture } = await render('standards');
    const count = root.querySelector<HTMLButtonElement>('[data-testid="standard-count-testing"]')!;
    expect(count.textContent).toContain('1 project');
    count.click();
    fixture.detectChanges();
    const list = root.querySelector('[role="region"]')!;
    expect(list.querySelector('a')?.textContent).toBe('Project 1');
    expect(list.textContent).toContain('Strict');
    expect(list.textContent).not.toContain('Project 0');
    expect(list.querySelector('a')?.href).toContain('#/projects/project-1/settings');
  });

  it('keeps focus and expanded values with the same project when the registry refreshes', async () => {
    const { fixture, root } = await render('overview');
    const lookup = TestBed.inject(ProjectLookupService);
    const first = { id: 'alpha', displayName: 'Project 1' };
    const second = { id: 'beta', displayName: 'Project 2' };
    const update = (projects: typeof first[]) => {
      const workspace = { id: 'core', displayName: 'Core', projects };
      lookup.setWorkspaces([workspace as ReturnType<typeof lookup.workspaceList>[number]]);
      fixture.detectChanges();
    };
    update([first, second]);
    const button = root.querySelector<HTMLButtonElement>('[data-testid="project-values"]')!;
    button.focus();
    button.click();
    fixture.detectChanges();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    update([second, { ...first, displayName: 'PROJECT 1' }]);
    expect(root.querySelectorAll('[data-testid="project-values"]')[1]).toBe(button);
    expect(document.activeElement).toBe(button);
    expect(button.textContent).toContain('PROJECT 1');
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(root.querySelector('[data-testid="project-comparison"] a')?.textContent).toBe('Project settings');
    expect(root.querySelector('tbody')?.textContent).toContain('Strict');
  });

  it('discards rejected batch text and the validation state together', async () => {
    const { fixture, root } = await render('standards');
    const options = root.querySelector<HTMLTextAreaElement>('#batch-options')!;
    const saved = options.value;
    options.value = '{';
    options.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(options.getAttribute('aria-invalid')).toBe('true');
    expect(root.querySelector('[role="alert"]')).toBeTruthy();

    root.querySelector<HTMLButtonElement>('[data-testid="settings-discard"]')!.click();
    fixture.detectChanges();
    expect(options.value).toBe(saved);
    expect(options.getAttribute('aria-invalid')).toBe('false');
    expect(root.querySelector('[role="alert"]')).toBeNull();
    expect(root.querySelector('[aria-label="Draft changes"]')).toBeNull();
    TestBed.inject(HttpTestingController).verify();
  });

  it('keeps the typed draft through preview and back until it is discarded', async () => {
    const { fixture, root } = await render('standards');
    const http = TestBed.inject(HttpTestingController);
    const field = () => root.querySelector<HTMLInputElement>('#standard-maxParallelism')!;
    const press = (label: string) => {
      const buttons = Array.from(root.querySelectorAll('button'));
      const button = buttons.find(item => item.textContent?.trim() === label)!;
      button.click();
      fixture.detectChanges();
    };
    field().value = '6';
    field().dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(root.textContent).toContain('1 change');
    press('Preview');
    const request = http.expectOne('/api/settings/preview');
    expect(request.request.body.changes).toEqual({ maxParallelism: 6 });
    expect(root.querySelector('[aria-busy="true"]')).toBeTruthy();
    request.flush({ version: 3, saved: false, changes: [
      { id: 'maxParallelism', projects: [{ project: 'Project 1', oldValue: 1, newValue: 6 }] },
    ] });
    await vi.waitFor(() => expect(fixture.componentInstance.review.busy()).toBe(false));
    await fixture.whenStable();
    fixture.detectChanges();
    expect(root.textContent).toContain('1 → 6');
    press('Back');
    expect(field().value).toBe('6');
    press('Discard');
    expect(field().value).toBe('1');
    expect(root.querySelector('[aria-label="Draft changes"]')).toBeNull();
    http.verify();
  });
});
