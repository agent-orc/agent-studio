import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { By } from '@angular/platform-browser';
import { aroundEach, describe, expect, it, vi } from 'vitest';
import { withStorageValues } from '../../../../../testing/browser-storage';
import { of } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { WorkbenchDecisionResult, WorkbenchDocument } from '../../../../models/project-docs.model';
import { WORKBENCH_DECISION_CHANGE_MESSAGE, WORKBENCH_DECISION_HYDRATE_MESSAGE } from '../../../../services/sandboxed-html.util';
import { WorkbenchDecisionStore } from '../../../../services/workbench-decision.store';
import { DossierReportFrameComponent } from '../dossier-report-frame/dossier-report-frame';
import { DossierReportWorkspaceComponent } from './dossier-report-workspace';

/** The browser drafts of every Dossier; each test starts without any and leaves none behind. */
const DRAFTS = 'atp.workbench-decision-drafts.v1';

const DOCUMENT = {
  workbench: {
    id: 'export-retention', title: 'Export retention', entryPath: 'docs/export-retention/index.html', entryFormat: 'html',
    decisionEntries: [{ id: 'ER-D1', decisionId: 'window', title: 'Retention window', question: 'Which window?',
      options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30', status: 'open' }],
    recordedResponses: [],
  },
  html: `<h1>Export retention</h1><section data-decision-id="window" data-decision-kind="single">
    <label data-option-id="window-7"><input type="radio">7 days</label>
    <label data-option-id="window-30"><input type="radio" checked>30 days</label></section>`,
  branch: 'main', revision: 'a'.repeat(40), workingTreeModified: false, fingerprint: 'f'.repeat(64),
} as unknown as WorkbenchDocument;

async function mount(result: Partial<WorkbenchDecisionResult> = {}) {
  const recordChoices = vi.fn(() => of({ success: true, ...result }));
  const success = vi.fn();
  await TestBed.configureTestingModule({
    imports: [DossierReportWorkspaceComponent],
    providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
      { provide: WorkbenchDecisionStore, useValue: { recordChoices } },
      { provide: NotificationService, useValue: { success } },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(DossierReportWorkspaceComponent);
  fixture.componentRef.setInput('projectName', 'Demo App');
  fixture.componentRef.setInput('document', DOCUMENT);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const frame = host.querySelector('[data-testid="dossier-report-frame"]') as HTMLIFrameElement;
  const saved: unknown[] = [];
  fixture.componentInstance.saved.subscribe(() => saved.push(true));
  return { fixture, host, frame, recordChoices, saved, success, post: vi.spyOn(frame.contentWindow!, 'postMessage') };
}

const row = (host: HTMLElement) => host.querySelector('[data-testid="dossier-rail-item"]')!;
const summary = (host: HTMLElement) => host.querySelector('[data-testid="dossier-decision-summary"]')?.textContent
  ?.replace(/\s*·\s*/g, ' · ').replace(/\s+/g, ' ').trim();

describe('DossierReportWorkspaceComponent', () => {
  aroundEach(runTest => withStorageValues(sessionStorage, { [DRAFTS]: null }, () =>
    withStorageValues(localStorage, { [DRAFTS]: null }, runTest)));

  it('reads the report beside the rail and opens with the recommendation open, not confirmed', async () => {
    const { host } = await mount();

    expect(host.querySelector('[data-testid="dossier-report-frame"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="dossier-workspace-rail"]')?.hasAttribute('hidden')).toBe(false);
    expect(summary(host)).toBe('1 open');
    expect(host.querySelector('[data-testid="dossier-rail-progress"]')?.textContent).toContain('0 of 1 confirmed');
    expect(row(host).getAttribute('data-status')).toBe('open');
  });

  it('shows a pick in the report on the rail at once, marked until confirmed', async () => {
    const { fixture, host, frame } = await mount();

    const reader = fixture.debugElement.query(By.directive(DossierReportFrameComponent)).componentInstance as DossierReportFrameComponent;
    reader.onFrameMessage({ source: frame.contentWindow, data: {
      type: WORKBENCH_DECISION_CHANGE_MESSAGE,
      responses: [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null }],
    } } as unknown as MessageEvent);
    fixture.detectChanges();

    expect(row(host).getAttribute('data-status')).toBe('marked');
    expect(row(host).querySelector<HTMLInputElement>('[data-option-id="window-7"] input')!.checked).toBe(true);
    expect(row(host).classList).toContain('rail__item--active');
    expect(summary(host)).toBe('1 marked');
  });

  it('shows a pick in the rail in the report at once', async () => {
    const { fixture, host, post } = await mount();

    const seven = row(host).querySelector<HTMLInputElement>('[data-option-id="window-7"] input')!;
    seven.checked = true;
    seven.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    expect(post).toHaveBeenCalledWith({ type: WORKBENCH_DECISION_HYDRATE_MESSAGE, readonly: false,
      responses: [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null }] }, '*');
    expect(row(host).getAttribute('data-status')).toBe('marked');
  });

  it('confirms through the Dossier routes and asks the host to reload', async () => {
    const { fixture, host, recordChoices, saved } = await mount();

    (row(host).querySelector('[data-testid="dossier-rail-confirm"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    expect(recordChoices).toHaveBeenCalledWith('Demo App', 'export-retention', expect.objectContaining({
      outcome: 'record-only', actor: 'Owner',
      responses: [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null }],
    }));
    expect(saved).toHaveLength(1);
  });

  it('shows what the confirmed answer did to each card, also after the host reloads the Dossier', async () => {
    const { fixture, host, success } = await mount({ cardStarts: { movesAllowed: true, message: null, answers: [{
      decisionId: 'window', title: 'Retention window', optionIds: ['window-30'], cards: [
        { key: 'AGT-12', title: 'Keep 30 days', lane: '2-ready', status: 'started' },
        { key: 'AGT-13', title: 'Purge job', lane: '3-progress', status: 'already-running' },
        { key: 'AGT-14', title: 'Receipt', lane: '1-preparation', status: 'refused', reason: 'The card is a decision.' },
      ] }] } });

    (row(host).querySelector('[data-testid="dossier-rail-confirm"]') as HTMLButtonElement).click();
    fixture.componentRef.setInput('document', { ...DOCUMENT, workbench: { ...DOCUMENT.workbench } });
    fixture.detectChanges();

    expect([...row(host).querySelectorAll('[data-testid="dossier-rail-card-result"] li')].map(item => [
      item.textContent?.replace(/\s+/g, ' ').trim(), item.querySelector('[data-testid="dossier-rail-card-status"]')?.getAttribute('data-tone'),
    ])).toEqual([
      ['AGT-12 Keep 30 days Started, now in Ready', 'success'],
      ['AGT-13 Purge job Already running (In Progress)', 'info'],
      ['AGT-14 Receipt Not moved. The card is a decision.', 'warning'],
    ]);
    expect(success).toHaveBeenCalledWith('Retention window: confirmed in the Dossier. Started: AGT-12. '
      + 'Already running: AGT-13. Not moved: AGT-14 (The card is a decision.).');
  });

  it('says that no card moved when the person may not move cards', async () => {
    const message = 'Your answer is saved. No card moved. You do not have the right to move cards in this project.';
    const { fixture, host, success } = await mount({ cardStarts: { movesAllowed: false, message, answers: [{
      decisionId: 'window', title: 'Retention window', optionIds: ['window-30'],
      cards: [{ key: 'AGT-12', title: 'Keep 30 days', lane: '0-backlog', status: 'refused', reason: 'You do not have the right to move cards in this project.' }],
    }] } });

    (row(host).querySelector('[data-testid="dossier-rail-confirm"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    expect(host.querySelector('[data-testid="dossier-rail-card-message"]')?.textContent?.trim()).toBe(message);
    expect(success).toHaveBeenCalledWith(`Retention window: confirmed in the Dossier. ${message} Not moved: AGT-12.`);
  });

  it('hides the rail in reading mode so the report takes the full width', async () => {
    const { fixture, host } = await mount();

    (host.querySelector('[data-testid="dossier-reading-mode"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    expect(host.querySelector('[data-testid="dossier-workspace-rail"]')?.hasAttribute('hidden')).toBe(true);
    expect(host.querySelector('[data-testid="dossier-report-workspace"]')?.getAttribute('data-reading')).toBe('true');
    expect(host.querySelector('[data-testid="dossier-reading-mode"]')?.textContent?.trim()).toBe('Show decisions');
  });
});
