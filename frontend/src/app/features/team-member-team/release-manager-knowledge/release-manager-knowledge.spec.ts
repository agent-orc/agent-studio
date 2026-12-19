import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ReleaseKnowledge, ReleaseManagerKnowledgeComponent, ResponsibleDeployRun } from './release-manager-knowledge';

const BASE = '/api/projects/PROJ-007/deploy';
const CONTENT = '# Release\n\n## How to deploy\n\nRun the stage deploy first.\n\n## What to watch for\n\n## How to verify\n\n## How to roll back\n';

function run(id: string, responsible: string | null, createdAtUtc: string, environmentId = 'stage'): ResponsibleDeployRun {
  return {
    id, environmentId, state: 'succeeded', createdAtUtc,
    responsibleMemberId: responsible, responsibleMemberName: responsible ? 'Rhea' : null,
  };
}

function knowledge(overrides: Partial<ReleaseKnowledge>): ReleaseKnowledge {
  return {
    projectId: 'PROJ-007', path: '.agents/deploy/RELEASE.md', exists: true, content: CONTENT,
    digest: 'sha256:abc', missingSections: [], hint: null, ...overrides,
  };
}

async function mount(projectId: string | null = 'PROJ-007') {
  await TestBed.configureTestingModule({
    imports: [ReleaseManagerKnowledgeComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }).compileComponents();
  const fixture = TestBed.createComponent(ReleaseManagerKnowledgeComponent);
  fixture.componentRef.setInput('projectId', projectId);
  fixture.componentRef.setInput('instanceId', 'tm_release_1');
  fixture.detectChanges();
  return { fixture, http: TestBed.inject(HttpTestingController) };
}

async function settle(fixture: { detectChanges(): void; whenStable(): Promise<unknown> }): Promise<void> {
  for (let i = 0; i < 6; i++) await Promise.resolve();
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
}

const find = (host: HTMLElement, id: string) => host.querySelector(`[data-testid="${id}"]`);

describe('ReleaseManagerKnowledgeComponent', () => {
  it('renders the knowledge file with an edit action and lists the runs this member is responsible for', async () => {
    const { fixture, http } = await mount();
    http.expectOne(`${BASE}/release-knowledge`).flush(knowledge({}));
    http.expectOne(`${BASE}/deployments`).flush([
      run('older', 'tm_release_1', '2026-12-14T10:00:00Z'),
      run('other', 'tm_someone_else', '2026-12-15T10:00:00Z'),
      run('newer', 'tm_release_1', '2026-12-16T10:00:00Z', 'production'),
    ]);
    await settle(fixture);
    const host = fixture.nativeElement as HTMLElement;

    expect(find(host, 'release-knowledge-content')?.textContent).toContain('Run the stage deploy first.');
    expect(find(host, 'release-knowledge-edit')).not.toBeNull();
    expect(find(host, 'release-knowledge-hint')).toBeNull();
    const rows = Array.from(find(host, 'release-knowledge-runs')!.querySelectorAll('li'))
      .map(row => row.getAttribute('data-testid'));
    expect(rows).toEqual(['release-knowledge-run-newer', 'release-knowledge-run-older']);
    const state = host.querySelector('[data-testid="release-knowledge-run-newer"] [data-testid="release-knowledge-run-state"]');
    expect(state?.textContent).toContain('Succeeded');
    http.verify();
  });

  it('shows the hint and a create action without errors when the file is absent, then saves through PUT', async () => {
    const { fixture, http } = await mount();
    http.expectOne(`${BASE}/release-knowledge`).flush(knowledge({
      exists: false, content: null, digest: null, hint: 'No deploy knowledge yet',
      missingSections: ['How to deploy', 'What to watch for', 'How to verify', 'How to roll back'],
    }));
    http.expectOne(`${BASE}/deployments`).flush([]);
    await settle(fixture);
    const host = fixture.nativeElement as HTMLElement;

    expect(find(host, 'release-knowledge-hint')?.textContent).toContain('No deploy knowledge yet');
    expect(find(host, 'release-knowledge-missing')).toBeNull();
    expect(host.querySelectorAll('[role="alert"]').length).toBe(0);
    expect(find(host, 'release-knowledge-runs')?.textContent).toContain('No deploy runs');

    (find(host, 'release-knowledge-create') as HTMLButtonElement).click();
    fixture.detectChanges();
    const draft = find(host, 'release-knowledge-draft') as HTMLTextAreaElement;
    expect(draft.value).toContain('## How to roll back');
    draft.value = CONTENT;
    draft.dispatchEvent(new Event('input'));
    (find(host, 'release-knowledge-save') as HTMLButtonElement).click();

    const put = http.expectOne(`${BASE}/release-knowledge`);
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ content: CONTENT });
    put.flush({ ...knowledge({}), commitSha: 'a'.repeat(40) });
    await settle(fixture);

    expect(find(host, 'release-knowledge-content')?.textContent).toContain('Run the stage deploy first.');
    expect(find(host, 'release-knowledge-draft')).toBeNull();
    http.verify();
  });

  it('keeps the editor open and shows the refusal when the save fails', async () => {
    const { fixture, http } = await mount();
    http.expectOne(`${BASE}/release-knowledge`).flush(knowledge({}));
    http.expectOne(`${BASE}/deployments`).flush([]);
    await settle(fixture);
    const host = fixture.nativeElement as HTMLElement;

    (find(host, 'release-knowledge-edit') as HTMLButtonElement).click();
    fixture.detectChanges();
    (find(host, 'release-knowledge-save') as HTMLButtonElement).click();
    http.expectOne(`${BASE}/release-knowledge`)
      .flush({ error: 'Project checkout has pre-existing changes.' }, { status: 409, statusText: 'Conflict' });
    await settle(fixture);

    expect(find(host, 'release-knowledge-save-error')?.textContent).toContain('pre-existing changes');
    expect(find(host, 'release-knowledge-draft')).not.toBeNull();
    http.verify();
  });

  it('explains that a workspace placement has no deploy knowledge and calls no API', async () => {
    const { fixture, http } = await mount(null);
    await settle(fixture);
    const host = fixture.nativeElement as HTMLElement;

    expect(find(host, 'release-knowledge-workspace-note')?.textContent)
      .toContain('Deploy knowledge belongs to a project. Place the Release manager in a project to show and edit its .agents/deploy/RELEASE.md.');
    expect(find(host, 'release-knowledge-runs')).toBeNull();
    http.expectNone(() => true);
    http.verify();
  });
});
