import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { of, throwError, type Observable } from 'rxjs';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import type { CreateRegistryProjectRequest } from '../../../../models/task.model';
import { AuthSessionState } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';
import { TeamTemplateApi } from '../../../../services/team-template-api';
import { CliCatalogStore } from '../../../cli';
import { RemoteHostsService, seedRemoteHosts, type RemoteHost } from '../../../remote-hosts';
import { ServerCheckoutStore, type ServerCheckoutStatus } from '../../../server-checkout';
import { urlProject } from '../../../server-checkout/testing/server-checkout.fixtures';
import { OnboardProjectDialogComponent } from './onboard-project-dialog.component';

const REACHABLE = '/api/v1/management/github-app/repositories';
const URL = 'https://github.com/acme/fresh-site.git';
const LIST = { connected: true, problem: null, repositories: [
  { name: 'acme/fresh-site', cloneUrl: URL, private: true, defaultBranch: 'trunk' },
  { name: 'acme/library', cloneUrl: 'https://github.com/acme/library.git', private: false, defaultBranch: 'main' },
] };

function host(id: string, overrides: Partial<RemoteHost> = {}): RemoteHost {
  return { ...seedRemoteHosts(0)[0], id, name: id, role: 'remote', serviceRole: 'coding', status: 'online', liveDataState: 'ready', ...overrides };
}

interface Setup {
  profile?: 'local' | 'networked';
  role?: 'owner' | 'contributor';
  repositories?: unknown;
  local?: boolean;
  models?: { id: string; isDefault?: boolean; available?: boolean; deprecated?: boolean }[];
  hosts?: RemoteHost[];
  create?: () => Observable<unknown>;
}

describe('OnboardProjectDialogComponent', () => {
  let fixture: ComponentFixture<OnboardProjectDialogComponent>;
  let submitted: CreateRegistryProjectRequest[];
  const query = <T extends HTMLElement>(id: string) => document.querySelector<T>(`[data-testid="onboard-project-${id}"]`);
  const text = (id: string) => query(id)?.textContent?.replace(/\s+/g, ' ').trim();
  const settle = async () => { await fixture.whenStable(); fixture.detectChanges(); };
  async function type(id: string, value: string) {
    const field = query<HTMLInputElement>(id)!;
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await settle();
  }
  async function click(id: string) { query(id)!.click(); await settle(); }
  const primaries = () => [...document.querySelectorAll('.dialog .btn--primary')].map(button => button.textContent!.trim());

  beforeEach(() => { submitted = []; });
  afterEach(() => { fixture?.destroy(); document.body.innerHTML = ''; });

  async function open(options: Setup = {}) {
    const statuses = signal<Record<string, ServerCheckoutStatus>>({});
    const hosts = signal<RemoteHost[]>(options.hosts ?? []);
    const manager = { onboardProjectOpen: signal(false), onboardWorkspaceId: signal<string | null>(null),
      closeProjectOnboard: vi.fn(() => manager.onboardProjectOpen.set(false)),
      refreshAfterProjectCreate: vi.fn(() => manager.onboardProjectOpen.set(false)), notifyRegistryChanged: vi.fn(), openCreate: vi.fn() };
    const checkout = { enabled: signal(true), startForNewProject: vi.fn(), start: vi.fn(), statusFor: (id: string) => statuses()[id] ?? null };
    const tabs = { open: vi.fn() };
    const createTask = { open: vi.fn() };
    const hostRegistry = { hosts, ensureLoaded: vi.fn(), refresh: vi.fn() };
    const project = urlProject({ displayName: 'Library', shortCode: 'LIB', repositoryUrl: 'https://github.com/Acme/library' });
    await TestBed.configureTestingModule({
      imports: [OnboardProjectDialogComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: WorkspaceManagerService, useValue: manager },
        { provide: TaskService, useValue: {
          standaloneRegistry: signal(false),
          createRegistryProject: (body: CreateRegistryProjectRequest) => {
            submitted.push(body);
            return options.create?.() ?? of({ id: 'PROJ-9', displayName: body.displayName, repositoryPath: body.repositoryPath ?? null });
          },
          getRegistryWorkspaces: () => of([
            { id: 'ws-other', displayName: 'Other', projects: [] }, { id: 'ws-default', displayName: 'Default', projects: [project] }]),
          getAllProjectSettings: () => of({ Library: { executionLocation: 'hosting-01-coding' } }),
          getProjectPaths: () => of([{ name: 'Fresh Site', path: '/store/PROJ-9', rootPath: '' }]),
        } },
        { provide: CliCatalogStore, useValue: { ensure: () => of(null), modelsFor: () => options.models ?? [{ id: 'model-1' }] } },
        { provide: RemoteHostsService, useValue: hostRegistry },
        { provide: ServerCheckoutStore, useValue: checkout },
        { provide: StudioTabStateService, useValue: tabs },
        { provide: TeamTemplateApi, useValue: { list: () => of({ templates: [] }) } },
      ],
    }).compileComponents();
    const profile = options.profile ?? 'local';
    TestBed.inject(AuthSessionState).status.set({ profile, authenticated: true, bootstrapRequired: false,
      user: profile === 'local' ? null : { role: options.role ?? 'owner' } } as never);
    fixture = TestBed.createComponent(OnboardProjectDialogComponent);
    fixture.componentInstance.firstCard.subscribe(createTask.open);
    document.body.append(fixture.nativeElement);
    manager.onboardWorkspaceId.set('ws-default');
    manager.onboardProjectOpen.set(true);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/execution-capability').flush({ localCodingAdmitted: options.local ?? true });
    http.expectOne(request => request.url.endsWith('/defaults')).flush(options.models ? {} : { defaultCliType: 'codex', defaultModel: 'model-7' });
    const list = http.match(REACHABLE);
    for (const request of list) {
      if (options.repositories === 'forbidden') request.flush({}, { status: 403, statusText: 'Forbidden' });
      else request.flush(options.repositories ?? { connected: false, repositories: [], problem: null });
    }
    await settle();
    return { http, manager, checkout, tabs, createTask, hosts, hostRegistry, listRequests: list.length,
      report: async (status: Partial<ServerCheckoutStatus>) => {
        statuses.set({ 'PROJ-9': { projectId: 'PROJ-9', step: null, repositoryUrl: URL, repositoryPath: null, branch: null, error: null, state: 'running', ...status } });
        await settle();
      } };
  }

  it.each([
    [[{ id: 'gated', isDefault: true, available: false }, { id: 'old', deprecated: true }, { id: 'usable', available: true }], 'usable'],
    [[{ id: 'gated', isDefault: true, available: false }], null],
  ])('never preselects a model that no runner accepts', async (models, expected) => {
    await open({ models });
    await type('display-name', 'Fresh Site');
    await type('repository-url', URL);
    await click('submit');
    expect(submitted[0].modelDefault).toBe(expected);
  });

  it('creates a project from the four inputs and sends a working default for every other field', async () => {
    const { checkout } = await open({ hosts: [host('other-runner'), host('hosting-01-coding')], repositories: LIST });
    const fields = [...document.querySelectorAll<HTMLElement>('.dialog input, .dialog select')].map(field => field.dataset['testid']);
    expect(fields).toEqual(['display-name', 'short-code', 'workspace', 'repository-url'].map(id => `onboard-project-${id}`));
    expect(query<HTMLSelectElement>('workspace')!.value).toBe('ws-default');

    await type('display-name', 'Fresh Site');
    expect(query<HTMLInputElement>('short-code')!.value).toBe('FS');
    await type('repository-url', 'acme/fresh-site');
    expect(text('more-summary')).toBe('trunk, runner hosting-01-coding, Codex');
    await click('submit');

    expect(submitted).toEqual([{
      workspaceId: 'ws-default', displayName: 'Fresh Site', shortCode: 'FS', repositoryUrl: URL,
      cliDefault: 'codex', modelDefault: 'model-7', color: '#569cd6', executionRunner: 'hosting-01-coding',
      repositoryPath: undefined, repositorySubfolder: undefined, integrationBranch: undefined, createRepository: undefined,
    }]);
    expect(checkout.startForNewProject).toHaveBeenCalledExactlyOnceWith('PROJ-9');
  });

  it('searches the repositories of the App and marks one that already has a project', async () => {
    await open({ repositories: { ...LIST, problem: 'GitHub did not list every repository.' } });
    query('repository-url')!.focus();
    await settle();
    const options = () => [...document.querySelectorAll<HTMLElement>('[data-testid="onboard-project-repository-option"]')];
    expect(options().map(option => [...option.children].map(part => part.textContent!.trim())))
      .toEqual([['acme/fresh-site', 'Private'], ['acme/library', 'Public', 'In project Library']]);
    expect(text('repository-problem')).toBe('GitHub did not list every repository.');

    await type('repository-url', 'fresh');
    expect(options()).toHaveLength(1);
    options()[0].click();
    await settle();
    expect(query<HTMLInputElement>('repository-url')!.value).toBe(URL);
    expect(query('repository-list')).toBeNull();
  });

  it('takes a typed URL the list does not hold, and asks again for text that is neither', async () => {
    await open({ repositories: LIST });
    await type('display-name', 'Fresh Site');
    await type('repository-url', 'no such thing');
    expect(text('repository-no-match')).toContain('A full URL works too');
    await click('submit');
    expect(submitted).toEqual([]);
    expect(text('repository-error')).toBe('Choose a repository from the list or enter its http or https URL.');
    expect(document.activeElement).toBe(query('repository-url'));

    await type('repository-url', 'https://git.example.test/team/tool.git');
    await click('submit');
    expect(submitted[0].repositoryUrl).toBe('https://git.example.test/team/tool.git');
  });

  it.each([['no connected App', undefined], ['a refused list', 'forbidden']])('is a plain URL field with %s', async (_, repositories) => {
    await open({ repositories });
    const field = query<HTMLInputElement>('repository-url')!;
    expect([field.type, field.getAttribute('role')]).toEqual(['url', null]);
    field.focus();
    await settle();
    expect(query('repository-list')).toBeNull();
  });

  it('neither asks for repositories nor offers one to a person who may not connect it', async () => {
    const { listRequests } = await open({ profile: 'networked', role: 'contributor' });
    expect(listRequests).toBe(0);
    expect(query('repository-url')).toBeNull();
    expect(query('repository-owner-only')).not.toBeNull();
  });

  it('opens More options by itself only for a wrong value, with the focus on it', async () => {
    const { hosts } = await open({ local: false, profile: 'networked' });
    expect(query('more')!.getAttribute('aria-expanded')).toBe('false');
    expect(text('more-summary')).toBe('no runner, Codex');
    await click('submit');
    // A main field is wrong too, so it comes first and the section stays closed.
    expect(document.activeElement).toBe(query('display-name'));
    expect(query('runner')).toBeNull();

    await type('display-name', 'Fresh Site');
    await click('submit');
    expect(submitted).toEqual([]);
    expect(query('more')!.getAttribute('aria-expanded')).toBe('true');
    expect(document.activeElement).toBe(query('runner'));
    expect(text('runner-required')).toContain('Start a runner host');

    hosts.set([host('review', { serviceRole: 'review' }), host('offline', { status: 'offline' }), host('coding')]);
    await settle();
    expect([...query<HTMLSelectElement>('runner')!.options].map(option => [option.value, option.disabled]))
      .toEqual([['', true], ['local', true], ['offline', true], ['coding', false]]);
    await type('repository-url', URL);
    await type('integration-branch', 'bad..name');
    await click('more');
    await click('submit');
    expect(document.activeElement).toBe(query('integration-branch'));
    await type('integration-branch', 'develop');
    await type('subfolder', '../other');
    await click('more');
    await click('submit');
    expect(document.activeElement).toBe(query('subfolder'));
    await type('subfolder', 'apps/web');
    await click('submit');
    expect(submitted[0]).toMatchObject({ integrationBranch: 'develop', repositorySubfolder: 'apps/web', executionRunner: 'coding' });
  });

  it('shows a running, a failed and a finished copy, with one action for the failure', async () => {
    const { report, checkout, tabs, createTask } = await open();
    await type('display-name', 'Fresh Site');
    await type('repository-url', URL);
    await click('submit');
    const states = () => ['project', 'repository', 'runner'].map(key => query(`step-${key}`)!.dataset['state']);
    expect(query('display-name')).toBeNull();
    expect(states()).toEqual(['done', 'running', 'done']);
    expect(primaries()).toEqual([]);

    await report({ state: 'failed', error: 'GitHub could not be reached.' });
    expect(states()).toEqual(['done', 'failed', 'done']);
    expect(text('step-repository-detail')).toBe('GitHub could not be reached.');
    expect(query('step-repository')!.querySelectorAll('button')).toHaveLength(1);
    expect(primaries()).toEqual(['Try again']);
    await click('step-repository-action');
    expect(checkout.start).toHaveBeenCalledExactlyOnceWith('PROJ-9');

    await report({ state: 'ready', repositoryPath: '/srv/repository-checkouts/PROJ-9' });
    expect(states()).toEqual(['done', 'done', 'done']);
    expect(primaries()).toEqual(['Create the first card']);
    await click('first-card');
    expect(tabs.open).toHaveBeenCalledWith({ kind: 'board', projectName: 'Fresh Site' });
    expect(createTask.open).toHaveBeenCalledWith({ watchPaths: [{ name: 'Fresh Site', path: '/store/PROJ-9', rootPath: '' }],
      activeProjects: new Set(['Fresh Site']) });
    expect(query('progress')).toBeNull();
  });

  it('names a runner that stopped after the project was created and checks it again', async () => {
    const { hosts, hostRegistry } = await open({ hosts: [host('hosting-01-coding')], local: false });
    await type('display-name', 'Fresh Site');
    await click('submit');
    expect(query('step-repository')).toBeNull();
    expect(primaries()).toEqual(['Create the first card']);
    hosts.set([host('hosting-01-coding', { status: 'offline' })]);
    await settle();
    expect(text('step-runner-detail')).toBe('hosting-01-coding does not take coding work: Offline.');
    expect(primaries()).toEqual(['Check again']);
    await click('step-runner-action');
    expect(hostRegistry.refresh).toHaveBeenCalledTimes(1);
  });

  it('keeps the entries when a networked Studio cannot copy the repository', async () => {
    const refusal = (cause?: string) => throwError(() => new HttpErrorResponse({ status: 400,
      error: { code: 'server-checkout-required', cause, error: 'The App has no access to this repository.' } }));
    let cause: string | undefined = 'github-unreachable';
    const { manager } = await open({ profile: 'networked', create: () => refusal(cause) });
    await type('display-name', 'Fresh Site');
    await type('repository-url', URL);
    await click('submit');
    expect(['project', 'repository', 'runner'].map(key => query(`step-${key}`)!.dataset['state'])).toEqual(['waiting', 'failed', 'waiting']);
    expect(text('step-repository-action')).toBe('Try again');

    cause = 'app-no-access';
    await click('step-repository-action');
    expect(submitted).toHaveLength(2);
    expect(text('step-repository-detail')).toBe('The App has no access to this repository.');
    expect(text('step-repository-action')).toBe('Change repository');
    await click('step-repository-action');
    expect(query<HTMLInputElement>('display-name')!.value).toBe('Fresh Site');
    expect(document.activeElement).toBe(query('repository-url'));
    expect(manager.notifyRegistryChanged).not.toHaveBeenCalled();
  });

  it('opens the refused option when the server does not find the subfolder', async () => {
    await open({ profile: 'networked', create: () => throwError(() => new HttpErrorResponse({ status: 400,
      error: { code: 'repository-subfolder-missing', error: 'The folder does not exist.' } })) });
    await type('display-name', 'Fresh Site');
    await type('repository-url', URL);
    await click('submit');
    expect(text('error')).toBe('The folder does not exist.');
    expect(document.activeElement).toBe(query('subfolder'));
  });

  it.each(['local', 'networked'] as const)('has no checkout path field in the %s profile', async profile => {
    await open({ profile });
    await click('more');
    expect(document.querySelector('.dialog')!.textContent).not.toMatch(/checkout path/i);
    expect(query('repository-path')).toBeNull();
    expect(query('repository-folder')).toBeNull();
    expect(query('repository-choice-folder') !== null).toBe(profile === 'local');
    await type('display-name', 'Fresh Site');
    await type('repository-url', URL);
    await click('submit');
    expect(submitted[0]).toMatchObject({ repositoryUrl: URL, repositoryPath: undefined });
  });

  it('sends the chosen folder of this computer as the repository path', async () => {
    const { checkout } = await open({ hosts: [host('coding')] });
    await type('display-name', 'Fresh Site');
    await click('repository-choice-folder');
    await click('submit');
    expect(document.activeElement).toBe(query('repository-folder'));
    await type('repository-folder', '/work/fresh-site');
    await click('more');
    const runner = query<HTMLSelectElement>('runner')!;
    runner.value = 'coding';
    runner.dispatchEvent(new Event('change'));
    await settle();
    await click('submit');
    expect(text('repository-error')).toContain('needs the repository URL');
    runner.value = 'local';
    runner.dispatchEvent(new Event('change'));
    await settle();
    await click('submit');
    expect(submitted).toEqual([expect.objectContaining({ repositoryPath: '/work/fresh-site', repositoryUrl: undefined, executionRunner: undefined })]);
    expect(checkout.startForNewProject).not.toHaveBeenCalled();
    expect(text('step-repository')).toContain('Folder connected');
  });

  it('creates a new repository without a branch, subfolder or path', async () => {
    await open();
    await type('display-name', 'Fresh Site');
    await click('repository-choice-create');
    await click('submit');
    expect(document.activeElement).toBe(query('repository-owner'));
    await type('repository-owner', 'acme');
    await type('repository-name', 'fresh-site');
    await click('submit');
    expect(submitted[0]).toMatchObject({ repositoryUrl: undefined, repositoryPath: undefined, integrationBranch: undefined,
      createRepository: { owner: 'acme', name: 'fresh-site', visibility: 'private', template: 'static-web' } });
  });

  it('loads its facts once while the host list keeps changing', async () => {
    const { http, hosts, hostRegistry } = await open();
    hosts.set([host('coding')]);
    await settle();
    expect(hostRegistry.ensureLoaded).toHaveBeenCalledTimes(1);
    http.expectNone('/api/projects/execution-capability');
  });
});
