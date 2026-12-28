import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { aroundEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../../models/task.model';
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import { AuthService } from '../../../../services/auth.service';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import { withStorageValues } from '../../../../../testing/browser-storage';
import { urlProject } from '../../../server-checkout/testing/server-checkout.fixtures';
import { BoardFiltersService } from '../../state/board-filters.service';
import { ServerCheckoutBoardNoticeComponent } from './server-checkout-board-notice.component';

aroundEach(async runTest => {
  const originalUrl = window.location.href;
  try {
    history.replaceState(null, '', window.location.pathname);
    await withStorageValues(localStorage, { activeProjects: null, sharedTagFilters: null, 'studio.workspaceScope': null }, runTest);
  } finally {
    history.replaceState(null, '', originalUrl);
  }
});

function project(id: string, displayName: string, workspaceId: string): RegistryProjectSummary {
  return urlProject({ id, displayName, workspaceId, repositoryUrl: `https://github.com/example/${id.toLowerCase()}.git` });
}

function workspace(id: string, projects: RegistryProjectSummary[]): RegistryWorkspaceListItem {
  return { id, displayName: id, sortOrder: 0, isDefault: id === 'default', color: null, createdAt: '', projects };
}

const WIKI = project('PROJ-26', 'MemoWikis', 'default');
const ATLAS = project('PROJ-28', 'Schulatlas', 'school');

/** The real store, filters and workspace scope over a registry answer; only HTTP and the session are faked. */
describe('ServerCheckoutBoardNoticeComponent (AGT-5531)', () => {
  let fixture: ComponentFixture<ServerCheckoutBoardNoticeComponent>;
  let http: HttpTestingController;
  let scope: WorkspaceScopeService;
  let filters: BoardFiltersService;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: signal({ authenticated: true, profile: 'local', bootstrapRequired: false }) } },
      { provide: WorkspaceManagerService, useValue: { notifyRegistryChanged: vi.fn() } },
    ] });
    http = TestBed.inject(HttpTestingController);
    scope = TestBed.inject(WorkspaceScopeService);
    filters = TestBed.inject(BoardFiltersService);
  });

  function open(workspaces: RegistryWorkspaceListItem[], workspaceId = ''): void {
    TestBed.inject(ProjectLookupService).setWorkspaces(workspaces);
    scope.select(workspaceId);
    fixture = TestBed.createComponent(ServerCheckoutBoardNoticeComponent);
    fixture.detectChanges();
  }

  const all = (testId: string) =>
    [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>(`[data-testid="${testId}"]`)];
  const lines = () => all('server-checkout-board-line');
  const names = () => lines().map(line => line.querySelector('strong')!.textContent);
  const button = (line: HTMLElement) => line.querySelector<HTMLButtonElement>('[data-testid="server-checkout-create"]')!;

  it('lists only the projects of the chosen workspace, and every project for all workspaces', () => {
    open([workspace('default', [WIKI]), workspace('school', [ATLAS])], 'school');
    expect(names()).toEqual(['Schulatlas']);
    scope.select('default');
    fixture.detectChanges();
    expect(names()).toEqual(['MemoWikis']);
    scope.select('');
    fixture.detectChanges();
    expect(names()).toEqual(['MemoWikis', 'Schulatlas']);
  });

  it('follows the project filter before the workspace, and the project board before both', () => {
    open([workspace('default', [WIKI]), workspace('school', [ATLAS])], 'default');
    filters.setExplicitSoleProject('Schulatlas');
    fixture.detectChanges();
    expect(names()).toEqual(['Schulatlas']);
    fixture.componentRef.setInput('projectScope', 'memowikis');
    fixture.detectChanges();
    expect(names()).toEqual(['MemoWikis']);
    fixture.componentRef.setInput('projectScope', 'Another project');
    fixture.detectChanges();
    expect(all('server-checkout-board-notice')).toEqual([]);
  });

  it('shows one project as one line without a separate headline', () => {
    open([workspace('default', [WIKI])]);
    expect(all('server-checkout-board-headline')).toEqual([]);
    expect(lines()[0].textContent).toContain('No server checkout');
    expect(lines()[0].textContent).toContain('https://github.com/example/proj-26.git');
  });

  it('shows the repository URL of a project that keeps it in its URL list', () => {
    open([workspace('default', [{ ...WIKI, repositoryUrl: null,
      urls: [{ id: 'repo', url: 'https://github.com/example/listed.git' }] as unknown as RegistryProjectSummary['urls'] }])]);
    expect(lines()[0].textContent).toContain('https://github.com/example/listed.git');
  });

  it('shows two projects under one headline and starts the checkout of the clicked line', () => {
    open([workspace('default', [WIKI]), workspace('school', [ATLAS])]);
    expect(all('server-checkout-board-notice')).toHaveLength(1);
    expect(all('server-checkout-board-headline').map(node => node.textContent))
      .toEqual(['2 projects have no server checkout, so their cards cannot integrate']);
    expect(lines().map(line => line.textContent!.trim().startsWith(line.querySelector('strong')!.textContent!))).toEqual([true, true]);
    expect(names()).toEqual(['MemoWikis', 'Schulatlas']);

    button(lines()[1]).click();
    fixture.detectChanges();
    http.expectNone('/api/projects/PROJ-26/server-checkout');
    expect(http.expectOne('/api/projects/PROJ-28/server-checkout').request.method).toBe('POST');
    expect(lines().map(line => line.dataset['state'])).toEqual(['missing', 'running']);
  });

  it('keeps a failed, a running and a finished checkout in their own lines', () => {
    open([workspace('default', [WIKI, ATLAS, project('PROJ-30', 'Library', 'default')])]);
    lines().forEach(line => button(line).click());
    http.expectOne('/api/projects/PROJ-26/server-checkout')
      .flush({ error: 'The clone was refused.' }, { status: 409, statusText: 'Conflict' });
    http.expectOne('/api/projects/PROJ-30/server-checkout').flush({ projectId: 'PROJ-30', state: 'ready', step: null,
      repositoryUrl: null, repositoryPath: '/srv/checkouts/PROJ-30', branch: 'develop', error: null });
    fixture.detectChanges();

    const [failed, running, ready] = lines();
    expect(failed.dataset['state']).toBe('failed');
    expect(failed.textContent).toContain('The clone was refused.');
    expect(button(failed).textContent).toBe('Try again');
    expect(running.dataset['state']).toBe('running');
    expect(running.textContent).toContain('Cloning the repository…');
    expect(button(running).disabled).toBe(true);
    expect(ready.querySelector('[data-testid="server-checkout-path"]')?.textContent).toBe('/srv/checkouts/PROJ-30');
    expect(button(ready)).toBeNull();
    expect(all('server-checkout-board-headline')[0].textContent).toContain('2 projects');

    button(failed).click();
    http.expectOne('/api/projects/PROJ-26/server-checkout');
  });

  it('shows three of four projects and the fourth on demand', () => {
    open([workspace('default', [WIKI, ATLAS, project('PROJ-30', 'Library', 'default'), project('PROJ-31', 'Tools', 'default')])]);
    expect(names()).toEqual(['MemoWikis', 'Schulatlas', 'Library']);
    const more = all('server-checkout-board-more')[0];
    expect(more.textContent!.trim()).toBe('1 more project');
    expect(more.getAttribute('aria-expanded')).toBe('false');
    more.click();
    fixture.detectChanges();
    expect(more.getAttribute('aria-expanded')).toBe('true');
    expect(names()).toEqual(['MemoWikis', 'Schulatlas', 'Library', 'Tools']);
    more.click();
    fixture.detectChanges();
    expect(lines()).toHaveLength(3);
  });
});
