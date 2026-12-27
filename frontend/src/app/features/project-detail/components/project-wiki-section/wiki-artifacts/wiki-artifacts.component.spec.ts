import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ChatArtifactList, ChatArtifactVersionList } from '../../../../../services/chat-artifacts.service';
import { ChatComposerHandoffService } from '../../../../../services/chat-composer-handoff.service';
import { TaskService } from '../../../../../services/task.service';
import { WORK_APP_REFERENCE_MESSAGE } from '../../../../../services/work-app-reference';
import { WikiArtifactsComponent } from './wiki-artifacts.component';
import { normalizeDocsFolder } from './wiki-artifacts.model';

const FOLDER = 'workspaces/main/projects/demo/artifacts';
const LIST: ChatArtifactList = {
  project: 'Demo', folder: FOLDER,
  items: [
    { name: 'release-board', kind: 'app', latestVersion: 2, versionCount: 2, updatedAt: '2026-12-21T09:30:00Z', ownerMember: 'product-manager' },
    { name: 'pomodoro', kind: 'prototype', latestVersion: 3, versionCount: 3, updatedAt: '2026-12-20T14:00:00Z', ownerMember: null },
    { name: 'token-report', kind: 'report', latestVersion: 1, versionCount: 1, updatedAt: '2026-12-19T08:00:00Z', ownerMember: 'chief-of-staff' },
  ],
};
const VERSIONS: ChatArtifactVersionList = {
  project: 'Demo', name: 'release-board',
  items: [2, 1].map(version => ({
    name: 'release-board', version, kind: 'app' as const, ownerMember: 'product-manager', turnId: `turn-${version}`,
    createdAt: `2026-12-2${version}T09:30:00Z`, bytes: 1200, sha256: `sha-${version}`, path: `${FOLDER}/release-board/v${version}`,
  })),
};
const WORK_APP = '<html><body><script type="application/json" id="app-state">{"id":"release"}</script><h1>Release</h1></body></html>';

/** Runs change detection around a macrotask; `whenStable` would wait for the open requests. */
async function settle(fixture: ComponentFixture<WikiArtifactsComponent>): Promise<void> {
  fixture.detectChanges();
  await new Promise(resolve => setTimeout(resolve, 0));
  fixture.detectChanges();
}

async function setup(): Promise<{ fixture: ComponentFixture<WikiArtifactsComponent>; http: HttpTestingController; root: HTMLElement }> {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [WikiArtifactsComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }).compileComponents();
  const fixture = TestBed.createComponent(WikiArtifactsComponent);
  const http = TestBed.inject(HttpTestingController);
  fixture.componentRef.setInput('projectName', 'Demo');
  await settle(fixture);
  http.expectOne('/api/projects/Demo/artifacts').flush(LIST);
  await settle(fixture);
  return { fixture, http, root: fixture.nativeElement as HTMLElement };
}

function names(root: HTMLElement): string[] {
  return [...root.querySelectorAll('[data-testid^="wiki-artifact-row-"]')]
    .map(row => row.getAttribute('data-testid')!.replace('wiki-artifact-row-', ''));
}

async function openReleaseBoard(fixture: ComponentFixture<WikiArtifactsComponent>, http: HttpTestingController, root: HTMLElement) {
  root.querySelector<HTMLButtonElement>('[data-testid="wiki-artifact-row-release-board"]')!.click();
  await settle(fixture);
  http.expectOne('/api/projects/Demo/artifacts/release-board/versions').flush(VERSIONS);
  await settle(fixture);
  const html = http.expectOne('/api/projects/Demo/artifacts/release-board/versions/2');
  expect(html.request.responseType).toBe('text');
  html.flush(WORK_APP);
  await settle(fixture);
}

describe('WikiArtifactsComponent (AGT-5178)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists each artifact with kind, owner, latest version and date', async () => {
    const { root } = await setup();

    expect(names(root)).toEqual(['release-board', 'pomodoro', 'token-report']);
    const row = root.querySelector('[data-testid="wiki-artifact-row-pomodoro"]')!;
    expect(row.querySelector('[data-testid="wiki-artifact-kind"]')!.textContent).toBe('Prototype');
    expect(row.querySelector('[data-testid="wiki-artifact-owner"]')!.textContent).toBe('Orchestrator');
    expect(row.querySelector('[data-testid="wiki-artifact-version"]')!.textContent).toBe('v3');
    expect(row.querySelector('time')!.getAttribute('datetime')).toBe('2026-12-20T14:00:00Z');
    expect(root.querySelector('[data-testid="wiki-artifacts-count"]')!.textContent).toBe('3 of 3');
  });

  it('narrows the list by kind, owner and name', async () => {
    const { fixture, root } = await setup();
    const component = fixture.componentInstance;

    component.kind.set('report');
    await settle(fixture);
    expect(names(root)).toEqual(['token-report']);

    component.kind.set('all');
    const owner = root.querySelector<HTMLSelectElement>('[data-testid="wiki-artifacts-owner"]')!;
    expect([...owner.options].map(option => option.textContent)).toEqual(['All owners', 'Orchestrator', 'chief-of-staff', 'product-manager']);
    owner.value = '@orchestrator';
    owner.dispatchEvent(new Event('change'));
    await settle(fixture);
    expect(names(root)).toEqual(['pomodoro']);

    owner.value = '';
    owner.dispatchEvent(new Event('change'));
    const search = root.querySelector<HTMLInputElement>('[data-testid="wiki-artifacts-search"]')!;
    search.value = 'BOARD';
    search.dispatchEvent(new Event('input'));
    await settle(fixture);
    expect(names(root)).toEqual(['release-board']);

    search.value = 'nothing';
    search.dispatchEvent(new Event('input'));
    await settle(fixture);
    expect(root.querySelector('[data-testid="wiki-artifacts-no-match"]')).not.toBeNull();
  });

  it('opens the latest version in the sandboxed frame and hands a work-app reference to the composer', async () => {
    const { fixture, http, root } = await setup();
    await openReleaseBoard(fixture, http, root);

    const frame = root.querySelector<HTMLIFrameElement>('[data-testid="wiki-artifact-frame"]')!;
    expect(frame.getAttribute('sandbox')).toBe('allow-scripts');
    expect(frame.getAttribute('srcdoc')).toContain(`data-work-app-path="${FOLDER}/release-board/v2/index.html"`);
    expect(frame.getAttribute('srcdoc')).toContain('Content-Security-Policy');

    const handoff = TestBed.inject(ChatComposerHandoffService);
    const deliver = vi.spyOn(handoff, 'deliver').mockImplementation(() => undefined);
    const text = `Reference to "Release" (${FOLDER}/release-board/v2/index.html):\n- [D1] Ship? -> Yes`;
    fixture.componentInstance.onFrameMessage({ source: window, data: { type: WORK_APP_REFERENCE_MESSAGE, text } } as unknown as MessageEvent);
    expect(deliver).not.toHaveBeenCalled();
    fixture.componentInstance.onFrameMessage({ source: frame.contentWindow, data: { type: WORK_APP_REFERENCE_MESSAGE, text } } as unknown as MessageEvent);
    expect(deliver).toHaveBeenCalledExactlyOnceWith(text);

    const version = root.querySelector<HTMLSelectElement>('[data-testid="wiki-artifact-version-select"]')!;
    version.value = '1';
    version.dispatchEvent(new Event('change'));
    await settle(fixture);
    http.expectOne('/api/projects/Demo/artifacts/release-board/versions/1').flush(WORK_APP);
    await settle(fixture);
    expect(root.querySelector('[data-testid="wiki-artifact-frame"]')!.getAttribute('srcdoc'))
      .toContain(`data-work-app-path="${FOLDER}/release-board/v1/index.html"`);
  });

  it('creates the Backlog card only when the person confirms the proposal', async () => {
    const { fixture, http, root } = await setup();
    const refresh = vi.spyOn(TestBed.inject(TaskService), 'refresh').mockImplementation(() => undefined);
    await openReleaseBoard(fixture, http, root);

    root.querySelector<HTMLButtonElement>('[data-testid="wiki-artifact-take-into-docs"]')!.click();
    await settle(fixture);
    expect(root.querySelector('[data-testid="wiki-artifact-proposal-path"]')!.textContent)
      .toBe(`${FOLDER}/release-board/v2/index.html`);
    expect(root.querySelector('[data-testid="wiki-artifact-proposal-version"]')!.textContent).toBe('v2');
    const folder = root.querySelector<HTMLInputElement>('[data-testid="wiki-artifact-proposal-folder"]')!;
    expect(folder.value).toBe('docs/work-apps/');
    http.expectNone('/api/runner/project:Demo/orchestrator-chat/actions');

    folder.value = 'docs/guides/work-apps';
    folder.dispatchEvent(new Event('input'));
    await settle(fixture);
    root.querySelector<HTMLButtonElement>('[data-testid="wiki-artifact-proposal-create"]')!.click();
    const request = http.expectOne('/api/runner/project:Demo/orchestrator-chat/actions');
    expect(request.request.method).toBe('POST');
    expect(request.request.body.kind).toBe('card.create');
    expect(request.request.body.args.title).toBe('Take release-board v2 into docs');
    expect(request.request.body.args.lane).toBe('0-backlog');
    expect(request.request.body.args.prompt).toContain(`Artifact path: ${FOLDER}/release-board/v2/index.html`);
    expect(request.request.body.args.prompt).toContain('Version: v2');
    expect(request.request.body.args.prompt).toContain('Target folder: docs/guides/work-apps/');
    request.flush({ contextKey: 'project:Demo', proposal: { status: 'executed', resultKey: 'DEMO-42', resultId: 'job-42' } });
    await settle(fixture);

    expect(root.querySelector('[data-testid="wiki-artifact-proposal-result"]')!.textContent).toContain('Card DEMO-42 created in Backlog');
    expect(root.querySelector('[data-testid="wiki-artifact-proposal-create"]')).toBeNull();
    expect(refresh).toHaveBeenCalledWith(true);
  });

  it('shows the refusal of the card route and keeps the proposal open', async () => {
    const { fixture, http, root } = await setup();
    await openReleaseBoard(fixture, http, root);
    root.querySelector<HTMLButtonElement>('[data-testid="wiki-artifact-take-into-docs"]')!.click();
    await settle(fixture);

    root.querySelector<HTMLButtonElement>('[data-testid="wiki-artifact-proposal-create"]')!.click();
    http.expectOne('/api/runner/project:Demo/orchestrator-chat/actions').flush(
      { contextKey: 'project:Demo', code: 'project-scope-denied', error: 'This account is not a member of the requested project.' },
      { status: 403, statusText: 'Forbidden' });
    await settle(fixture);

    expect(root.querySelector('[data-testid="wiki-artifact-proposal-error"]')!.textContent)
      .toContain('This account is not a member of the requested project.');
    expect(root.querySelector('[data-testid="wiki-artifact-proposal-create"]')).not.toBeNull();
  });

  it.each([
    ['the error code of a JSON body', '{"error":"artifact-not-found"}', 'artifact-not-found'],
    ['the message of a JSON body before its code', '{"error":"artifact-not-found","message":"No such version."}', 'No such version.'],
    ['a short plain text', 'Gateway timed out', 'Gateway timed out'],
    ['the fallback for a long plain text', 'x'.repeat(200), 'This version could not be loaded.'],
    ['the fallback for JSON without a message', '{"status":404}', 'This version could not be loaded.'],
    ['the fallback for an HTML page', '<html><body>502</body></html>', 'This version could not be loaded.'],
  ])('shows %s when a version cannot be read (AGT-5441)', async (_case, body, expected) => {
    const { fixture, http, root } = await setup();
    root.querySelector<HTMLButtonElement>('[data-testid="wiki-artifact-row-release-board"]')!.click();
    await settle(fixture);
    http.expectOne('/api/projects/Demo/artifacts/release-board/versions').flush(VERSIONS);
    await settle(fixture);
    http.expectOne('/api/projects/Demo/artifacts/release-board/versions/2').flush(body, { status: 404, statusText: 'Not Found' });
    await settle(fixture);

    expect(root.querySelector('[data-testid="wiki-artifact-viewer-error"]')!.textContent!.trim()).toBe(expected);
  });

});

describe('normalizeDocsFolder (AGT-5178)', () => {
  it('keeps the target folder inside docs/', () => {
    expect(normalizeDocsFolder(' docs/reports ')).toBe('docs/reports/');
    expect(normalizeDocsFolder('/docs/')).toBe('docs/');
    expect(normalizeDocsFolder('src/app')).toBeNull();
    expect(normalizeDocsFolder('docs/../src')).toBeNull();
    expect(normalizeDocsFolder('documents/')).toBeNull();
  });
});
