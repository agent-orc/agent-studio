import { studioHint } from '../../../../testing/studio-hint';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ensureBrowserStorage, captureStorageKeys } from '../../../../testing/browser-storage';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import { SkillLibraryComponent } from './skill-library';
import type { SkillLibraryDetail, SkillLibraryEntry, SkillRevisionProposal } from './skill-library.model';

const list = '/api/workspaces/ws-1/skills';

function skill(id: string, overrides: Partial<SkillLibraryEntry> = {}): SkillLibraryEntry {
  return {
    package: id.replace('/', '-'), id, kind: 'area-best-practice', version: '1.0.0', ownerRoleId: 'quality-lead',
    roles: ['developer'], paths: ['backend/**'], modes: ['coding'], error: null,
    scope: 'product', replaces: null, status: 'candidate', ...overrides,
  };
}

const broken: SkillLibraryEntry = {
  package: 'studio-broken', id: null, kind: null, version: null, ownerRoleId: null, roles: [], paths: [], modes: [],
  error: 'schemaVersion must be 1.', scope: 'product', replaces: null,
};

function setup(): { fixture: ComponentFixture<SkillLibraryComponent>; http: HttpTestingController; element: HTMLElement } {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(SkillLibraryComponent);
  fixture.componentRef.setInput('workspaceId', 'ws-1');
  fixture.componentRef.setInput('workspaceName', 'Workspace one');
  fixture.detectChanges();
  return { fixture, http: TestBed.inject(HttpTestingController), element: fixture.nativeElement as HTMLElement };
}

function row(element: HTMLElement, key: string): HTMLElement {
  return element.querySelector<HTMLElement>(`[data-testid="skill-row-${key}"]`)!;
}

describe('SkillLibraryComponent', () => {
  afterEach(() => {
    const http = TestBed.inject(HttpTestingController);
    // The outcome figures below the detail (AGT-5263) have their own spec.
    http.match(request => request.url.endsWith('/outcomes'));
    http.verify();
  });

  it('updates the selected version from detail and tolerates missing or unfamiliar states', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([
      skill('studio/angular'), skill('studio/dotnet', { status: null }),
      { ...skill('studio/design'), status: 'awaiting-review' },
    ]);
    fixture.detectChanges();
    const angular = row(element, 'studio/angular');
    expect(angular.textContent).toContain('Candidate');
    expect(row(element, 'studio/dotnet').querySelector('app-status-indicator')).toBeNull();
    expect(row(element, 'studio/design').textContent).toContain('Unknown');

    http.expectOne(list + '/studio/angular').flush({
      skill: skill('studio/angular', { status: 'paused' }), usage: [], pins: [], findings: [],
    } satisfies SkillLibraryDetail);
    fixture.detectChanges();
    expect(row(element, 'studio/angular')).toBe(angular);
    expect(angular.textContent).toContain('Paused');
    expect(element.querySelector('[data-testid="skill-detail"]')?.textContent).toContain('Paused');
  });

  it('selects the first skill, loads its detail and lists the cards that used it newest first', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/angular'), skill('studio/dotnet')]);
    fixture.detectChanges();

    expect(row(element, 'studio/angular').getAttribute('class')).toContain('selected');
    expect(element.querySelector('[data-testid="skill-detail"] app-loading-surface')).not.toBeNull();
    const detail: SkillLibraryDetail = {
      skill: skill('studio/angular'),
      usage: [
        { projectId: 'p', projectName: 'Demo', cardKey: 'DEMO-2', title: 'Newer', state: 'Review',
          lastUsedUtc: '2026-12-18T10:00:00Z', runs: 2, versions: ['1.0.0'] },
        { projectId: 'p', projectName: 'Demo', cardKey: 'DEMO-1', title: null, state: null,
          lastUsedUtc: '2026-12-10T10:00:00Z', runs: 1, versions: [] },
      ],
      pins: [], findings: [],
    };
    http.expectOne(list + '/studio/angular').flush(detail);
    fixture.detectChanges();

    expect(row(element, 'studio/angular').textContent).toContain('Candidate');
    expect(element.querySelector('[data-testid="skill-detail"]')?.textContent).toContain('Candidate');
    const cards = [...element.querySelectorAll('[data-testid="skill-usage"] li')].map(item => item.textContent ?? '');
    expect(cards).toHaveLength(2);
    expect(cards[0]).toContain('DEMO-2');
    expect(cards[0]).toContain('2 runs · v1.0.0');
    expect(cards[1]).toContain('Card no longer on the board');
    // AGT-5262: an existing card links back to its task route; a removed card has nothing to open.
    expect(element.querySelector('[data-testid="skill-usage-card-DEMO-2"]')?.getAttribute('href')).toBe('#/tasks/DEMO-2');
    expect(element.querySelector('[data-testid="skill-usage-card-DEMO-1"]')).toBeNull();
    expect(element.querySelector('[data-testid="skill-detail"] app-loading-surface')).toBeNull();
  });

  it('opens on the skill a card links to, and on a later link without reloading the list', () => {
    ensureBrowserStorage();
    const restore = captureStorageKeys(localStorage, ['atp.studio.tabs.v1']);
    try {
      TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
      const tabs = TestBed.inject(StudioTabStateService);
      tabs.open({ kind: 'team', teamMemberId: 'skills', skillId: 'studio/dotnet' });
      const fixture = TestBed.createComponent(SkillLibraryComponent);
      fixture.componentRef.setInput('workspaceId', 'ws-1');
      fixture.componentRef.setInput('workspaceName', 'Workspace one');
      fixture.detectChanges();
      const http = TestBed.inject(HttpTestingController);
      const element = fixture.nativeElement as HTMLElement;
      http.expectOne(list).flush([skill('studio/angular'), skill('studio/design'), skill('studio/dotnet')]);
      fixture.detectChanges();

      expect(row(element, 'studio/dotnet').getAttribute('class')).toContain('selected');
      http.expectOne(list + '/studio/dotnet').flush({ skill: skill('studio/dotnet'), usage: [], pins: [], findings: [] });

      // A later skill link replaces the open library tab; the list is not read again.
      tabs.open({ kind: 'team', teamMemberId: 'skills', skillId: 'studio/design' });
      fixture.detectChanges();
      expect(row(element, 'studio/design').getAttribute('class')).toContain('selected');
      http.expectOne(list + '/studio/design').flush({ skill: skill('studio/design'), usage: [], pins: [], findings: [] });
    } finally {
      restore();
    }
  });

  it('shows the project pins of the skill read only (AGT-5258)', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/dotnet')]);
    fixture.detectChanges();
    const digest = 'ab12cd34ef56'.padEnd(64, '0');
    http.expectOne(list + '/studio/dotnet').flush({
      skill: skill('studio/dotnet'), usage: [],
      findings: [],
      pins: [{ projectId: 'alpha', projectName: 'Alpha', version: '1.0.0', digest, setBy: 'human:Owner',
        setAtUtc: '2026-12-20T09:30:00Z' }],
    } satisfies SkillLibraryDetail);
    fixture.detectChanges();

    const pin = element.querySelector('[data-testid="skill-pin-alpha"]')!;
    expect(pin.textContent).toContain('Alpha');
    expect(pin.textContent).toContain('v1.0.0 · ab12cd34ef56');
    expect(pin.textContent).toContain('Set by human:Owner');
    expect(studioHint(pin.querySelector('code'))).toBe(digest);
    expect(pin.querySelector('button, input, a')).toBeNull();
    expect(element.querySelector('[data-testid="skill-unpinned"]')).toBeNull();
  });

  it('lists findings per version and creates a previewed revision card through the task API', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/dotnet')]);
    fixture.detectChanges();
    http.expectOne(list + '/studio/dotnet').flush({
      skill: skill('studio/dotnet'), usage: [], pins: [],
      findings: [{ version: '1.0.0', digests: ['sha256:b'], findings: [{
        projectId: 'p', projectName: 'Demo', cardKey: 'DEMO-7', aspect: 'code-quality', section: 'Durable writes',
        subject: 'backend/X.cs', contract: 'Writes are atomic', violation: 'The skill advises direct writes',
        evidence: 'backend/X.cs:12', atUtc: '2026-12-20T10:00:00Z',
      }] }],
    } satisfies SkillLibraryDetail);
    fixture.detectChanges();

    const group = element.querySelector<HTMLElement>('[data-testid="skill-findings-1.0.0"]')!;
    expect(group.textContent).toContain('v1.0.0 · 1 finding');
    expect(group.textContent).toContain('Durable writes');
    expect(group.textContent).toContain('DEMO-7');

    document.body.appendChild(element);
    try {
      element.querySelector<HTMLButtonElement>('[data-testid="skill-propose-revision-1.0.0"]')!.click();
      const proposal: SkillRevisionProposal = {
        skillId: 'studio/dotnet', version: '1.0.0', ownerRoleId: 'quality-lead', title: 'Revise skill studio/dotnet 1.0.0 for 1 review finding',
        summary: 'Review findings name version 1.0.0.', promptMarkdown: '## Goal\n\nTriage the review findings.', findings: 1,
        projects: [{ id: 'PROJ-001', name: 'Demo', findings: 1 }, { id: 'PROJ-002', name: 'Other', findings: 0 }],
      };
      http.expectOne(list + '/studio/dotnet/revision-proposal?version=1.0.0').flush(proposal);
      fixture.detectChanges();

      const preview = element.querySelector<HTMLElement>('[data-testid="skill-revision-preview"]')!;
      expect(preview.textContent).toContain('quality-lead');
      expect(document.activeElement?.id).toBe('skill-proposal-heading');
      expect(preview.textContent).toContain(proposal.title);
      http.expectNone('/api/tasks');

      preview.querySelector<HTMLButtonElement>('[data-testid="skill-revision-confirm"]')!.click();
      fixture.detectChanges();
      expect(preview.querySelector('[data-testid="skill-revision-confirm"]')?.textContent).toContain('Creating…');
      const create = http.expectOne('/api/tasks');
      expect(create.request.method).toBe('POST');
      expect(create.request.body).toMatchObject({
        title: proposal.title, promptMarkdown: proposal.promptMarkdown, watchPath: 'PROJ-001', targetState: '0-backlog',
      });
      create.flush({ id: 'job-9' });
      fixture.detectChanges();

      expect(element.querySelector('[data-testid="skill-revision-preview"]')).toBeNull();
      expect(element.querySelector('[data-testid="skill-revision-created"]')?.textContent).toContain('Revision card created in Backlog.');
    } finally {
      element.remove();
    }
  });

  it('drops a pending revision preview when another skill is selected', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/dotnet'), skill('studio/design')]);
    fixture.detectChanges();
    http.expectOne(list + '/studio/dotnet').flush({
      skill: skill('studio/dotnet'), usage: [], pins: [],
      findings: [{ version: '1.0.0', digests: ['sha256:b'], findings: [{
        projectId: 'p', projectName: 'Demo', cardKey: 'DEMO-7', aspect: 'code-quality', section: null,
        subject: 'backend/X.cs', contract: 'c', violation: 'v', evidence: 'e', atUtc: '2026-12-20T10:00:00Z',
      }] }],
    } satisfies SkillLibraryDetail);
    fixture.detectChanges();

    element.querySelector<HTMLButtonElement>('[data-testid="skill-propose-revision-1.0.0"]')!.click();
    const preview = http.expectOne(list + '/studio/dotnet/revision-proposal?version=1.0.0');
    row(element, 'studio/design').querySelector('button')!.click();
    fixture.detectChanges();

    expect(preview.cancelled).toBe(true);
    http.expectOne(list + '/studio/design').flush({
      skill: skill('studio/design'), usage: [], pins: [],
      findings: [{ version: '2.0.0', digests: ['sha256:c'], findings: [{
        projectId: 'p', projectName: 'Demo', cardKey: 'DEMO-8', aspect: 'code-quality', section: null,
        subject: 'frontend/x.ts', contract: 'c', violation: 'v', evidence: 'e', atUtc: '2026-12-20T11:00:00Z',
      }] }],
    } satisfies SkillLibraryDetail);
    fixture.detectChanges();

    expect(element.querySelector('[data-testid="skill-revision-preview"]')).toBeNull();
    expect(element.querySelector<HTMLButtonElement>('[data-testid="skill-propose-revision-2.0.0"]')!.disabled).toBe(false);
  });

  it('says when no review finding names the skill', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/dotnet')]);
    fixture.detectChanges();
    http.expectOne(list + '/studio/dotnet').flush({ skill: skill('studio/dotnet'), usage: [], pins: [], findings: [] });
    fixture.detectChanges();

    expect(element.querySelector('[data-testid="skill-no-findings"]')?.textContent).toContain('No review finding names this skill yet.');
    expect(element.querySelector('[data-testid^="skill-propose-revision"]')).toBeNull();
  });

  it('says a skill without recorded runs is not used yet', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/dotnet')]);
    fixture.detectChanges();
    http.expectOne(list + '/studio/dotnet').flush({ skill: skill('studio/dotnet'), usage: [], pins: [], findings: [] });
    fixture.detectChanges();

    expect(element.querySelector('[data-testid="skill-unused"]')?.textContent).toContain('Not used yet');
    expect(element.querySelector('[data-testid="skill-unpinned"]')?.textContent).toContain('No project pins this skill');
  });

  it.each([broken, { ...broken, package: 'studio-duplicate', error: 'duplicate-skill-id' }])(
    'shows a package error for $package and requests no detail for it', invalid => {
      const { fixture, http, element } = setup();
      http.expectOne(list).flush([skill('studio/angular'), invalid]);
      fixture.detectChanges();
      expect(element.querySelector('h2')?.textContent).toContain('2 skill packages · 1 with errors');
      expect(row(element, invalid.package).textContent).toContain(invalid.error);

      row(element, invalid.package).querySelector('button')!.click();
      fixture.detectChanges();

      // Selecting the error row cancels the pending detail request and never leaves the panel loading.
      expect(http.expectOne(list + '/studio/angular').cancelled).toBe(true);
      // An invalid package has no outcome figures either (AGT-5263).
      expect(http.expectOne(list + '/studio/angular/outcomes').cancelled).toBe(true);
      http.expectNone(request => request.url.startsWith(list + '/'));
      const panel = element.querySelector('[data-testid="skill-detail"]')!;
      expect(panel.textContent).toContain('Package error');
      expect(panel.textContent).toContain(invalid.error);
      expect(panel.textContent).toContain('cannot be selected by a run until its error is resolved');
      expect(panel.querySelector('app-loading-surface')).toBeNull();
    });

  it('reports a failed list read and reloads it', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush({ message: 'down' }, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    const alert = element.querySelector<HTMLElement>('[role="alert"]')!;
    expect(alert).not.toBeNull();

    alert.querySelector('button')!.click();
    fixture.detectChanges();
    http.expectOne(list).flush([]);
    fixture.detectChanges();

    expect(element.querySelector('[role="alert"]')).toBeNull();
    expect(element.textContent).toContain('This installation delivers no skill packages.');
  });

  it('moves the selection and focus with the arrow keys', () => {
    const { fixture, http, element } = setup();
    http.expectOne(list).flush([skill('studio/angular'), skill('studio/design'), skill('studio/dotnet')]);
    fixture.detectChanges();
    http.expectOne(list + '/studio/angular').flush({ skill: skill('studio/angular'), usage: [], pins: [], findings: [] });
    document.body.appendChild(element);
    try {
      const first = row(element, 'studio/angular').querySelector('button')!;
      first.focus();
      first.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }));
      fixture.detectChanges();

      expect(row(element, 'studio/design').getAttribute('class')).toContain('selected');
      expect(document.activeElement).toBe(row(element, 'studio/design').querySelector('button'));
      http.expectOne(list + '/studio/design').flush({ skill: skill('studio/design'), usage: [], pins: [], findings: [] });
    } finally {
      element.remove();
    }
  });
});
