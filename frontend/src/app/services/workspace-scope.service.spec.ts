import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { GroupedJobs, RegistryProjectSummary, RegistryWorkspaceListItem, TaskInfo } from '../models/task.model';
import { ProjectLookupService } from './project-lookup.service';
import { TaskService } from './task.service';
import { WorkspaceScopeService, scopeGrouped, workedInWorkspace } from './workspace-scope.service';

const STORAGE_KEY = 'studio.workspaceScope';

function card(projectName: string, state: string, id: string): TaskInfo {
  return { id, key: id, taskKey: `${projectName}::${id}`, title: id, state, projectName } as TaskInfo;
}

function lanes(over: Partial<GroupedJobs>): GroupedJobs {
  return {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [], ...over,
  };
}

function project(id: string, displayName: string, workspaceId: string): RegistryProjectSummary {
  return { id, displayName, workspaceId, archived: false } as RegistryProjectSummary;
}

function workspace(id: string, isDefault: boolean, projects: RegistryProjectSummary[]): RegistryWorkspaceListItem {
  return { id, displayName: id.toUpperCase(), sortOrder: 0, isDefault, color: null, createdAt: '', projects };
}

const MEMO = workspace('memo', true, [project('memo-wiki', 'MemoWikis', 'memo')]);
const STUDIO = workspace('studio', false, [project('agt', 'Agent Studio', 'studio')]);
const PRIVATE = workspace('private', false, [project('family', 'Family', 'private')]);

const GROUPED = lanes({
  ready: [card('MemoWikis', '2-ready', 'M-1'), card('Agent Studio', '2-ready', 'A-1')],
  progress: [card('Agent Studio', '3-progress', 'A-2')],
  autoReview: [card('Agent Studio', '4-auto-review', 'A-3')],
  review: [card('Agent Studio', '4-auto-review', 'A-3')],
  completed: [card('Family', '6-completed', 'F-1')],
});

describe('workedInWorkspace (AGT-5115)', () => {
  it('picks the workspace with the most running cards over the registry default', () => {
    expect(workedInWorkspace([MEMO, STUDIO, PRIVATE], GROUPED)).toBe('studio');
  });

  it('falls back to open cards, then to the registry default', () => {
    const open = lanes({ ready: [card('Family', '2-ready', 'F-2'), card('Family', '2-ready', 'F-3'), card('MemoWikis', '2-ready', 'M-1')] });
    expect(workedInWorkspace([MEMO, STUDIO, PRIVATE], open)).toBe('private');
    expect(workedInWorkspace([STUDIO, MEMO, PRIVATE], lanes({}))).toBe('memo');
    expect(workedInWorkspace([], lanes({}))).toBe('');
  });
});

describe('scopeGrouped (AGT-5115)', () => {
  it('keeps only the cards of the named projects in every lane', () => {
    const scoped = scopeGrouped(GROUPED, new Set(['Family']));
    expect(scoped.ready).toEqual([]);
    expect(scoped.progress).toEqual([]);
    expect(scoped.completed.map(task => task.id)).toEqual(['F-1']);
    expect(scopeGrouped(GROUPED, null)).toBe(GROUPED);
  });
});

describe('WorkspaceScopeService (AGT-5115)', () => {
  let stored: string | null;

  beforeEach(() => {
    stored = localStorage.getItem(STORAGE_KEY);
    localStorage.removeItem(STORAGE_KEY);
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
  });

  afterEach(() => {
    if (stored === null) localStorage.removeItem(STORAGE_KEY);
    else localStorage.setItem(STORAGE_KEY, stored);
  });

  function setup(workspaces: RegistryWorkspaceListItem[] = [MEMO, STUDIO, PRIVATE]): WorkspaceScopeService {
    TestBed.inject(ProjectLookupService).setWorkspaces(workspaces);
    const tasks = TestBed.inject(TaskService);
    tasks.grouped.set(GROUPED);
    tasks.jobs.set(Object.values(GROUPED).flat());
    return TestBed.inject(WorkspaceScopeService);
  }

  it('defaults to the workspace the user works in and settles that default', () => {
    const scope = setup();
    TestBed.tick();
    expect(scope.workspaceId()).toBe('studio');
    TestBed.inject(TaskService).grouped.set(lanes({ progress: [card('MemoWikis', '3-progress', 'M-2'), card('MemoWikis', '3-progress', 'M-3')] }));
    TestBed.tick();
    expect(scope.workspaceId()).toBe('studio');
  });

  it('limits cards and projects to the chosen workspace and keeps the choice', () => {
    const scope = setup();
    scope.select('private');
    expect(localStorage.getItem(STORAGE_KEY)).toBe('private');
    expect(scope.projectNames()).toEqual(new Set(['Family']));
    expect(scope.grouped().ready).toEqual([]);
    expect(scope.jobs().map(task => task.id)).toEqual(['F-1']);
    expect(scope.includes('Family')).toBe(true);
    expect(scope.includes('FAMILY')).toBe(true);
    expect(scope.includes('Agent Studio')).toBe(false);
    expect(scope.includes(null)).toBe(true);
  });

  it('shows every project for All workspaces and for a workspace that holds every project', () => {
    const scope = setup();
    scope.select('');
    expect(scope.workspaceId()).toBe('');
    expect(scope.projectNames()).toBeNull();
    expect(scope.grouped()).toBe(GROUPED);

    TestBed.inject(ProjectLookupService).setWorkspaces([MEMO]);
    scope.select('memo');
    expect(scope.projectNames()).toBeNull();
  });

  it('lists the active projects of the scope for the workspace-wide views (AGT-5116)', () => {
    const archived = { ...project('old', 'Old', 'private'), archived: true };
    const scope = setup([MEMO, STUDIO, { ...PRIVATE, projects: [...PRIVATE.projects, archived] }]);
    scope.select('private');
    expect(scope.projects().map(entry => entry.displayName)).toEqual(['Family']);
    scope.select('');
    expect(scope.projects().map(entry => entry.displayName)).toEqual(['MemoWikis', 'Agent Studio', 'Family']);
  });

  it('falls back to the default when the stored workspace no longer exists', () => {
    localStorage.setItem(STORAGE_KEY, 'gone');
    const scope = setup();
    expect(scope.workspaceId()).toBe('studio');
  });
});
