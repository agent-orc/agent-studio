import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ProjectRepositoryCardComponent } from './project-repository-card';

describe('ProjectRepositoryCardComponent', () => {
  async function render(settings: Record<string, unknown>) {
    await TestBed.configureTestingModule({
      imports: [ProjectRepositoryCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectRepositoryCardComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings').flush({ Demo: settings });
    fixture.detectChanges();
    return { fixture, http, root: fixture.nativeElement as HTMLElement };
  }

  it('marks both fields for remedy links and says when visibility is not recorded', async () => {
    const { root, http } = await render({ repositoryVisibility: null, integrationBranch: null });

    expect(root.querySelector('[data-setting-key="repository-visibility"]')).not.toBeNull();
    expect(root.querySelector('[data-setting-key="integration-branch"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="project-repository-visibility-unrecorded"]')).not.toBeNull();
    http.verify();
  });

  it('records the visibility and the integration branch through their project routes', async () => {
    const { fixture, http, root } = await render({ repositoryVisibility: null, integrationBranch: 'main' });

    (root.querySelector('[data-testid="project-repository-visibility-private"]') as HTMLButtonElement).click();
    const visibility = http.expectOne('/api/projects/Demo/repository-visibility');
    expect(visibility.request.method).toBe('PUT');
    expect(visibility.request.body).toEqual({ visibility: 'private' });
    visibility.flush({ repositoryVisibility: 'private' });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="project-repository-visibility-unrecorded"]')).toBeNull();

    const input = root.querySelector('[data-testid="project-integration-branch-input"]') as HTMLInputElement;
    input.value = ' develop ';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    (root.querySelector('[data-testid="project-integration-branch-save"]') as HTMLButtonElement).click();
    const branch = http.expectOne('/api/projects/Demo/integration-branch');
    expect(branch.request.body).toEqual({ branch: 'develop' });
    branch.flush({ integrationBranch: 'develop' });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="project-repository-notice"]')!.textContent)
      .toContain('Integration branch is set to develop.');
    http.verify();
  });

  it('shows the branch validation message and retains the saved branch', async () => {
    const { fixture, http, root } = await render({ integrationBranch: 'main' });
    const input = root.querySelector('[data-testid="project-integration-branch-input"]') as HTMLInputElement;
    input.value = 'https://example.test/repo.git';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    (root.querySelector('[data-testid="project-integration-branch-save"]') as HTMLButtonElement).click();
    http.expectOne('/api/projects/Demo/integration-branch').flush(
      { error: 'Enter a valid Git branch name, such as main or develop.' },
      { status: 400, statusText: 'Bad Request' });
    fixture.detectChanges();
    expect(input.value).toBe('main');
    expect(root.textContent).toContain('Enter a valid Git branch name');
    http.verify();
  });

  it('shows the recorded co-author and saves or clears it through the owner route', async () => {
    const { fixture, http, root } = await render({
      commitCoAuthor: { name: 'Robin Owner', email: '4242+robin@users.noreply.github.com' },
    });
    const name = root.querySelector('[data-testid="project-commit-co-author-name"]') as HTMLInputElement;
    const email = root.querySelector('[data-testid="project-commit-co-author-email"]') as HTMLInputElement;
    const save = () => root.querySelector('[data-testid="project-commit-co-author-save"]') as HTMLButtonElement;
    expect(root.querySelector('[data-setting-key="commit-co-author"]')!.textContent).toContain('users.noreply.github.com');
    expect(name.value).toBe('Robin Owner');
    expect(save().disabled).toBe(true);

    name.value = '';
    name.dispatchEvent(new Event('input'));
    email.value = ' ';
    email.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    save().click();
    const cleared = http.expectOne('/api/projects/Demo/commit-co-author');
    expect(cleared.request.method).toBe('PUT');
    expect(cleared.request.body).toEqual({ name: '', email: '' });
    cleared.flush({ commitCoAuthor: null });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="project-repository-notice"]')!.textContent)
      .toContain('New commits name no human co-author.');
    http.verify();
  });

  it('keeps the previous co-author and names the Owner when the change is refused', async () => {
    const { fixture, http, root } = await render({
      commitCoAuthor: { name: 'Robin Owner', email: '4242+robin@users.noreply.github.com' },
    });
    const email = root.querySelector('[data-testid="project-commit-co-author-email"]') as HTMLInputElement;
    email.value = '1+other@users.noreply.github.com';
    email.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    (root.querySelector('[data-testid="project-commit-co-author-save"]') as HTMLButtonElement).click();
    http.expectOne('/api/projects/Demo/commit-co-author').flush('no', { status: 403, statusText: 'Forbidden' });
    fixture.detectChanges();

    expect(fixture.componentInstance.coAuthorEmail()).toBe('4242+robin@users.noreply.github.com');
    expect(root.textContent).toContain('Only the Owner can change the human co-author.');
    http.verify();
  });

  it('stages repository edits and retries only a failed write from the page save', async () => {
    const { fixture, http } = await render({ repositoryVisibility: 'public', integrationBranch: 'main' });
    fixture.componentRef.setInput('pageSave', true);
    fixture.detectChanges();
    const card = fixture.componentInstance;
    card.setVisibility('private');
    card.branch.set('develop');
    http.expectNone('/api/projects/Demo/repository-visibility');
    card.saveChanges();
    http.expectOne('/api/projects/Demo/repository-visibility').flush({ repositoryVisibility: 'private' });
    http.expectOne('/api/projects/Demo/integration-branch').flush(
      { error: 'Branch refused' }, { status: 400, statusText: 'Bad Request' });
    expect(card.changes()).toEqual(['Integration branch']);
    expect(card.error()).toBe('Branch refused');
    card.saveChanges();
    http.expectNone('/api/projects/Demo/repository-visibility');
    http.expectOne('/api/projects/Demo/integration-branch').flush({ integrationBranch: 'develop' });
    expect(card.changes()).toEqual([]);
    card.branch.set('other');
    card.discard();
    expect(card.branch()).toBe('develop');
    http.verify();
  });

  it('restores the previous visibility when the save fails', async () => {
    const { fixture, http, root } = await render({ repositoryVisibility: 'public' });

    (root.querySelector('[data-testid="project-repository-visibility-private"]') as HTMLButtonElement).click();
    http.expectOne('/api/projects/Demo/repository-visibility').flush('no', { status: 500, statusText: 'Error' });
    fixture.detectChanges();

    expect(fixture.componentInstance.visibility()).toBe('public');
    expect(root.textContent).toContain('Repository visibility could not be saved.');
    http.verify();
  });
});
