import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { Subject, of } from 'rxjs';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../../models/task.model';
import { CliCatalogStore } from '../../../cli';
import { NotificationService } from '@studio/ui/services/notification.service';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { TaskService } from '../../../../services/task.service';
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import { ProjectOverlaysService } from '../../state/project-overlays.service';
import { ProjectBasicsCardComponent } from './project-basics-card.component';
import { urlProject } from '../../../server-checkout/testing/server-checkout.fixtures';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../../../services/workspace-directory.provider';

describe('ProjectBasicsCardComponent (smoke)', () => {
  it('does not ask for checkout lag for a URL project without a checkout', async () => {
    const project = urlProject({ id: 'PROJ-001', displayName: 'Demo' });
    const workspaces = [{ id: 'ws-1', displayName: 'Workspace', sortOrder: 0, isDefault: true,
      color: null, createdAt: '2026-01-01T00:00:00Z', projects: [project] }] satisfies RegistryWorkspaceListItem[];
    await TestBed.configureTestingModule({
      imports: [ProjectBasicsCardComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: TaskService, useValue: { getRegistryWorkspaces: () => of(workspaces), getAllProjectSettings: () => of({}) } },
        { provide: CliCatalogStore, useValue: { ensure: () => of([]), modelsFor: () => [] } },
        { provide: NotificationService, useValue: { success: vi.fn() } },
        { provide: ProjectLookupService, useValue: { setWorkspaces: vi.fn(), allProjects: () => [project],
          getProjectDisplay: () => ({ id: project.id }) } },
        { provide: WorkspaceManagerService, useValue: { notifyRegistryChanged: vi.fn() } },
        { provide: ProjectOverlaysService, useValue: {} },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectBasicsCardComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('topic', 'repository');
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectNone('/api/projects/Demo/checkout/status');
  });

  it('compiles and instantiates', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectBasicsCardComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectBasicsCardComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    expect(fixture.componentInstance).toBeTruthy();
  });

  it.each([
    { jobs: [], message: 'Saved. Changes are active for the next pickup.' },
    { jobs: ['card-in-progress'], message: 'Saved. Changes apply after card-in-progress finishes running.' },
    { jobs: ['first-card', 'second-card'], message: 'Saved. Changes apply after first-card, second-card finish running.' },
  ])('falls a blank working directory back to the repository path and shows save status ($message)', async ({ jobs, message }) => {
    const project: RegistryProjectSummary = {
      sourceType: 'local-folder',
      id: 'PROJ-001',
      displayName: 'Demo',
      shortCode: 'DEM',
      workspaceId: 'ws-1',
      color: '#569cd6',
      cliDefault: null,
      modelDefault: null,
      sortOrder: 0,
      storageLocation: 'C:/task-store/PROJ-001/tasks',
      repositoryPath: null,
      rootPath: null,
      repositoryUrl: null,
      urls: [],
      archived: false,
      createdAt: '2026-01-01T00:00:00Z',
    };
    const updated = {
      ...project,
      repositoryPath: 'C:/Projects/demo',
      rootPath: 'C:/Projects/demo',
      configurationAppliesAfterJobIds: jobs,
    };
    const workspaces = [{
      id: 'ws-1',
      displayName: 'Workspace',
      sortOrder: 0,
      isDefault: true,
      color: null,
      createdAt: '2026-01-01T00:00:00Z',
      projects: [updated],
    }] satisfies RegistryWorkspaceListItem[];
    const taskStub = {
      updateRegistryProject: vi.fn(() => of(updated)),
      getRegistryWorkspaces: vi.fn(() => of(workspaces)),
      getAllProjectSettings: vi.fn(() => of({ Demo: { executionLocation: 'local' } })),
    };

    await TestBed.configureTestingModule({
      imports: [ProjectBasicsCardComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: TaskService, useValue: taskStub },
        { provide: CliCatalogStore, useValue: { ensure: () => of([]), modelsFor: () => [] } },
        { provide: NotificationService, useValue: { success: vi.fn() } },
        { provide: ProjectLookupService, useValue: { setWorkspaces: vi.fn(), allProjects: () => [], getProjectDisplay: () => ({ id: project.id }) } },
        { provide: WorkspaceManagerService, useValue: { notifyRegistryChanged: vi.fn(), notifyProjectRenamed: vi.fn() } },
        { provide: ProjectOverlaysService, useValue: { renameOpenProjectShell: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectBasicsCardComponent);
    fixture.componentRef.setInput('projectName', project.displayName);
    fixture.componentRef.setInput('topic', 'general');
    const component = fixture.componentInstance;
    component.project.set(project);
    component.workspaces.set(workspaces);
    component.loading.set(false);
    component.workspaceId.set(project.workspaceId);
    component.displayName.set(project.displayName);
    component.shortCode.set(project.shortCode);
    component.color.set(project.color!);
    component.repositoryPath.set('C:/Projects/demo');
    component.rootPath.set('');

    component.save();

    expect(taskStub.updateRegistryProject).toHaveBeenCalledWith(project.id, expect.objectContaining({
      repositoryPath: 'C:/Projects/demo',
      rootPath: 'C:/Projects/demo',
      clearRootPath: false,
    }));
    expect(component.savedMessage()).toBe(message);
  });

  it('warns when the project is remotely assigned without repositoryUrl', async () => {
    const project: RegistryProjectSummary = {
      sourceType: 'local-folder', id: 'PROJ-001', displayName: 'Demo', shortCode: 'DEM',
      workspaceId: 'ws-1', color: '#569cd6', cliDefault: null, modelDefault: null,
      sortOrder: 0, storageLocation: '/tasks', repositoryPath: null, rootPath: null,
      repositoryUrl: null, urls: [], archived: false, createdAt: '2026-01-01T00:00:00Z',
    };
    const workspaces = [{
      id: 'ws-1', displayName: 'Workspace', sortOrder: 0, isDefault: true,
      color: null, createdAt: '2026-01-01T00:00:00Z', projects: [project],
    }] satisfies RegistryWorkspaceListItem[];
    const taskStub = {
      getRegistryWorkspaces: vi.fn(() => of(workspaces)),
      getAllProjectSettings: vi.fn(() => of({ Demo: { executionLocation: 'agent-runner-01' } })),
    };
    await TestBed.configureTestingModule({
      imports: [ProjectBasicsCardComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: TaskService, useValue: taskStub },
        { provide: CliCatalogStore, useValue: { ensure: () => of([]), modelsFor: () => [] } },
        { provide: NotificationService, useValue: { success: vi.fn() } },
        { provide: ProjectLookupService, useValue: { setWorkspaces: vi.fn(), allProjects: () => [], getProjectDisplay: () => ({ id: project.id }) } },
        { provide: WorkspaceManagerService, useValue: { notifyRegistryChanged: vi.fn(), notifyProjectRenamed: vi.fn() } },
        { provide: ProjectOverlaysService, useValue: { renameOpenProjectShell: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectBasicsCardComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('topic', 'repository');
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectNone('/api/projects/Demo/checkout/status');
    await fixture.whenStable();
    fixture.detectChanges();

    const warning = fixture.nativeElement.querySelector(
      '[data-testid="project-remote-repository-warning"]',
    ) as HTMLElement;
    expect(warning.textContent).toContain('Remote execution is not claimable');
    expect(warning.textContent).toContain('repositoryUrl is missing');

    fixture.componentInstance.repositoryPath.set('/new-checkout');
    fixture.componentInstance.saving.set(true);
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).textContent).not.toContain('Resolve the highlighted fields');
    const beforeUnload = new Event('beforeunload', { cancelable: true }) as BeforeUnloadEvent;
    fixture.componentInstance.warnBeforeUnload(beforeUnload);
    expect(beforeUnload.defaultPrevented).toBe(true);
  });

  describe('saving the repository topic', () => {
    async function repositoryTopic() {
      const project = urlProject({ id: 'PROJ-001', displayName: 'Demo' });
      const success = vi.fn();
      const error = vi.fn();
      const registry = new Subject<RegistryProjectSummary>();
      const workspaces = [{ id: 'ws-1', displayName: 'Workspace', sortOrder: 0, isDefault: true,
        color: null, createdAt: '2026-01-01T00:00:00Z', projects: [{ ...project, workspaceId: 'ws-1' }] }];
      await TestBed.configureTestingModule({
        imports: [ProjectBasicsCardComponent],
        providers: [
          WORKSPACE_DIRECTORY_PROVIDER,
          provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
          { provide: TaskService, useValue: { updateRegistryProject: () => registry,
            getRegistryWorkspaces: () => of(workspaces), getAllProjectSettings: () => of({}) } },
          { provide: CliCatalogStore, useValue: { ensure: () => of([]), modelsFor: () => [] } },
          { provide: NotificationService, useValue: { success, error } },
          { provide: ProjectLookupService, useValue: { setWorkspaces: vi.fn(), allProjects: () => [project],
            getProjectDisplay: () => ({ id: project.id }) } },
          { provide: WorkspaceManagerService, useValue: { notifyRegistryChanged: vi.fn() } },
          { provide: ProjectOverlaysService, useValue: {} },
        ],
      }).compileComponents();
      const fixture = TestBed.createComponent(ProjectBasicsCardComponent);
      fixture.componentRef.setInput('projectName', 'Demo');
      fixture.componentRef.setInput('topic', 'repository');
      fixture.detectChanges();
      const http = TestBed.inject(HttpTestingController);
      http.expectOne('/api/projects/settings').flush({ Demo: { repositoryVisibility: 'public', integrationBranch: 'main' } });
      const card = fixture.componentInstance;
      const message = (id: string) => {
        fixture.detectChanges();
        return fixture.nativeElement.querySelector(`[data-testid="project-basics-save-${id}"]`)?.textContent.trim() ?? null;
      };
      const saveRegistry = () => {
        registry.next({ ...project, workspaceId: 'ws-1', repositoryUrl: card.repositoryUrl() });
        registry.complete();
      };
      return { fixture, http, card, message, success, error, saveRegistry };
    }

    it('shows no success while a repository write is pending', async () => {
      const { http, card, message, success, saveRegistry } = await repositoryTopic();
      card.repositoryUrl.set('https://github.com/acme/other');
      card.repository()!.branch.set('develop');
      card.save();
      saveRegistry();

      const branch = http.expectOne('/api/projects/Demo/integration-branch');
      expect(message('success')).toBeNull();
      expect(success).not.toHaveBeenCalled();
      expect(card.saving()).toBe(true);
      const leave = new Event('beforeunload', { cancelable: true }) as BeforeUnloadEvent;
      card.warnBeforeUnload(leave);
      expect(leave.defaultPrevented).toBe(true);

      branch.flush({ integrationBranch: 'develop' });
      expect(message('success')).toBe('Project basics saved.');
      expect(success).toHaveBeenCalledExactlyOnceWith('Project basics saved.');
      expect(card.saving()).toBe(false);
    });

    it('names the field of a failed write and the fields that were not written after it', async () => {
      const { http, card, message, success, saveRegistry } = await repositoryTopic();
      card.repositoryUrl.set('https://github.com/acme/other');
      card.repository()!.branch.set('develop');
      card.repository()!.coAuthorName.set('Robin');
      card.repository()!.coAuthorEmail.set('1+robin@users.noreply.github.com');
      card.save();
      saveRegistry();
      http.expectOne('/api/projects/Demo/integration-branch').flush(
        { error: 'Branch refused.' }, { status: 400, statusText: 'Bad Request' });

      expect(message('error')).toBe('Integration branch was not saved: Branch refused. Also not saved: Human co-author.');
      expect(message('success')).toBeNull();
      expect(success).not.toHaveBeenCalled();
      http.expectNone('/api/projects/Demo/commit-co-author');
      expect(card.pageChanges()).toEqual(['Integration branch', 'Human co-author']);

      card.save();
      http.expectOne('/api/projects/Demo/integration-branch').flush({ integrationBranch: 'develop' });
      http.expectOne('/api/projects/Demo/commit-co-author').flush({
        commitCoAuthor: { name: 'Robin', email: '1+robin@users.noreply.github.com' } });
      expect(message('success')).toBe('Repository settings saved. Recheck readiness to confirm.');
    });

    it('writes the repository values and reports a failure after the person left the topic', async () => {
      const { fixture, http, card, error, saveRegistry } = await repositoryTopic();
      card.repositoryUrl.set('https://github.com/acme/other');
      card.repository()!.branch.set('develop');
      card.save();
      fixture.destroy();
      saveRegistry();
      http.expectOne('/api/projects/Demo/integration-branch').flush(
        { error: 'Branch refused.' }, { status: 400, statusText: 'Bad Request' });
      expect(error).toHaveBeenCalledExactlyOnceWith('Integration branch was not saved: Branch refused.');
    });
  });
});
