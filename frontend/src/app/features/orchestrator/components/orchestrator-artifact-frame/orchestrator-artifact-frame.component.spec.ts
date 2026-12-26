import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import type { ArtifactElementRef } from 'coding-agent-chat/core';
import { afterEach, describe, expect, it } from 'vitest';
import { ISOLATED_HTML_ELEMENT_REF_MESSAGE } from '../../../../services/sandboxed-html.util';
import { OrchestratorArtifactFrameComponent } from './orchestrator-artifact-frame.component';

async function settle(fixture: ComponentFixture<OrchestratorArtifactFrameComponent>): Promise<void> {
  fixture.detectChanges();
  await new Promise(resolve => setTimeout(resolve, 0));
  fixture.detectChanges();
}

async function setup(versionId = 'v2') {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [OrchestratorArtifactFrameComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }).compileComponents();
  const fixture = TestBed.createComponent(OrchestratorArtifactFrameComponent);
  fixture.componentRef.setInput('project', 'Demo');
  fixture.componentRef.setInput('name', 'pomodoro');
  fixture.componentRef.setInput('version', { id: versionId, label: versionId, createdAt: '2026-12-22T09:00:00Z' });
  document.body.append(fixture.nativeElement);
  await settle(fixture);
  return { fixture, http: TestBed.inject(HttpTestingController), root: fixture.nativeElement as HTMLElement };
}

describe('OrchestratorArtifactFrameComponent (AGT-5168)', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    document.body.querySelectorAll('app-orchestrator-artifact-frame').forEach(element => element.remove());
  });

  it('renders the stored version in a frame without same-origin that reports Alt+clicks', async () => {
    const { fixture, http, root } = await setup();
    const request = http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/2');
    expect(request.request.responseType).toBe('text');
    request.flush('<html><body><button data-ref="start">Start</button></body></html>');
    await settle(fixture);

    const frame = root.querySelector<HTMLIFrameElement>('[data-testid="orch-artifact-frame"]')!;
    expect(frame.getAttribute('sandbox')).toBe('allow-scripts');
    expect(frame.getAttribute('data-version')).toBe('v2');
    const srcdoc = frame.getAttribute('srcdoc') ?? '';
    expect(srcdoc).toContain(ISOLATED_HTML_ELEMENT_REF_MESSAGE);
    expect(srcdoc).toContain("connect-src 'none'");
  });

  it('emits a reference bound to its artifact version only for messages from its own frame', async () => {
    const { fixture, http, root } = await setup();
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/2').flush('<html><body>Start</body></html>');
    await settle(fixture);
    const emitted: ArtifactElementRef[] = [];
    fixture.componentInstance.reference.subscribe(ref => emitted.push(ref));
    const frame = root.querySelector<HTMLIFrameElement>('[data-testid="orch-artifact-frame"]')!;
    const data = {
      type: ISOLATED_HTML_ELEMENT_REF_MESSAGE, label: 'Start', dataRef: 'start', selector: 'button',
      artifactId: 'other', versionId: 'v9',
    };

    fixture.componentInstance.onFrameMessage({ source: window, data } as unknown as MessageEvent);
    fixture.componentInstance.onFrameMessage({ source: frame.contentWindow, data: { type: 'other', label: 'Start' } } as unknown as MessageEvent);
    expect(emitted).toEqual([]);
    fixture.componentInstance.onFrameMessage({ source: frame.contentWindow, data } as unknown as MessageEvent);
    expect(emitted).toEqual([{
      label: 'Start [start] in pomodoro/v2', dataRef: 'start', selector: 'button', artifactId: 'pomodoro', versionId: 'v2',
    }]);
  });

  it('says when a version is not ready yet', async () => {
    const { fixture, http, root } = await setup();
    http.expectOne('/api/projects/Demo/artifacts/pomodoro/versions/2')
      .flush({ error: 'artifact-not-ready' }, { status: 503, statusText: 'Service Unavailable' });
    await settle(fixture);
    expect(root.querySelector('[data-testid="orch-artifact-frame"]')).toBeNull();
    expect(root.textContent).toContain('This version is not ready yet.');
  });

  it('reads nothing for a version id that is not v<N>', async () => {
    const { root } = await setup('latest');
    expect(root.textContent).toContain('This version is unknown.');
  });
});
