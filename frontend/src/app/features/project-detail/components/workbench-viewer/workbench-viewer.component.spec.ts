import { DecisionRecordsService } from '../../../../services/decision-records.service';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { EMPTY, of } from 'rxjs';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import {
  ISOLATED_HTML_ANCHORS_READY_MESSAGE,
  ISOLATED_HTML_LINK_MESSAGE,
  ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE,
  WORKBENCH_DECISION_CHANGE_MESSAGE,
  WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE,
} from '../../../../services/sandboxed-html.util';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { TaskService } from '../../../../services/task.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { WorkbenchDecisionDraftStore } from '../../../dossier-reader';
import { WorkbenchViewerComponent } from './workbench-viewer.component';
import { DossierAnchorRequestService } from '../../../../services/dossier-anchor-request.service';
import { preserveOwnProperty } from '../../../../../testing/preserve-own-property';

const DOCUMENT: WorkbenchDocument = {
  workbench: {
    id: 'boundary',
    key: 'DEM-W4',
    title: 'Boundary probe',
    summary: 'Proves the isolated wrapper.',
    status: 'active',
    phase: 'testing',
    updatedAtUtc: '2026-07-12T10:00:00Z',
    entryPath: 'docs/workbenches/boundary/index.html',
    valid: true,
    error: null,
    sourceTaskKeys: ['AGT-2123'],
    relatedTaskKeys: [],
    pattern: 'ui',
  },
  html: '<script id="early">document.body.dataset.ran="true"</script><html><head><base href="https://example.invalid/"><meta http-equiv="Content-Security-Policy" content="default-src *"></head><body class="artifact"><meta http-equiv="refresh" content="0;url=https://example.invalid/"><h1>Probe</h1><section data-decision-id="route" data-decision-kind="single"><strong>Choose route</strong><span data-option-id="direct">Direct</span><span data-option-id="queue">Queue</span><span data-comment="Optional note"></span></section></body></html>',
  branch: 'develop',
  revision: null,
  workingTreeModified: true,
  fingerprint: null,
};

/**
 * Answer the independent product-state and graph reads so `verify()`
 * still checks that there are no outstanding requests.
 */
function answerDocumentContext(http: HttpTestingController, fixture: ComponentFixture<WorkbenchViewerComponent>) {
  const request = http.expectOne(candidate => candidate.url === '/api/product-state');
  expect([request.request.params.get('project'), request.request.params.get('documents')])
    .toEqual(['Demo', DOCUMENT.workbench.id]);
  request.flush({
    project: 'Demo', availability: 'complete', detail: null, computedAtUtc: '2026-12-08T09:00:00Z',
    branch: 'develop', tip: 'a'.repeat(40), environments: [], releases: [], cards: [], paths: [],
    documents: [{ subject: DOCUMENT.workbench.id, kind: 'document', state: 'on-develop', release: null,
      changedAfterRelease: false, environments: [], plannedNotDeployed: [] }],
  });
  fixture.detectChanges();
  expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer-product-state"]')?.textContent?.trim())
    .toBe('On develop');
  for (const graph of http.match(candidate => candidate.url === '/api/projects/Demo/focus-graph')) {
    expect(graph.request.params.get('focus')).toBe(`document:${DOCUMENT.workbench.id}`);
    expect(graph.request.params.get('depth')).toBe('1');
    if (!graph.cancelled) graph.flush({ project: 'Demo', nodes: [], edges: [], lineage: [] });
  }
}

describe('WorkbenchViewerComponent', () => {
  preserveOwnProperty(navigator, 'clipboard');
  beforeEach(() => {
    vi.spyOn(DecisionRecordsService.prototype, 'citing').mockReturnValue(of([]));
    sessionStorage.clear();
    localStorage.removeItem('atp.workbench-decision-drafts.v1');
    TestBed.overrideProvider(TaskReferenceNavigationService,
      { useValue: { openReferenceOrNotify: vi.fn() } });
  });

  it('ends loading and shows the API reason when a listed Dossier cannot be read', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'missing');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http
      .expectOne('/api/projects/Demo/workbenches/missing')
      .flush(
        { error: 'Dossier entrypoint is missing.' },
        { status: 404, statusText: 'Not Found' },
      );
    fixture.detectChanges();

    expect(fixture.componentInstance.loading()).toBe(false);
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer-loading"]'))
      .toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer-error"]')?.textContent)
      .toContain('Dossier entrypoint is missing.');

    const hub = TestBed.inject(JobsHubClient);
    hub.connected.set(true);
    fixture.componentInstance.refreshManually();
    http.expectNone('/api/projects/Demo/workbenches/missing');

    hub.connected.set(false);
    fixture.componentInstance.refreshManually();
    http.expectOne('/api/projects/Demo/workbenches/missing').flush(
      { error: 'Still unavailable.' },
      { status: 503, statusText: 'Unavailable' },
    );
    http.verify();
  });

  it('emits the resolved document once, carrying the catalogue key', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'boundary');
    const resolved = vi.fn();
    fixture.componentInstance.documentResolved.subscribe(resolved);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush(DOCUMENT);
    fixture.detectChanges();

    expect(resolved).toHaveBeenCalledTimes(1);
    expect(resolved).toHaveBeenCalledWith(DOCUMENT);
    expect(resolved.mock.calls[0][0].workbench.key).toBe('DEM-W4');

    const pendingReferences = http.match('/api/projects/Demo/workbenches/DEM-W4/references');
    pendingReferences.forEach(request => request.flush({
      projectName: 'Demo',
      workbenchKey: 'DEM-W4',
      workbenchId: 'boundary',
      legacyTaskKeys: [],
      items: [],
    }));
  });

  it('renders an index.md entrypoint with the wiki Markdown renderer instead of the frame (AGT-4761)', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'retry-budget');
    const opened = vi.fn();
    fixture.componentInstance.openWiki.subscribe(opened);
    fixture.detectChanges();
    const markdown: WorkbenchDocument = {
      ...DOCUMENT,
      workbench: {
        ...DOCUMENT.workbench, id: 'retry-budget', key: 'DEM-W9', status: 'draft', kind: 'decision',
        entryPath: 'docs/retry-budget/index.md', entryFormat: 'markdown',
      },
      html: '# Retry budget\n\nSee [the guide](../guide/index.md).\n',
    };
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/workbenches/retry-budget').flush(markdown);
    fixture.detectChanges();
    await fixture.whenStable();
    http.match('/api/projects/Demo/workbenches/DEM-W9/references').forEach(request => request.flush({
      projectName: 'Demo', workbenchKey: 'DEM-W9', workbenchId: 'retry-budget', legacyTaskKeys: [], items: [],
    }));

    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('[data-testid="workbench-viewer-frame"]')).toBeNull();
    const rendered = host.querySelector('[data-testid="workbench-viewer-markdown"]') as HTMLElement;
    expect(rendered.querySelector('h1')?.textContent).toContain('Retry budget');
    const link = rendered.querySelector('a') as HTMLAnchorElement;
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    expect(opened).toHaveBeenCalledWith({ relPath: 'guide/index.md', reuse: 'replace-current' });
  });

  it('scrolls to the anchor a decision link asked for once the frame reports it (AGT-4756)', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn() } },
      ],
    }).compileComponents();
    const anchors = TestBed.inject(DossierAnchorRequestService);
    anchors.ask('Demo', 'boundary', 'd12');
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'boundary');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush(DOCUMENT);
    fixture.detectChanges();
    http.match('/api/projects/Demo/workbenches/DEM-W4/references').forEach(request => request.flush({
      projectName: 'Demo', workbenchKey: 'DEM-W4', workbenchId: 'boundary', legacyTaskKeys: [], items: [],
    }));
    const frame = fixture.nativeElement.querySelector('[data-testid="workbench-viewer-frame"]') as HTMLIFrameElement;
    const post = vi.spyOn(frame.contentWindow!, 'postMessage');
    const report = (ids: string[]) => window.dispatchEvent(new MessageEvent('message', {
      source: frame.contentWindow,
      data: { type: ISOLATED_HTML_ANCHORS_READY_MESSAGE, anchors: ids },
    }));

    report(['scope']);
    await fixture.whenStable();
    expect(post).not.toHaveBeenCalledWith(expect.objectContaining({ type: ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE }), '*');

    report(['scope', 'd12']);
    await fixture.whenStable();
    expect(post).toHaveBeenCalledWith({ type: ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE, id: 'd12' }, '*');
    expect(anchors.wanted('Demo', 'boundary')).toBeNull();
  });

  it('normalises artifact HTML behind a policy-first fixed wrapper', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    });
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: TaskService,
          useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn(), taskEvents: EMPTY },
        },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'boundary');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush({
      ...DOCUMENT,
      workbench: { ...DOCUMENT.workbench, phase: 'decision-ready' },
      revision: 'a'.repeat(40),
      workingTreeModified: false,
      fingerprint: 'b'.repeat(64),
    });
    fixture.detectChanges();
    expect(fixture.componentInstance.lastUpdatedAtUtc()).not.toBeNull();
    await fixture.whenStable();
    fixture.detectChanges();
    http.expectOne('/api/projects/Demo/workbenches/DEM-W4/references').flush({
      projectName: 'Demo',
      workbenchKey: 'DEM-W4',
      workbenchId: 'boundary',
      legacyTaskKeys: [],
      items: [],
    });
    fixture.detectChanges();

    const srcdoc = fixture.componentInstance.srcdoc();
    const parsed = new DOMParser().parseFromString(srcdoc, 'text/html');
    expect(parsed.head.firstElementChild?.tagName).toBe('META');
    expect(parsed.head.firstElementChild?.getAttribute('http-equiv')).toBe(
      'Content-Security-Policy',
    );
    expect(parsed.head.children.item(1)?.tagName).toBe('BASE');
    expect(srcdoc.indexOf('Content-Security-Policy')).toBeLessThan(srcdoc.indexOf('id="early"'));
    expect(parsed.querySelectorAll('meta[http-equiv="Content-Security-Policy"]')).toHaveLength(1);
    expect(parsed.querySelector('meta[http-equiv="refresh"]')).toBeNull();
    expect(parsed.querySelector('base')?.getAttribute('href')).toBe('about:blank');
    expect(parsed.body.classList.contains('artifact')).toBe(true);
    expect(parsed.documentElement.dataset['documentPattern']).toBe('ui');

    const frame = fixture.nativeElement.querySelector(
      '[data-testid="workbench-viewer-frame"]',
    ) as HTMLIFrameElement;
    expect(frame.getAttribute('sandbox')).toBe('allow-scripts');
    expect(frame.getAttribute('title')).toBe('Dossier artifact: Boundary probe');
    expect(frame.srcdoc).toBe(srcdoc);
    expect(srcdoc).toContain(ISOLATED_HTML_LINK_MESSAGE);
    expect(srcdoc).toContain(WORKBENCH_DECISION_CHANGE_MESSAGE);
    expect(srcdoc).toContain(WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE);
    expect(fixture.componentInstance.decisionMarkup().points[0].id).toBe('route');
    expect(document.querySelector('[data-testid="workbench-viewer-working-tree"]')).toBeNull();
    expect(document.querySelector('[data-testid="workbench-decision-panel"]')).not.toBeNull();
    expect(
      fixture.nativeElement.querySelector('[data-testid="workbench-viewer-open-decisions"]')
        ?.textContent,
    ).toContain('1 open');
    fixture.componentInstance.onFrameMessage({
      source: frame.contentWindow,
      data: {
        type: WORKBENCH_DECISION_CHANGE_MESSAGE,
        responses: [
          {
            decisionId: 'route',
            kind: 'single',
            selectedOptionIds: ['direct'],
            comment: 'Ship it.',
          },
        ],
      },
    } as MessageEvent);
    fixture.detectChanges();
    expect(fixture.componentInstance.decisionResponses()).toEqual([
      {
        decisionId: 'route',
        kind: 'single',
        selectedOptionIds: ['direct'],
        comment: 'Ship it.',
      },
    ]);

    await fixture.whenStable();
    fixture.detectChanges();
    const inlineAction = fixture.nativeElement.querySelector(
      '[data-testid="workbench-inline-decision-action"]') as HTMLElement;
    expect(inlineAction).not.toBeNull();
    expect(inlineAction.style.top).toBe('');
    expect(inlineAction.querySelector('[data-testid="workbench-decision-start"]')).not.toBeNull();

    // Save answers is the first enabled bar control once a point is answered (AGT-3875).
    const inlineSave = inlineAction.querySelector(
      '[data-testid="workbench-decision-record"]') as HTMLButtonElement;
    const focus = vi.spyOn(inlineSave, 'focus');
    fixture.componentInstance.onFrameMessage({
      source: frame.contentWindow,
      data: { type: WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE },
    } as MessageEvent);
    expect(focus).toHaveBeenCalledOnce();
    expect(
      fixture.nativeElement.querySelector('[data-testid="workbench-viewer-open-decisions"]')
        ?.textContent,
    ).toContain('1 open');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-draft-notice"]'))
      .not.toBeNull();

    const referenceChip = fixture.nativeElement.querySelector(
      '[data-testid="workbench-viewer-key"]',
    ) as HTMLButtonElement;
    expect(referenceChip.textContent).toContain('DEM-W4');
    expect(referenceChip.getAttribute('aria-label')).toBe('Copy key DEM-W4');
    referenceChip.click();
    expect(writeText).toHaveBeenCalledWith('DEM-W4');

    const wikiTargets: { relPath: string; reuse: 'replace-current' | 'new' }[] = [];
    fixture.componentInstance.openWiki.subscribe((path) => wikiTargets.push(path));
    expect(document.querySelector('[data-testid="workbench-viewer-open-wiki"]')).toBeNull();

    fixture.componentInstance.onFrameMessage({
      source: frame.contentWindow,
      data: { type: ISOLATED_HTML_LINK_MESSAGE, href: '../target/index.html' },
    } as MessageEvent);
    expect(wikiTargets).toEqual([{
      relPath: 'workbenches/target/index.html', reuse: 'replace-current',
    }]);

    const openSpy = vi.spyOn(window, 'open').mockImplementation(() => null);
    const confirmDialog = TestBed.inject(ConfirmDialogService);
    const sendExternalLink = () => fixture.componentInstance.onFrameMessage({
      source: frame.contentWindow,
      data: { type: ISOLATED_HTML_LINK_MESSAGE, href: 'https://example.com/reference' },
    } as MessageEvent);
    sendExternalLink();
    expect(confirmDialog.active()?.title).toBe('Open example.com?');
    expect(confirmDialog.active()?.detail).toBe('https://example.com/reference');
    expect(openSpy).not.toHaveBeenCalled();
    confirmDialog.cancel();
    await Promise.resolve();
    expect(openSpy).not.toHaveBeenCalled();

    sendExternalLink();
    confirmDialog.accept();
    await Promise.resolve();
    expect(openSpy).toHaveBeenCalledWith(
      'https://example.com/reference',
      '_blank',
      'noopener,noreferrer',
    );
    openSpy.mockRestore();

    const maximize = fixture.nativeElement.querySelector(
      '[data-testid="workbench-viewer-maximize"]',
    ) as HTMLButtonElement;
    maximize.click();
    fixture.detectChanges();
    expect(fixture.componentInstance.maximized()).toBe(true);
    expect(maximize.getAttribute('aria-label')).toBe('Restore');
    fixture.componentInstance.exitMaximized();
    expect(fixture.componentInstance.maximized()).toBe(false);

    TestBed.inject(JobsHubClient).workbenchEvent.set({
      type: 'updated',
      projectName: 'Demo',
      workbenchId: 'boundary',
      workbench: null,
      previousStatus: 'active',
      occurredAtUtc: new Date().toISOString(),
    });
    fixture.detectChanges();
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush({
      ...DOCUMENT,
      workbench: { ...DOCUMENT.workbench, summary: 'Updated through the live viewer path.' },
    });
    fixture.detectChanges();
    http.expectOne('/api/projects/Demo/workbenches/DEM-W4/references').flush({
      projectName: 'Demo',
      workbenchKey: 'DEM-W4',
      workbenchId: 'boundary',
      legacyTaskKeys: [],
      items: [],
    });
    expect(fixture.componentInstance.document()?.workbench.summary).toBe(
      'Updated through the live viewer path.',
    );
    answerDocumentContext(http, fixture);
    http.verify();
  });

  it('keeps Mark documented closed and names the open slice while a promoted slice is open', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'boundary');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const blocked: WorkbenchDocument = {
      ...DOCUMENT,
      workbench: {
        ...DOCUMENT.workbench,
        status: 'decided',
        documentation: {
          eligible: false,
          totalCount: 3,
          terminalCount: 2,
          openCount: 1,
          missingCount: 0,
          references: [
            { key: 'AGT-1', exists: true, terminal: true, lane: '6-completed' },
            { key: 'AGT-2', exists: true, terminal: true, lane: '6-completed' },
            { key: 'AGT-3', exists: true, terminal: false, lane: '2-ready' },
          ],
          blockedReason: 'Mark documented waits until every assigned card is completed or archived. '
            + 'Still open: AGT-3 (2-ready).',
        },
      },
    };
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush(blocked);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    http.expectOne('/api/projects/Demo/workbenches/DEM-W4/references').flush({
      projectName: 'Demo',
      workbenchKey: 'DEM-W4',
      workbenchId: 'boundary',
      legacyTaskKeys: [],
      items: [],
    });

    expect(fixture.nativeElement.querySelector('[data-testid="workbench-documentation-ready"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-documentation-confirm"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-documentation-blocked"]')?.textContent)
      .toContain('Still open: AGT-3');
    answerDocumentContext(http, fixture);
    http.verify();
  });

  it('starts at the heading and moves Tab past the frame to an enabled control (AGT-3829)', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: TaskService,
          useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn(), taskEvents: EMPTY },
        },
      ],
    }).compileComponents();
    (document.activeElement as HTMLElement | null)?.blur();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    document.body.appendChild(fixture.nativeElement);
    try {
      fixture.componentRef.setInput('projectName', 'Demo');
      fixture.componentRef.setInput('workbenchId', 'boundary');
      fixture.detectChanges();
      const http = TestBed.inject(HttpTestingController);
      http.expectOne('/api/projects/Demo/workbenches/boundary').flush({
        ...DOCUMENT,
        workbench: { ...DOCUMENT.workbench, phase: 'decision-ready' },
        revision: 'a'.repeat(40),
        workingTreeModified: false,
        fingerprint: 'b'.repeat(64),
      });
      await fixture.whenStable();
      fixture.detectChanges();
      http.match('/api/projects/Demo/workbenches/DEM-W4/references').forEach(request => request.flush({
        projectName: 'Demo', workbenchKey: 'DEM-W4', workbenchId: 'boundary', legacyTaskKeys: [], items: [],
      }));
      await fixture.whenStable();

      // Opening the Dossier while focus sits on the body lands on its heading.
      expect(document.activeElement?.getAttribute('data-testid')).toBe('workbench-viewer-title');

      const frame = fixture.nativeElement.querySelector(
        '[data-testid="workbench-viewer-frame"]') as HTMLIFrameElement;
      const inlineAction = fixture.nativeElement.querySelector(
        '[data-testid="workbench-inline-decision-action"]') as HTMLElement;
      const start = inlineAction.querySelector(
        '[data-testid="workbench-decision-start"]') as HTMLButtonElement;
      const rework = inlineAction.querySelector(
        '[data-testid="workbench-decision-rework"]') as HTMLButtonElement;
      const tabFromLastControl = () => fixture.componentInstance.onFrameMessage({
        source: frame.contentWindow,
        data: { type: WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE },
      } as MessageEvent);

      // Nothing in the bar is enabled: focus still leaves the frame, to the next tab stop.
      expect(start.disabled).toBe(true);
      expect(rework.disabled).toBe(true);
      expect(start.parentElement?.tabIndex).toBe(0);
      expect(rework.parentElement?.tabIndex).toBe(0);
      tabFromLastControl();
      expect(document.activeElement).toBe(inlineAction);

      fixture.componentInstance.onFrameMessage({
        source: frame.contentWindow,
        data: {
          type: WORKBENCH_DECISION_CHANGE_MESSAGE,
          responses: [{ decisionId: 'route', kind: 'single', selectedOptionIds: ['direct'], comment: null }],
        },
      } as MessageEvent);
      fixture.detectChanges();
      expect(start.disabled).toBe(false);
      const save = inlineAction.querySelector('[data-testid="workbench-decision-record"]') as HTMLButtonElement;
      expect(save.disabled).toBe(false);
      tabFromLastControl();
      expect(document.activeElement).toBe(save);
    } finally {
      fixture.nativeElement.remove();
    }
  });

  it('offers the documented transition after every referenced card is terminal', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }), refresh: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'boundary');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const ready: WorkbenchDocument = {
      ...DOCUMENT,
      workbench: {
        ...DOCUMENT.workbench,
        status: 'decided',
        documentation: {
          eligible: true,
          totalCount: 2,
          terminalCount: 2,
          openCount: 0,
          missingCount: 0,
          references: [
            { key: 'AGT-1', exists: true, terminal: true, lane: '6-completed' },
            { key: 'AGT-2', exists: true, terminal: true, lane: '7-archive' },
          ],
        },
      },
      revision: 'a'.repeat(40),
      workingTreeModified: false,
      fingerprint: 'b'.repeat(64),
    };
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush(ready);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    http.expectOne('/api/projects/Demo/workbenches/DEM-W4/references').flush({
      projectName: 'Demo',
      workbenchKey: 'DEM-W4',
      workbenchId: 'boundary',
      legacyTaskKeys: [],
      items: [],
    });

    const notice = fixture.nativeElement.querySelector(
      '[data-testid="workbench-documentation-ready"]') as HTMLElement;
    expect(notice.textContent).toContain('All referenced cards are terminal');
    (notice.querySelector('[data-testid="workbench-documentation-confirm"]') as HTMLButtonElement).click();

    const transition = http.expectOne('/api/projects/Demo/workbenches/boundary/document');
    expect(transition.request.method).toBe('POST');
    expect(transition.request.body).toEqual({
      actor: 'Operator',
      expectedRevision: 'a'.repeat(40),
      expectedFingerprint: 'b'.repeat(64),
    });
    transition.flush({
      success: true,
      errorCode: null,
      error: null,
      workbenchId: 'boundary',
      status: 'documented',
      revision: 'c'.repeat(40),
      fingerprint: 'd'.repeat(64),
      idempotent: false,
    });
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush({
      ...ready,
      workbench: { ...ready.workbench, status: 'documented', documentation: null },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    http.expectOne('/api/projects/Demo/workbenches/DEM-W4/references').flush({
      projectName: 'Demo',
      workbenchKey: 'DEM-W4',
      workbenchId: 'boundary',
      legacyTaskKeys: [],
      items: [],
    });

    expect(fixture.nativeElement.querySelector('[data-testid="workbench-documentation-ready"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('.decision-panel__stage')?.textContent).toContain('Documented');
    answerDocumentContext(http, fixture);
    http.verify();
  });

  async function openViewer(document: WorkbenchDocument) {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: {
          getReferenceStatuses: () => of([]), getCliModelCatalog: () => of({ models: [], source: 'test' }),
          getPromoteConcept: () => EMPTY, refresh: vi.fn(),
        } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('workbenchId', 'boundary');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/workbenches/boundary').flush(document);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return { fixture, http };
  }

  const committed: WorkbenchDocument = {
    ...DOCUMENT,
    workbench: { ...DOCUMENT.workbench, status: 'decision-pending', phase: 'decision-ready', sourceTaskKeys: [] },
    revision: 'a'.repeat(40), workingTreeModified: false, fingerprint: 'b'.repeat(64),
    cards: {
      projectName: 'Demo', dossierKey: 'DEM-W4', dossierPath: 'docs/workbenches/boundary/index.html',
      implementationSlices: 3, completedSlices: 0, cards: [],
    },
  };

  it('offers Create implementation cards only when the server says the Dossier can promote (AGT-3875)', async () => {
    const { fixture } = await openViewer({
      ...committed,
      promotion: {
        available: false, reason: 'no-concept-card', message: 'This Dossier has no source concept card.',
        sourceTaskKey: null, sourceJobId: null, sourceTitle: null, sourceLane: null, proposalCount: 0,
      },
    });
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('[data-testid="concept-promotion"]')).toBeNull();
    expect(root.querySelector('[data-testid="dossier-promotion-reason"]')?.textContent)
      .toContain('no source concept card');
    expect(root.querySelector('[data-testid="dossier-promotion-create-concept"]')).not.toBeNull();
    expect(fixture.componentInstance.promotionSource()).toBeNull();

    fixture.componentInstance.document.set({
      ...committed,
      promotion: {
        available: true, reason: null, message: null, sourceTaskKey: 'AGT-2123', sourceJobId: 'concept',
        sourceTitle: 'Concept', sourceLane: '5-human-review', proposalCount: 3,
      },
    });
    fixture.detectChanges();
    expect(fixture.componentInstance.promotionSource()).toBe('AGT-2123');
    expect(root.querySelector('[data-testid="concept-promotion-open"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="dossier-promotion-notice"]')).toBeNull();
  });

  it('restores an unsaved browser draft over the saved answers and warns once when leaving (AGT-3875)', async () => {
    const saved = [{ decisionId: 'route', kind: 'single' as const, selectedOptionIds: ['direct'], comment: null }];
    const draft = [{ decisionId: 'route', kind: 'single' as const, selectedOptionIds: ['queue'],
      comment: 'Hier bin ich unsicher.' }];
    new WorkbenchDecisionDraftStore().saveResponses('Demo', 'boundary', draft);
    const { fixture } = await openViewer({
      ...committed, workbench: { ...committed.workbench, recordedResponses: saved },
    });
    const warning = vi.spyOn(TestBed.inject(NotificationService), 'warning');

    expect(fixture.componentInstance.decisionResponses()).toEqual(draft);
    expect(fixture.componentInstance.unsavedAnswers()).toBe(true);
    const unload = new Event('beforeunload', { cancelable: true }) as BeforeUnloadEvent;
    fixture.componentInstance.onBeforeUnload(unload);
    expect(unload.defaultPrevented).toBe(true);

    fixture.destroy();
    expect(warning).toHaveBeenCalledTimes(1);
    expect(warning.mock.calls[0][0]).toContain('not saved in the Dossier');
    expect(TestBed.inject(WorkbenchDecisionDraftStore).draft('Demo', 'boundary')?.leaveWarned).toBe(true);
  });

  it('does not warn when the saved answers match the draft', async () => {
    const saved = [{ decisionId: 'route', kind: 'single' as const, selectedOptionIds: ['direct'], comment: 'Kept.' }];
    new WorkbenchDecisionDraftStore().saveResponses('Demo', 'boundary', saved);
    const { fixture } = await openViewer({
      ...committed, workbench: { ...committed.workbench, recordedResponses: saved },
    });
    const warning = vi.spyOn(TestBed.inject(NotificationService), 'warning');

    expect(fixture.componentInstance.unsavedAnswers()).toBe(false);
    const unload = new Event('beforeunload', { cancelable: true }) as BeforeUnloadEvent;
    fixture.componentInstance.onBeforeUnload(unload);
    expect(unload.defaultPrevented).toBe(false);
    fixture.destroy();
    expect(warning).not.toHaveBeenCalled();
  });
});
