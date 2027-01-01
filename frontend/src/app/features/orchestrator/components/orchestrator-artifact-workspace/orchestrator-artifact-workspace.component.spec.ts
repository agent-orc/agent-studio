import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ChatArtifactList, ChatArtifactVersionList } from '../../../../services/chat-artifacts.service';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import type { OrchestratorChatTurnStreamEvent } from '../../models/orchestrator.model';
import { OrchestratorChatTurnStreamStore, type LiveChatTurn } from '../../state/orchestrator-chat-turn-stream.store';
import { OrchestratorArtifactFrameComponent } from '../orchestrator-artifact-frame/orchestrator-artifact-frame.component';
import { OrchestratorArtifactWorkspaceComponent } from './orchestrator-artifact-workspace.component';

const LIST: ChatArtifactList = {
  project: 'Demo', folder: 'artifacts',
  items: [{ name: 'pomodoro', kind: 'prototype', latestVersion: 2, versionCount: 2, updatedAt: '2026-12-22T09:00:00Z', ownerMember: null }],
};
const EMPTY: ChatArtifactList = { project: 'Demo', folder: 'artifacts', items: [] };

function versions(numbers: number[]): ChatArtifactVersionList {
  return {
    project: 'Demo', name: 'pomodoro',
    items: numbers.map(version => ({
      name: 'pomodoro', version, kind: 'prototype' as const, ownerMember: null, turnId: `turn-${version}`,
      createdAt: `2026-12-2${version}T09:00:00Z`, bytes: 100, sha256: `sha-${version}`, path: `artifacts/pomodoro/v${version}`,
    })),
  };
}

@Component({
  imports: [OrchestratorArtifactWorkspaceComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-artifact-workspace.component.spec.html',
})
class HostComponent {
  readonly project = signal('Demo');
  readonly target = { insertDraftLine: vi.fn() };
}

async function settle(fixture: ComponentFixture<HostComponent>): Promise<void> {
  fixture.detectChanges();
  await new Promise(resolve => setTimeout(resolve, 0));
  fixture.detectChanges();
}

async function setup() {
  let hubHandler: ((event: OrchestratorChatTurnStreamEvent) => void) | null = null;
  const detach = vi.fn();
  const turns = signal<ReadonlyMap<string, readonly LiveChatTurn[]>>(new Map());
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [HostComponent],
    providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: JobsHubClient, useValue: { onOrchestratorChatTurnEvent: (handler: typeof hubHandler) => { hubHandler = handler; return detach; } } },
      { provide: OrchestratorChatTurnStreamStore, useValue: { turns } },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(HostComponent);
  const http = TestBed.inject(HttpTestingController);
  await settle(fixture);
  return { fixture, http, turns, detach, hub: (event: Partial<OrchestratorChatTurnStreamEvent>) => hubHandler!(event as OrchestratorChatTurnStreamEvent),
    root: fixture.nativeElement as HTMLElement };
}

async function answer(fixture: ComponentFixture<HostComponent>, http: HttpTestingController, list: ChatArtifactList, numbers: number[]) {
  http.expectOne('/api/projects/Demo/artifacts').flush(list);
  await settle(fixture);
  if (list.items.length) http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions').flush(versions(numbers));
  await settle(fixture);
}

function chips(root: HTMLElement): string[] {
  return [...root.querySelectorAll('[data-testid="artifact-version"]')].map(chip => chip.textContent!.trim());
}

describe('OrchestratorArtifactWorkspaceComponent (AGT-5168)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('keeps the conversation as it is while the project has no artifacts', async () => {
    const { fixture, http, root } = await setup();
    await answer(fixture, http, EMPTY, []);
    expect(root.querySelector('[data-testid="orch-artifact-workspace"]')).toBeNull();
    expect(root.querySelector('app-orchestrator-artifact-workspace > [data-testid="draft"]')).not.toBeNull();
  });

  it('moves the same conversation beside the panel once an artifact version is announced', async () => {
    const { fixture, http, root, hub } = await setup();
    await answer(fixture, http, EMPTY, []);
    const draft = root.querySelector<HTMLTextAreaElement>('[data-testid="draft"]')!;
    draft.value = 'unsent text';

    hub({ type: 'step.completed', contextKey: 'project:Demo' });
    http.expectNone('/api/projects/Demo/artifacts');
    hub({ type: 'artifact.version', contextKey: 'project:Demo', label: 'wrote pomodoro/v1' });
    await answer(fixture, http, LIST, [1]);

    const workspace = root.querySelector('[data-testid="orch-artifact-workspace"]')!;
    expect(workspace).not.toBeNull();
    expect(workspace.querySelector('[data-testid="draft"]')).toBe(draft);
    expect(draft.value).toBe('unsent text');
    expect(root.querySelector('[data-testid="orch-artifact-panel"]')!.textContent).toContain('pomodoro');
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/1').flush('<html><body>v1</body></html>');
  });

  it('refreshes when a turn of this browser replays an artifact version and shows the newest one', async () => {
    const { fixture, http, root, turns } = await setup();
    await answer(fixture, http, LIST, [1]);
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/1').flush('<html><body>v1</body></html>');
    expect(chips(root)).toEqual(['v1']);

    turns.set(new Map([['project:Demo', [{
      turnId: 't1', steps: [{ stepId: 'artifact:pomodoro/v2', kind: 'artifact', label: 'wrote pomodoro/v2' }],
    } as unknown as LiveChatTurn]]]));
    await settle(fixture);
    await answer(fixture, http, { ...LIST, items: [{ ...LIST.items[0], latestVersion: 2 }] }, [2, 1]);
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/2').flush('<html><body>v2</body></html>');
    await settle(fixture);

    expect(chips(root)).toEqual(['v1', 'v2']);
    expect(root.querySelector('[data-testid="orch-artifact-frame"]')!.getAttribute('data-version')).toBe('v2');
  });

  it('turns a frame reference into a comment line in the composer', async () => {
    const { fixture, http } = await setup();
    await answer(fixture, http, LIST, [1]);
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/1').flush('<html><body>v1</body></html>');
    await settle(fixture);

    const frame = fixture.debugElement.query(By.directive(OrchestratorArtifactFrameComponent))
      .componentInstance as OrchestratorArtifactFrameComponent;
    frame.reference.emit({ label: 'Start [start] in pomodoro/v1', dataRef: 'start', artifactId: 'pomodoro', versionId: 'v1' });
    expect(fixture.componentInstance.target.insertDraftLine)
      .toHaveBeenCalledExactlyOnceWith('Comment on Start [start] in pomodoro/v1: ');
  });

  it('keeps the shown artifacts when a refresh fails and stops listening when destroyed', async () => {
    const { fixture, http, root, hub, detach } = await setup();
    await answer(fixture, http, LIST, [1]);
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/1').flush('<html><body>v1</body></html>');

    hub({ type: 'artifact.version', contextKey: 'project:Demo' });
    http.expectOne('/api/projects/Demo/artifacts').flush({ error: 'studio-data-unavailable' }, { status: 503, statusText: 'Unavailable' });
    await settle(fixture);
    expect(chips(root)).toEqual(['v1']);

    fixture.destroy();
    expect(detach).toHaveBeenCalledOnce();
  });
});
