import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { WikiRecentEdit } from '../../../../models/project-docs.model';
import type { RegistryProjectSummary, RegistryWorkspaceListItem } from '../../../../models/task.model';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { WorkspaceWikiComponent } from './workspace-wiki.component';

function edit(relPath: string, title: string, at: string): WikiRecentEdit {
  return { relPath, title, author: 'Mara', authorDateUtc: at, sha: `${relPath}-sha`, shortSha: 'abc1234', subject: `Update ${title}` };
}

function project(id: string, displayName: string): RegistryProjectSummary {
  return { id, displayName, workspaceId: 'ws', archived: false } as RegistryProjectSummary;
}

const WORKSPACE: RegistryWorkspaceListItem = {
  id: 'ws', displayName: 'Product', sortOrder: 0, isDefault: true, color: null, createdAt: '',
  projects: [project('PROJ-1', 'Alpha'), project('PROJ-2', 'Beta')],
};

describe('WorkspaceWikiComponent (AGT-5116)', () => {
  async function mount() {
    TestBed.configureTestingModule({
      imports: [WorkspaceWikiComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(ProjectLookupService).setWorkspaces([WORKSPACE]);
    TestBed.inject(WorkspaceScopeService).select('ws');
    const fixture = TestBed.createComponent(WorkspaceWikiComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Alpha/wiki/recent?limit=20').flush({ projectName: 'Alpha', baseDir: 'docs', exists: true,
      edits: [edit('guide.md', 'Guide', '2026-12-14T10:00:00Z'), edit('start.md', 'Start here', '2026-12-12T10:00:00Z')] });
    http.expectOne('/api/projects/Beta/wiki/recent?limit=20').flush({ projectName: 'Beta', baseDir: 'docs', exists: true,
      edits: [edit('runbook.md', 'Runbook', '2026-12-13T10:00:00Z')] });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return { fixture, root: fixture.nativeElement as HTMLElement };
  }

  const pages = (root: HTMLElement) => Array.from(root.querySelectorAll('[data-testid="workspace-wiki-page"] .workspace-wiki__page')).map(entry => entry.textContent!.trim());

  it('lists the changed pages of every project newest first and narrows them by project', async () => {
    const { fixture, root } = await mount();
    expect(pages(root)).toEqual(['Guide', 'Runbook', 'Start here']);
    expect(Array.from(root.querySelectorAll('[data-testid="workspace-wiki-page-project"]')).map(entry => entry.textContent)).toEqual(['Alpha', 'Beta', 'Alpha']);
    expect(root.querySelectorAll('[data-testid="workspace-wiki-project"]')).toHaveLength(2);

    const select = root.querySelector<HTMLSelectElement>('[data-testid="workspace-wiki-project-filter"]')!;
    select.value = 'Beta';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(pages(root)).toEqual(['Runbook']);
    expect(root.querySelectorAll('[data-testid="workspace-wiki-project"]')).toHaveLength(1);
  });

  it('opens a page in its project wiki and a project wiki from the table', async () => {
    const { root } = await mount();
    const tabs = TestBed.inject(StudioTabStateService);
    root.querySelector<HTMLButtonElement>('[data-testid="workspace-wiki-page"] button')!.click();
    expect(tabs.activeTab()).toMatchObject({ kind: 'hub', projectName: 'Alpha', section: 'wiki',
      wikiTarget: { kind: 'page', relPath: 'guide.md', title: 'Guide' } });
    root.querySelectorAll<HTMLButtonElement>('[data-testid="workspace-wiki-open-project"]')[1].click();
    expect(tabs.activeTab()).toMatchObject({ kind: 'hub', projectName: 'Beta', section: 'wiki' });
  });
});
