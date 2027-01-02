import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { withStorageValues } from '../../../../../../testing/browser-storage';
import { aroundEach, describe, expect, it, vi } from 'vitest';
import { WorkspaceOverlaysService } from '../../../../../core/workspace/workspace-overlays.service';
import { ProjectLookupService } from '../../../../../services/project-lookup.service';
import { original } from './catalogue';
import { speechIds } from './standard-rows';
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
    { id: 'testing', type: 'string', standard: section === 'overview' ? 'fast' : 'strict', following: size - 1, own: [{ project: 'Project 1', value: 'strict' }] },
    { id: 'maxParallelism', type: 'integer', standard: 1, following: size, own: [] },
    { id: 'batchGate', type: 'object', standard: { enabled: true, maximumSize: 8 }, following: size, own: [] },
  ] });
  await fixture.whenStable();
  fixture.detectChanges();
  http.verify();
  return { fixture, root: fixture.nativeElement as HTMLElement };
}

describe('AllProjectsComponent', () => {
  aroundEach(runTest => withStorageValues(localStorage, { 'studio.suggestion.acceptanceRailMayAccept': null }, runTest));

  it.each([3, 30])('reads all %i projects once and renders only own values', async size => {
    const { root } = await render('overview', size);
    const rows = root.querySelectorAll('tbody tr');
    expect(rows.length).toBe(size + 1);
    expect(rows[1].querySelectorAll('td button')).toHaveLength(0);
    expect(Array.from(rows[1].querySelectorAll('td'), cell => cell.textContent.trim())).toEqual(['·As standard', '·As standard', '·As standard', '']);
    expect(Array.from(rows[2].querySelectorAll('td button'), button => button.textContent.trim())).toEqual(['Strict']);
    const baseline = root.querySelector('[data-testid=settings-baseline]')!;
    expect(baseline.textContent).toContain('Fast');
    expect(baseline.querySelectorAll('button')).toHaveLength(4);
  });

  it('keeps both speech edits in the project when following the morning override draft', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    const template = review.byId().get('testing')!;
    review.snapshot.set({ version: 3, settings: speechIds.map((id, index) => ({
      ...template, id, type: 'boolean', standard: index === 1,
      own: index ? [{ project: 'Project 1', value: false }] : [],
    })) });
    fixture.detectChanges();
    root.querySelectorAll<HTMLButtonElement>('[data-testid="project-values"]')[1].click();
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="project-detail-value"]')!.click();
    fixture.detectChanges();
    root.querySelector<HTMLInputElement>('#standard-dailyUpdateAloud')!.click();
    fixture.detectChanges();
    const edits = { dailyUpdateAloud: true, readMorningRoundAloud: true };
    expect(review.draft()).toEqual(edits);
    const bar = root.querySelector('[aria-label="Draft changes"]')!;
    expect(bar.textContent).toContain('1 change not saved');
    expect(bar.textContent?.match(/Read updates aloud/g)).toHaveLength(1);
    expect(bar.textContent).toContain('Project 1: Off → On.');
    root.querySelector<HTMLButtonElement>('[aria-label="Draft changes"] button')!.click();
    await fixture.whenStable();
    expect(review.project()).toEqual({ name: 'Project 1', id: 'readMorningRoundAloud' });
    expect(review.draft()).toEqual(edits);
    expect(document.activeElement).toBe(root.querySelector('#row-dailyUpdateAloud button'));
    root.querySelector<HTMLButtonElement>('[data-testid="settings-preview"]')!.click();
    const http = TestBed.inject(HttpTestingController);
    const preview = http.expectOne('/api/settings/preview');
    expect(preview.request.body).toEqual({ projectName: 'Project 1', changes: edits });
    preview.flush({ version: 3, changes: speechIds.map(id => ({ id, projects: [{ project: 'Project 1', oldValue: false, newValue: true }] })) });
    await vi.waitFor(() => expect(review.busy()).toBe(false));
    fixture.detectChanges();
    const dialog = document.querySelector('[data-testid="settings-preview-dialog"]')!;
    expect(dialog.textContent).toContain('1 project will run differently.');
    expect(dialog.textContent?.match(/Read updates aloud/g)).toHaveLength(1);
    expect(Array.from(dialog.querySelectorAll('tbody td'), cell => cell.textContent?.trim())).toEqual(['Project 1', 'Off', 'On']);
    http.verify();
  });

  it('names the speech value a project keeps when the combined standard changes', async () => {
    const { fixture, root } = await render('standards');
    const review = fixture.componentInstance.review;
    const template = review.byId().get('testing')!;
    review.snapshot.set({ version: 3, settings: speechIds.map((id, index) => ({
      ...template, id, type: 'boolean', standard: false, following: index ? 2 : 3,
      own: index ? [{ project: 'Project 1', value: false }] : [],
    })) });
    fixture.detectChanges();
    root.querySelector<HTMLInputElement>('#standard-dailyUpdateAloud')!.click();
    fixture.detectChanges();
    const bar = root.querySelector('[aria-label="Draft changes"]')!;
    expect(bar.textContent).toContain('1 change not saved');
    expect(bar.textContent).toContain('Standards: Off → On.');
    expect(bar.textContent).toMatch(/Applies to 3 projects\.\s+1 keeps its own value/);
    root.querySelector<HTMLButtonElement>('[data-testid="settings-preview"]')!.click();
    const changed = (names: string[]) => names.map(project => ({ project, oldValue: false, newValue: true }));
    TestBed.inject(HttpTestingController).expectOne('/api/settings/preview').flush({ version: 3, changes: [
      { id: speechIds[0], projects: changed(['Project 0', 'Project 1', 'Project 2']) },
      { id: speechIds[1], projects: changed(['Project 0', 'Project 2']) },
    ] });
    await vi.waitFor(() => expect(review.busy()).toBe(false));
    fixture.detectChanges();
    const dialog = document.querySelector('[data-testid="settings-preview-dialog"]')!;
    expect(dialog.textContent).toContain('3 projects will run differently.');
    expect(dialog.querySelectorAll('table')).toHaveLength(1);
    expect(dialog.textContent).toContain('Project 1 · Daily update On · Morning round Off');
  });

  it.each([
    ['maxParallelism', 'maxParallelism', 6, 6],
    ['batchGate-maximumSize', 'batchGate', 6, { enabled: true, maximumSize: 6 }],
  ])('sends %s as a number after it was cleared and typed again', async (key, id, typed, saved) => {
    const { fixture, root } = await render('standards');
    const field = root.querySelector<HTMLInputElement>('#standard-' + key)!;
    const preview = () => root.querySelector<HTMLButtonElement>('[data-testid="settings-preview"]')!;
    for (const text of ['', String(typed)]) {
      field.value = text;
      field.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      expect(preview().disabled).toBe(text === '');
    }
    preview().click();
    const http = TestBed.inject(HttpTestingController);
    expect(http.expectOne('/api/settings/preview').request.body.changes).toEqual({ [id]: saved });
    http.verify();
  });

  it('never writes a batch rule into a project that inherits it', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    review.snapshot.set({ version: 3, settings: review.snapshot()!.settings.map(row => row.id === 'testing'
      ? { ...row, standard: 'strict', own: [{ project: 'Project 2', value: 'fast' }] } : row) });
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="settings-suggestions"]')!.click();
    fixture.detectChanges();
    expect(root.textContent).toContain('Batches are on in 1 project but never run');
    Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Follow the standard'))!.click();
    const http = TestBed.inject(HttpTestingController);
    expect(http.expectOne('/api/settings/preview').request.body).toEqual({ projectName: 'Project 2', changes: { testing: null } });
    http.verify();
  });

  it('opens and focuses the first batch option named by the draft', async () => {
    const { fixture, root } = await render('standards');
    const change = (option: string, value: string) => {
      const field = root.querySelector<HTMLInputElement>('#standard-batchGate-' + option)!;
      field.value = value;
      field.dispatchEvent(new Event('input'));
      fixture.detectChanges();
    };
    change('maximumSize', '5');
    const link = root.querySelector<HTMLButtonElement>('[aria-label="Draft changes"] button')!;
    expect(link.textContent).toBe('Most cards in one batch');
    link.click();
    await fixture.whenStable();
    const size = root.querySelector('#standard-batchGate-maximumSize-details');
    expect(document.activeElement).toBe(size);
    expect(size?.getAttribute('aria-expanded')).toBe('true');
    change('deadlineMinutes', '20');
    expect(link.textContent).toBe('Most cards in one batch, Longest wait for a batch');
    link.click();
    await fixture.whenStable();
    expect(document.activeElement).toBe(size);
  });

  it('shows both standards in search when speech values differ', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    const template = review.byId().get('testing')!;
    review.snapshot.set({ version: 3, settings: speechIds.map((id, index) => ({
      ...template, id, type: 'boolean', standard: index === 1, own: [],
    })) });
    const search = root.querySelector<HTMLInputElement>('input[type=search]')!;
    search.value = 'Morning round';
    search.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    const result = root.querySelector('[data-testid="settings-content"] section button')!;
    expect(result.textContent).toContain('Daily update Off · Morning round On');
    expect(result.textContent).toContain('Formerly “Morning round”');
  });

  it('counts effective differences and keeps matching overrides available in project details', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    const settings = review.snapshot()!.settings;
    review.snapshot.set({ version: 3, settings: [{ ...settings[0], standard: 'strict', own: [
      { project: 'Project 0', value: 'strict' }, { project: 'Project 1', value: 'fast' },
    ] }] });
    fixture.detectChanges();
    expect(root.querySelector('thead small')?.textContent).toContain('1 of 3');
    const rows = root.querySelectorAll('tbody tr');
    expect(rows[1].querySelector('[data-testid="own-value"]')).toBeNull();
    expect(rows[1].lastElementChild?.textContent?.trim()).toBe('');
    expect(rows[2].lastElementChild?.textContent?.trim()).toBe('1');
    root.querySelector<HTMLButtonElement>('[data-testid="project-values"]')!.click();
    fixture.detectChanges();
    const detail = root.querySelector<HTMLButtonElement>('[data-testid="project-detail-value"]')!;
    expect(detail.textContent).toContain('Strict');
    detail.click();
    fixture.detectChanges();
    expect(review.project()).toEqual({ name: 'Project 0', id: 'testing' });
    expect(review.byId().get('testing')?.own).toHaveLength(2);
  });

  it('opens the projects and values for the selected standard', async () => {
    const { root, fixture } = await render('standards');
    const count = root.querySelector<HTMLButtonElement>('[data-testid="standard-count-testing"]')!;
    expect(count.textContent).toContain('1 own value');
    count.click();
    fixture.detectChanges();
    const list = root.querySelector('[role="region"]')!;
    expect(list.querySelector('a')?.textContent).toBe('Project 1');
    expect(list.textContent).toContain('Strict');
    expect(list.textContent).toContain('Project 0');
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

  it('filters projects, shows column and project counts and dismisses suggestions until a fact changes', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    const overrides = [{ project: 'Project 1', value: true }];
    const settings = review.snapshot()!.settings;
    const update = (enabled: boolean) => {
      review.snapshot.set({ version: 3, settings: [...settings,
        { ...settings[0], id: 'acceptanceRailMayAccept', type: 'boolean', standard: false, own: overrides },
        { ...settings[0], id: 'executionLocation', standard: 'class:linux', own: [{ project: 'Project 2', value: 'local' }] },
        { ...settings[2], standard: { enabled, maximumSize: 8 },
          own: [{ project: 'Project 2', value: { enabled, maximumSize: 4 } }] },
      ] });
      fixture.detectChanges();
    };
    update(true);
    expect(root.querySelector('thead')?.textContent).toContain('1 of 3');
    expect(root.querySelectorAll('tbody tr')[2].lastElementChild?.textContent?.trim()).toBe('2');
    const click = (name: string) => {
      Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes(name))!.click();
      fixture.detectChanges();
    };
    click('Different');
    expect(root.querySelectorAll('[data-testid="project-values"]')).toHaveLength(2);
    click('Suggested changes');
    expect(root.textContent).toContain('Automatic acceptance is on in 1 of 3 projects');
    expect(root.textContent).toContain('but never run');
    expect(root.textContent).toContain('the Studio computer');
    click('Dismiss');
    expect(root.textContent).not.toContain('Automatic acceptance is on');
    overrides.push({ project: 'Project 2', value: true });
    update(true);
    expect(root.textContent).toContain('Automatic acceptance is on in 2 of 3 projects');
  });

  it('offers batch inheritance only for an existing override when the standards conflict', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    const http = TestBed.inject(HttpTestingController);
    const settings = review.snapshot()!.settings;
    const gate = { enabled: true, maximumSize: 4, urgentTags: ['hotfix'] };
    review.snapshot.set({ version: 3, settings: settings.map(row => row.id === 'batchGate'
      ? { ...row, own: [{ project: 'Project 2', value: gate }] } : row) });
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="settings-suggestions"]')!.click();
    fixture.detectChanges();
    expect(root.textContent).toContain('Batches are on in 1 project but never run');
    expect(root.querySelector('select[aria-label="Project to preview"]')).toBeNull();
    Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Follow the standard'))!.click();
    const preview = http.expectOne('/api/settings/preview');
    expect(preview.request.body).toEqual({ projectName: 'Project 2', changes: { batchGate: null } });
    preview.flush({ version: 3, saved: false, changes: [{ id: 'batchGate', projects: [
      { project: 'Project 2', oldValue: gate, newValue: settings[2].standard },
    ] }] });
    await fixture.whenStable();
    fixture.detectChanges();
    document.querySelector<HTMLButtonElement>('[data-testid="settings-save"]')!.click();
    const write = http.expectOne('/api/projects/Project%202/settings/own');
    expect(write.request.body).toEqual({ version: 3, changes: { batchGate: null } });
    write.flush({ saved: true });
    await vi.waitFor(() => http.expectOne('/api/settings/standards').flush({ version: 4, settings }));
    await fixture.whenStable();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="settings-suggestions"]')).toBeNull();
    http.verify();
  });

  it('sends a suggestion to preview and waits for a separate save decision', async () => {
    const { fixture, root } = await render('overview');
    const review = fixture.componentInstance.review;
    const http = TestBed.inject(HttpTestingController);
    const settings = review.snapshot()!.settings;
    const execution = { ...settings[0], id: 'executionLocation', standard: 'class:linux',
      own: [{ project: 'Project 2', value: 'local' }] };
    review.snapshot.set({ version: 3, settings: [execution] });
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="settings-suggestions"]')!.click();
    fixture.detectChanges();
    const action = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Follow the standard'))!;
    action.click();
    fixture.detectChanges();
    expect(action.getAttribute('aria-busy')).toBe('true');
    const preview = http.expectOne('/api/settings/preview');
    expect(preview.request.body).toEqual({ projectName: 'Project 2', changes: { executionLocation: null } });
    preview.flush({ version: 3, saved: false, changes: [{ id: execution.id,
      projects: [{ project: 'Project 2', oldValue: 'local', newValue: 'class:linux' }] }] });
    await vi.waitFor(() => expect(review.busy()).toBe(false));
    fixture.detectChanges();
    expect(document.querySelector('[data-testid="settings-preview-dialog"]')?.textContent).toContain('Project 2');
    review.closePreview();
    expect(review.draft()).toEqual({});
    http.verify();
  });

  it('finds current and former names, descriptions and workspace pages', async () => {
    const { root, fixture } = await render('overview');
    const search = root.querySelector<HTMLInputElement>('input[type=search]')!;
    const find = (value: string) => {
      search.value = value;
      search.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      return root.textContent;
    };
    expect(find('Cards at the same time')).toContain('1 setting for');
    expect(find('Cards at once')).toContain('Formerly “Cards at once”');
    expect(find('most cards of a project')).toContain('Cards at the same time');
    expect(find('Appearance')).toContain('Workspace');
    expect(find('unmatched setting')).toContain('No setting found');
  });

  it('keeps the complete catalogue reachable, including More settings and the combined speech switch', async () => {
    const { fixture, root } = await render('standards');
    const review = fixture.componentInstance.review;
    const rows = Object.keys(original).map(id => ({
      ...review.byId().get('testing')!, id, type: 'boolean' as const, standard: id !== 'readMorningRoundAloud',
    }));
    review.snapshot.set({ version: 3, settings: rows });
    fixture.detectChanges();
    expect(root.querySelector('#standard-crashRecoveryEnabled')).toBeNull();
    const more = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.trim() === 'More settings')!;
    more.click();
    fixture.detectChanges();
    for (const id of Object.keys(original)) {
      expect(root.querySelector('#standard-' + (speechIds.includes(id) ? speechIds[0] : id)), id).toBeTruthy();
    }
    const speech = root.querySelector<HTMLInputElement>('#standard-dailyUpdateAloud')!;
    expect(speech.indeterminate).toBe(true);
    expect(review.draft()).toEqual({});
    speech.click();
    fixture.detectChanges();
    expect(speech.indeterminate).toBe(false);
    expect(review.draft()).toEqual({ dailyUpdateAloud: false });
    expect(review.byId().get('readMorningRoundAloud')?.standard).toBe(false);
  });

  it('discards an invalid batch option and restores its saved value', async () => {
    const { fixture, root } = await render('standards');
    const field = root.querySelector<HTMLInputElement>('#standard-batchGate-maximumSize')!;
    field.value = '10';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(field.validity.valid).toBe(false);
    root.querySelector<HTMLButtonElement>('[data-testid="settings-discard"]')!.click();
    fixture.detectChanges();
    expect(field.value).toBe('8');
    expect(field.validity.valid).toBe(true);
    expect(root.querySelector('[aria-label="Draft changes"]')).toBeNull();
  });

  it('saves one batch option with all unexposed options intact and preserves second precision', async () => {
    const { fixture, root } = await render('standards');
    const http = TestBed.inject(HttpTestingController);
    const review = fixture.componentInstance.review;
    const gate = { enabled: true, maximumSize: 8, deadlineMinutes: 17, advisor: { mode: 'off' }, urgentTags: ['fast'] };
    const settings = review.snapshot()!.settings.map(row => row.id === 'batchGate' ? { ...row, standard: gate }
      : row.id === 'testing' ? { ...row, standard: 'strict' } : row);
    settings.push({ ...settings[1], id: 'codingEmergencyLimitSeconds', standard: 125 });
    review.snapshot.set({ version: 3, settings });
    fixture.detectChanges();
    const field = root.querySelector<HTMLInputElement>('#standard-batchGate-maximumSize')!;
    field.value = '6';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="settings-preview"]')!.click();
    const request = http.expectOne('/api/settings/preview');
    const changes = { batchGate: { ...gate, maximumSize: 6 } };
    expect(request.request.body.changes).toEqual(changes);
    const plan = { version: 3, changes: [{ id: 'batchGate', projects: [] }] };
    request.flush(plan);
    await vi.waitFor(() => expect(review.busy()).toBe(false));
    fixture.detectChanges();
    document.querySelector<HTMLButtonElement>('[data-testid="settings-save"]')!.click();
    const write = http.expectOne('/api/settings/standards');
    expect(write.request.body).toEqual({ version: 3, changes });
    write.flush({ ...plan, saved: true });
    await vi.waitFor(() => http.expectOne('/api/settings/standards').flush({ version: 4, settings }));
    await fixture.whenStable();
    expect(review.byId().get('codingEmergencyLimitSeconds')?.standard).toBe(125);
    http.verify();
  });

  it('keeps the typed draft through preview and back until it is discarded', async () => {
    const { fixture, root } = await render('standards');
    const http = TestBed.inject(HttpTestingController);
    const field = () => root.querySelector<HTMLInputElement>('#standard-maxParallelism')!;
    const press = (label: string) => {
      const buttons = Array.from(document.querySelectorAll('button'));
      const button = buttons.find(item => item.textContent?.trim() === label)!;
      button.click();
      fixture.detectChanges();
    };
    field().value = '';
    field().dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(root.querySelector<HTMLButtonElement>('[data-testid="settings-preview"]')!.disabled).toBe(true);
    field().value = '6';
    field().dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(root.textContent).toContain('1 change');
    press('Affected projects');
    expect(root.querySelector('[aria-label="Draft changes"]')?.textContent).toContain('Project 0, Project 1, Project 2');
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
    expect(document.querySelector('[role=dialog]')?.textContent).toContain('1 card → 6 cards');
    press('Cancel');
    expect(field().value).toBe('6');
    press('Discard');
    expect(field().value).toBe('1');
    expect(root.querySelector('[aria-label="Draft changes"]')).toBeNull();
    http.verify();
  });
});
