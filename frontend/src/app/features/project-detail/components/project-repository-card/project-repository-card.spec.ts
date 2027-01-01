import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ProjectRepositoryCardComponent, type RepositorySaveFailure } from './project-repository-card';

describe('ProjectRepositoryCardComponent', () => {
  async function render(settings: Record<string, unknown> | null) {
    await TestBed.configureTestingModule({
      imports: [ProjectRepositoryCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectRepositoryCardComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const read = http.expectOne('/api/projects/settings?project=Demo');
    if (settings === null) read.flush(null, { status: 503, statusText: 'Unavailable' });
    else read.flush({ Demo: settings });
    fixture.detectChanges();
    return { fixture, http, root: fixture.nativeElement as HTMLElement };
  }

  it('distinguishes a failed settings read from an unrecorded repository', async () => {
    const { root, http } = await render(null);
    expect(root.querySelector('[data-testid="project-repository-visibility-unrecorded"]')).toBeNull();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('HTTP 503');
    expect(root.querySelector('input:enabled')).toBeNull();
    http.verify();
  });

  it('marks both fields for remedy links and says when visibility is not recorded', async () => {
    const { root, http } = await render({ repositoryVisibility: null, integrationBranch: null });

    expect(root.querySelector('[data-setting-key="repository-visibility"]')).not.toBeNull();
    expect(root.querySelector('[data-setting-key="integration-branch"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="project-repository-visibility-unrecorded"]')).not.toBeNull();
    http.verify();
  });

  const type = (root: HTMLElement, testid: string, value: string) => {
    const input = root.querySelector(`[data-testid="${testid}"]`) as HTMLInputElement;
    input.value = value;
    input.dispatchEvent(new Event('input'));
  };
  const save = (card: ProjectRepositoryCardComponent) => {
    const results: (RepositorySaveFailure | null)[] = [];
    card.saveChanges().subscribe(result => results.push(result));
    return results;
  };

  it('records the visibility and the integration branch through their project routes', async () => {
    const { fixture, http, root } = await render({ repositoryVisibility: null, integrationBranch: 'main' });
    const card = fixture.componentInstance;

    (root.querySelector('[data-testid="project-repository-visibility-private"]') as HTMLButtonElement).click();
    type(root, 'project-integration-branch-input', ' develop ');
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="project-repository-visibility-unrecorded"]')).toBeNull();
    expect(card.changes()).toEqual(['Repository visibility', 'Integration branch']);
    http.expectNone('/api/projects/Demo/repository-visibility');

    const results = save(card);
    const visibility = http.expectOne('/api/projects/Demo/repository-visibility');
    expect(visibility.request.method).toBe('PUT');
    expect(visibility.request.body).toEqual({ visibility: 'private' });
    visibility.flush({ repositoryVisibility: 'private' });
    const branch = http.expectOne('/api/projects/Demo/integration-branch');
    expect(branch.request.body).toEqual({ branch: 'develop' });
    expect(results).toEqual([]);
    branch.flush({ integrationBranch: 'develop' });
    expect(results).toEqual([null]);
    expect(card.changes()).toEqual([]);
    http.verify();
  });

  it('names a refused branch, keeps it staged and retries only that write', async () => {
    const { fixture, http } = await render({ repositoryVisibility: 'public', integrationBranch: 'main' });
    const card = fixture.componentInstance;
    card.visibility.set('private');
    card.branch.set('develop');
    const refused = save(card);
    http.expectOne('/api/projects/Demo/repository-visibility').flush({ repositoryVisibility: 'private' });
    http.expectOne('/api/projects/Demo/integration-branch').flush(
      { error: 'Branch refused' }, { status: 400, statusText: 'Bad Request' });
    expect(refused).toEqual([{ field: 'Integration branch', detail: 'Branch refused' }]);
    expect(card.changes()).toEqual(['Integration branch']);
    expect(card.branch()).toBe('develop');

    const retried = save(card);
    http.expectNone('/api/projects/Demo/repository-visibility');
    http.expectOne('/api/projects/Demo/integration-branch').flush({ integrationBranch: 'develop' });
    expect(retried).toEqual([null]);
    card.branch.set('other');
    card.discard();
    expect(card.branch()).toBe('develop');
    http.verify();
  });

  it('shows the recorded co-author and clears it through the owner route', async () => {
    const { fixture, http, root } = await render({
      commitCoAuthor: { name: 'Robin Owner', email: '4242+robin@users.noreply.github.com' },
    });
    expect(root.querySelector('[data-setting-key="commit-co-author"]')!.textContent).toContain('users.noreply.github.com');
    expect((root.querySelector('[data-testid="project-commit-co-author-name"]') as HTMLInputElement).value).toBe('Robin Owner');
    expect(fixture.componentInstance.changes()).toEqual([]);

    type(root, 'project-commit-co-author-name', '');
    type(root, 'project-commit-co-author-email', ' ');
    const results = save(fixture.componentInstance);
    const cleared = http.expectOne('/api/projects/Demo/commit-co-author');
    expect(cleared.request.method).toBe('PUT');
    expect(cleared.request.body).toEqual({ name: '', email: '' });
    cleared.flush({ commitCoAuthor: null });
    expect(results).toEqual([null]);
    expect(fixture.componentInstance.savedCoAuthor()).toBeNull();
    http.verify();
  });

  it('names the Owner when the co-author change is refused', async () => {
    const { fixture, http, root } = await render({
      commitCoAuthor: { name: 'Robin Owner', email: '4242+robin@users.noreply.github.com' },
    });
    type(root, 'project-commit-co-author-email', '1+other@users.noreply.github.com');
    const results = save(fixture.componentInstance);
    http.expectOne('/api/projects/Demo/commit-co-author').flush('no', { status: 403, statusText: 'Forbidden' });

    expect(results).toEqual([{ field: 'Human co-author', detail: 'Only the Owner can change this setting.' }]);
    fixture.componentInstance.discard();
    expect(fixture.componentInstance.coAuthorEmail()).toBe('4242+robin@users.noreply.github.com');
    http.verify();
  });

  it('reports the status when the server gives no reason', async () => {
    const { fixture, http } = await render({ repositoryVisibility: 'public' });
    fixture.componentInstance.visibility.set('private');
    const results = save(fixture.componentInstance);
    http.expectOne('/api/projects/Demo/repository-visibility').flush('no', { status: 500, statusText: 'Error' });
    expect(results).toEqual([{ field: 'Repository visibility', detail: 'The server answered HTTP 500.' }]);
    http.verify();
  });
});
