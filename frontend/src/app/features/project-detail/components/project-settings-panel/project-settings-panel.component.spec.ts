import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { By } from '@angular/platform-browser';
import { NotificationService } from '@studio/ui/services/notification.service';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { ProjectSettingsPanelComponent } from './project-settings-panel.component';
import { ProjectBasicsCardComponent } from '../project-basics-card/project-basics-card.component';
import type { RegistryProjectSummary } from '../../../../models/task.model';
import { ServerCheckoutStore, serverCheckoutView } from '../../../server-checkout';
import { urlProject } from '../../../server-checkout/testing/server-checkout.fixtures';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../../../services/workspace-directory.provider';

const CHECKOUT_MISSING_GATE = {
  profile: null, gateApplicable: false, verifyPlan: { source: 'none', commands: [] },
  verifyDefinition: { state: 'checkout-missing', path: '.agent-studio/project.yml', message: null,
    exampleStack: null, exampleDefinition: null, examplePrepareScript: null },
};

/** Settings for one registered project with a missing checkout, under the local profile. */
async function settingsWithoutCheckout(project: RegistryProjectSummary, section = 'settings/repository') {
  const store = {
    load: vi.fn(), start: vi.fn(), statusFor: () => null,
    projectFor: (reference: { id?: string | null; name?: string | null }) =>
      project.id === reference.id || project.displayName === reference.name ? project : null,
    viewFor: (candidate: RegistryProjectSummary | null) => candidate ? serverCheckoutView(candidate, null) : null,
  };
  await TestBed.configureTestingModule({
    imports: [ProjectSettingsPanelComponent],
    providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      provideRouter([]), { provide: ServerCheckoutStore, useValue: store }],
  }).compileComponents();
  const fixture = TestBed.createComponent(ProjectSettingsPanelComponent);
  fixture.componentRef.setInput('projectName', project.displayName);
  fixture.componentRef.setInput('section', section);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne(`/api/projects/${project.displayName}/build-profile`).flush(CHECKOUT_MISSING_GATE);
  const workspaces = [{ id: 'ws-default', displayName: 'Default', sortOrder: 0, isDefault: true, color: null,
    createdAt: project.createdAt, projects: [project] }];
  for (const request of http.match(req => req.url.split('?')[0] === '/api/v1/workspaces')) request.flush(workspaces);
  for (const request of http.match(req => req.url === '/api/projects/settings')) request.flush({});
  await fixture.whenStable();
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  return {
    host,
    checkoutNotices: host.querySelectorAll('[data-testid="server-checkout-notice"]'),
    verifyNotice: host.querySelector('[data-testid="project-settings-no-verify-commands"]'),
    setupLinks: Array.from(host.querySelectorAll('[data-testid="project-settings-setup"] a')).map(link => link.getAttribute('href')),
  };
}

/**
 * Cycle 11c smoke. Compiles + instantiates the standalone component.
 * What this catches: broken templateUrl/styleUrl resolution, broken
 * inject() wiring, broken signal init, decorator metadata regressions.
 */
describe('ProjectSettingsPanelComponent (smoke)', () => {
  const library = urlProject();
  const other = urlProject({ id: 'PROJ-3', displayName: 'Garden', shortCode: 'GAR' });
  const registry = [{ id: 'ws-default', displayName: 'Default', isDefault: true, projects: [library, other] }];

  async function openSettings(section = 'settings/repository') {
    await TestBed.configureTestingModule({
      imports: [ProjectSettingsPanelComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectSettingsPanelComponent);
    fixture.componentRef.setInput('section', section);
    const select = (name: string) => {
      fixture.componentRef.setInput('projectName', name);
      fixture.detectChanges();
    };
    select('Library');
    const http = TestBed.inject(HttpTestingController);
    const basics = () => fixture.debugElement.query(By.directive(ProjectBasicsCardComponent))
      .componentInstance as ProjectBasicsCardComponent;
    const loadBasics = (name: string, branch: string) => {
      http.expectOne(req => req.url === '/api/v1/workspaces' && req.params.has('includeArchived')).flush(registry);
      http.expectOne('/api/projects/settings?project=' + name).flush({ [name]: { integrationBranch: branch } });
      fixture.detectChanges();
    };
    const readRegistry = () => {
      for (const request of http.match('/api/v1/workspaces?includeArchived=true')) request.flush(registry);
    };
    return { fixture, select, http, basics, loadBasics, readRegistry };
  }

  it('keeps the active repository and its draft when the previous registry read finishes last', async () => {
    const { fixture, select, http, basics, loadBasics } = await openSettings();
    const late = http.expectOne(req => req.url === '/api/v1/workspaces' && req.params.has('includeArchived'));
    http.expectOne('/api/projects/settings?project=Library').flush({});
    select('Garden');
    loadBasics('Garden', 'main');
    basics().repository()!.branch.set('garden-draft');
    if (!late.cancelled) late.flush(registry);
    fixture.detectChanges();
    expect(basics().project()?.id).toBe(other.id);
    expect(basics().repository()!.branch()).toBe('garden-draft');
  });

  it('finishes queued repository writes on the original project after switching', async () => {
    const { select, http, basics, loadBasics } = await openSettings();
    loadBasics('Library', 'main');
    const repository = basics().repository()!;
    repository.visibility.set('private');
    repository.branch.set('release');
    basics().save();
    const visibility = http.expectOne('/api/projects/Library/repository-visibility');
    select('Garden');
    loadBasics('Garden', 'trunk');
    visibility.flush({ repositoryVisibility: 'private' });
    http.expectNone('/api/projects/Garden/integration-branch');
    const branch = http.expectOne('/api/projects/Library/integration-branch');
    expect(branch.request.body).toEqual({ branch: 'release' });
    branch.flush({ integrationBranch: 'release' });
    expect(basics().repository()!.branch()).toBe('trunk');
    expect(basics().savedMessage()).toBeNull();
    expect(basics().saving()).toBe(false);
  });

  it('uses the selected project id for Wiki writes even after an earlier settings response', async () => {
    const { fixture, select, http } = await openSettings('settings/general');
    http.expectOne(req => req.url === '/api/v1/workspaces?includeArchived=true').flush(registry);
    const late = http.expectOne('/api/git/inventory?project=Library&view=branches');
    select('Garden');
    http.expectOne('/api/git/inventory?project=Garden&view=branches').flush({ branches: [{ name: 'trunk' }] });
    if (!late.cancelled) late.flush({ branches: [{ name: 'library-only' }] });
    fixture.detectChanges();
    const picker = fixture.nativeElement.querySelector('#project-settings-wiki-source-select') as HTMLSelectElement;
    expect(picker.disabled).toBe(true);
    http.expectOne(req => req.url === '/api/v1/workspaces?includeArchived=true').flush(registry);
    fixture.detectChanges();
    expect(Array.from(picker.options, option => option.value)).toEqual(['', 'trunk']);
    picker.value = 'trunk';
    picker.dispatchEvent(new Event('change'));
    const write = http.expectOne('/api/projects/PROJ-3');
    expect(write.request.method).toBe('PUT');
    expect(write.request.body.wikiSourceBranch).toBe('trunk');
    http.expectNone('/api/projects/PROJ-2');
    select('Library');
    write.flush({ wikiSourceBranch: 'trunk' });
    expect(fixture.componentInstance.wikiSourceBranch()).toBe('');
    expect(fixture.componentInstance.wikiSourceSaving()).toBe(false);
  });

  it.each(['before', 'after'])('shows the confirmed Wiki branch when the return registry arrives %s the save', async order => {
    const { fixture, http, select, readRegistry } = await openSettings('settings/general');
    const panel = fixture.componentInstance;
    readRegistry();
    panel.setWikiSourceBranch('release');
    const write = http.expectOne('/api/projects/' + library.id);
    select('Garden');
    readRegistry();
    expect(panel.wikiSourceSaving()).toBe(false);
    select('Library');
    if (order === 'before') {
      readRegistry();
      expect(panel.wikiSourceSaving()).toBe(true);
    }
    expect(panel.wikiSourceBranch()).toBe('');
    write.flush({ wikiSourceBranch: 'origin/release' });
    if (order === 'after') {
      expect(panel.projectId()).toBeNull();
      readRegistry();
    }
    fixture.detectChanges();
    const picker = fixture.nativeElement.querySelector('#project-settings-wiki-source-select') as HTMLSelectElement;
    expect(picker.value).toBe('origin/release');
    expect(picker.disabled).toBe(false);
  });

  it('reports a failed Wiki save for the original project while another project is saving', async () => {
    const { fixture, http, select, readRegistry } = await openSettings('settings/general');
    const panel = fixture.componentInstance;
    const notifications = TestBed.inject(NotificationService);
    readRegistry();
    panel.setWikiSourceBranch('release');
    const write = http.expectOne('/api/projects/' + library.id);
    select('Garden');
    readRegistry();
    panel.setWikiSourceBranch('trunk');
    const garden = http.expectOne('/api/projects/' + other.id);
    write.flush({ error: 'Branch unavailable' }, { status: 400, statusText: 'Bad Request' });
    expect(panel.wikiSourceSaving()).toBe(true);
    expect(panel.wikiSourceError()).toBeNull();
    expect(panel.wikiSourceBranch()).toBe('');
    expect(notifications.notifications()).toContainEqual(expect.objectContaining({
      kind: 'error', title: 'Library', message: 'Branch unavailable',
    }));
    garden.flush({ wikiSourceBranch: 'trunk' });
    expect(panel.wikiSourceBranch()).toBe('trunk');
  });

  it('keeps a staged branch when the setup checklist refreshes for the same project', async () => {
    const { fixture, http, basics, loadBasics } = await openSettings();
    loadBasics('Library', 'main');
    const field = fixture.nativeElement.querySelector('#project-integration-branch-input') as HTMLInputElement;
    field.value = 'draft';
    field.dispatchEvent(new Event('input'));
    fixture.componentInstance.reloadBuildProfileGate();
    for (const read of http.match('/api/projects/Library/build-profile')) read.flush(CHECKOUT_MISSING_GATE);
    fixture.detectChanges();
    expect(basics().repository()!.branch()).toBe('draft');
    expect(basics().pageChanges()).toEqual(['Integration branch']);
  });

  it('links review aspects to Deploy Run steps for this project', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectSettingsPanelComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectSettingsPanelComponent);
    fixture.componentRef.setInput('projectName', 'Library');
    fixture.componentInstance.openReviewAspects();
    expect(TestBed.inject(StudioTabStateService).activeTab())
      .toEqual({ kind: 'hub', projectName: 'Library', section: 'pipeline' });
    fixture.componentInstance.openRelease();
    expect(TestBed.inject(StudioTabStateService).activeTab())
      .toEqual({ kind: 'hub', projectName: 'Library', section: 'deploy' });
  });

  it('compiles + instantiates without throwing', async () => {
    expect(ProjectSettingsPanelComponent).toBeTruthy();
  });

  it('refreshes the missing steps when Project basics saves', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectSettingsPanelComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectSettingsPanelComponent);
    fixture.componentRef.setInput('projectName', 'Library');
    fixture.componentRef.setInput('section', 'settings/repository');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Library/build-profile').flush({ gateApplicable: true,
      verifyDefinition: { state: 'checkout-missing' } });
    const basics = fixture.debugElement.query(By.directive(ProjectBasicsCardComponent))
      ?.componentInstance as ProjectBasicsCardComponent;
    expect(basics).toBeTruthy();
    basics.saved.emit();
    http.expectOne('/api/projects/Library/build-profile').flush({ gateApplicable: true,
      verifyDefinition: { state: 'ready' } });
    expect(fixture.componentInstance.buildProfileGate()?.verifyDefinition?.state).toBe('ready');
  });

  it('reads the branch names only when General opens, and the settings of this project once (AGT-5641)', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectSettingsPanelComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectSettingsPanelComponent);
    fixture.componentRef.setInput('projectName', 'Library');
    fixture.componentRef.setInput('section', 'settings/execution');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    expect(http.match(request => request.url === '/api/projects/settings').map(({ request }) => request.urlWithParams))
      .toEqual(['/api/projects/settings?project=Library']);
    expect(http.match(request => request.url.startsWith('/api/git/inventory'))).toHaveLength(0);

    fixture.componentRef.setInput('section', 'settings/general');
    fixture.detectChanges();
    http.expectOne('/api/git/inventory?project=Library&view=branches')
      .flush({ branches: [{ name: 'develop', upstream: 'origin/develop' }, { name: 'alpha', upstream: null }] });
    fixture.componentInstance.wikiSourceBranch.set('origin/gone');
    expect(fixture.componentInstance.wikiBranchOptions()).toEqual(['alpha', 'develop', 'origin/develop', 'origin/gone']);
  });

  it.each(['settings', 'settings/general', 'settings/repository', 'settings/execution'])(
    'offers the missing server checkout once, above the content of %s', async section => {
      const { host, checkoutNotices, verifyNotice, setupLinks } = await settingsWithoutCheckout(urlProject(), section);
      expect(checkoutNotices).toHaveLength(1);
      expect(checkoutNotices[0].querySelector('[data-testid="server-checkout-create"]')?.textContent)
        .toContain('Create server checkout');
      expect(host.querySelector('.ps-settings__content')!.firstElementChild!.contains(checkoutNotices[0])).toBe(true);
      expect(setupLinks).toEqual([]);
      expect(verifyNotice).toBeNull();
    });

  it('keeps the complete long project name and the empty repository value in Basics', async () => {
    const displayName = 'Library' + 'North'.repeat(20);
    const { host } = await settingsWithoutCheckout(urlProject({ displayName, repositoryUrl: null }), 'settings');
    expect(host.querySelector('[data-testid="project-settings-basics-project-name"]')?.textContent).toContain(displayName);
    expect(host.querySelector('[data-testid="project-settings-basics-repository-url"]')?.textContent).toContain('No repository');
  });

  it('asks only for the repository URL while it is missing, never for a path', async () => {
    const { host, checkoutNotices, setupLinks } = await settingsWithoutCheckout(urlProject({ repositoryUrl: null }));
    expect(checkoutNotices).toHaveLength(0);
    expect(setupLinks).toEqual(['#/projects/library/settings/repository?field=repository-url']);
    expect(host.textContent).not.toMatch(/checkout path/i);
  });

  it('lists the basics directly below the missing step, each linked to its field', async () => {
    const { host } = await settingsWithoutCheckout(urlProject({ shortCode: 'LIB' }), 'settings');
    const groups = Array.from(host.querySelectorAll('.ps-settings__content > *')).map(group => group.getAttribute('data-testid'));
    expect(groups.slice(0, 3)).toEqual(['project-settings-setup', 'project-settings-basics', 'project-settings-topics']);
    const rows = Array.from(host.querySelectorAll('[data-testid="project-settings-basics"] a'));
    expect(rows.map(row => [...row.children].map(part => part.textContent!.trim()).filter(Boolean).join(': '))).toEqual([
      'Name: Library', 'Short code: LIB', 'Workspace: Default', 'Repository: https://github.com/example/library.git',
      'Integration branch: Default branch of the repository', 'Runner: Local host']);
    expect(rows.map(row => row.getAttribute('href')!.split('/settings/')[1])).toEqual(['general?field=project-name',
      'general?field=short-code', 'general?field=project-workspace', 'repository?field=repository-url',
      'repository?field=integration-branch', 'execution?field=execution-runner']);
  });

  it('lists each missing setup item with a link to its field, and drops the group when nothing is missing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectSettingsPanelComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectSettingsPanelComponent);
    fixture.componentRef.setInput('projectName', 'Library');
    const panel = fixture.componentInstance;
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const rows = () => Array.from(host.querySelectorAll<HTMLAnchorElement>('[data-testid="project-settings-setup"] a'));
    expect(rows()).toHaveLength(0);

    panel.projectId.set('PROJ-001');
    panel.localCodingAdmitted.set(false);
    panel.buildProfileGate.set({ gateApplicable: false, verifyDefinition: { state: 'missing' } } as never);
    fixture.detectChanges();
    expect(rows().map(row => row.getAttribute('href'))).toEqual([
      '#/projects/library/settings/repository?field=repository-url',
      '#/projects/library/settings/execution?field=execution-runner',
      '#/projects/library/settings/execution?field=verify-definition',
    ]);
    expect(rows().every(row => row.textContent?.includes('Missing'))).toBe(true);
    rows()[2].click();
    expect(TestBed.inject(StudioTabStateService).activeTab()).toEqual({ kind: 'hub', projectName: 'Library',
      section: 'settings/execution', settingKey: 'verify-definition' });

    panel.repositoryUrl.set('https://github.com/acme/library');
    panel.localCodingAdmitted.set(true);
    panel.buildProfileGate.set({ gateApplicable: true, verifyDefinition: { state: 'ready' } } as never);
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="project-settings-setup"]')).toBeNull();
    expect(Array.from(host.querySelectorAll('[data-testid="project-settings-topics"] a')).map(row => row.getAttribute('href')))
      .toEqual(['general', 'repository', 'agents', 'execution', 'review', 'deploy'].map(topic => `#/projects/library/settings/${topic}`));
  });
});
