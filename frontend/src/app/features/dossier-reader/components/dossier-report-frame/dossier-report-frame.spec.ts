import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import type { WorkbenchDecisionResponse, WorkbenchDocument } from '../../../../models/project-docs.model';
import {
  ISOLATED_HTML_LINK_MESSAGE, WORKBENCH_DECISION_CHANGE_MESSAGE, WORKBENCH_DECISION_HYDRATE_MESSAGE,
  WORKBENCH_DECISION_REVEAL_MESSAGE,
} from '../../../../services/sandboxed-html.util';
import {
  ISOLATED_HTML_READING_PROGRESS_MESSAGE, ISOLATED_HTML_READING_READY_MESSAGE, ISOLATED_HTML_READING_SET_MESSAGE,
} from '../../../../services/sandboxed-html-reading';
import { DossierReportFrameComponent } from './dossier-report-frame';

const DOCUMENT = {
  workbench: { id: 'export-retention', title: 'Export retention', entryPath: 'docs/export-retention/index.html', entryFormat: 'html' },
  html: `<h1>Export retention</h1><section data-decision-id="window" data-decision-kind="single">
    <label data-option-id="window-7"><input type="radio">7 days</label></section>`,
} as unknown as WorkbenchDocument;
const ANSWER: WorkbenchDecisionResponse[] = [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null }];

async function mount() {
  await TestBed.configureTestingModule({
    imports: [DossierReportFrameComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
  }).compileComponents();
  const fixture = TestBed.createComponent(DossierReportFrameComponent);
  fixture.componentRef.setInput('projectName', 'Demo App');
  fixture.componentRef.setInput('document', DOCUMENT);
  fixture.detectChanges();
  const frame = fixture.nativeElement.querySelector('[data-testid="dossier-report-frame"]') as HTMLIFrameElement;
  const emitted: unknown[] = [];
  fixture.componentInstance.choicesChange.subscribe(value => emitted.push(value));
  return { fixture, frame, emitted, post: vi.spyOn(frame.contentWindow!, 'postMessage') };
}

describe('DossierReportFrameComponent', () => {
  it('frames the whole report sandboxed with the inline decision bridge, never a text extract', async () => {
    const { frame } = await mount();

    expect(frame.getAttribute('sandbox')).toBe('allow-scripts');
    expect(frame.srcdoc).toContain('Export retention');
    expect(frame.srcdoc).toContain(WORKBENCH_DECISION_CHANGE_MESSAGE);
    expect(frame.srcdoc).toContain(WORKBENCH_DECISION_REVEAL_MESSAGE);
  });

  it('passes an inline change on, does not echo it back, and hydrates a change from the rail', async () => {
    const { fixture, frame, emitted, post } = await mount();

    fixture.componentInstance.onFrameMessage({ source: frame.contentWindow,
      data: { type: WORKBENCH_DECISION_CHANGE_MESSAGE, responses: ANSWER } } as unknown as MessageEvent);
    expect(emitted).toEqual([ANSWER]);
    fixture.componentRef.setInput('responses', ANSWER);
    fixture.detectChanges();
    expect(post).not.toHaveBeenCalled();

    const rail = [{ ...ANSWER[0], selectedOptionIds: [] }];
    fixture.componentRef.setInput('responses', rail);
    fixture.detectChanges();
    expect(post).toHaveBeenCalledWith({ type: WORKBENCH_DECISION_HYDRATE_MESSAGE, responses: rail, readonly: false }, '*');

    fixture.componentInstance.reveal('window');
    expect(post).toHaveBeenLastCalledWith({ type: WORKBENCH_DECISION_REVEAL_MESSAGE, decisionId: 'window' }, '*');
  });

  it('ignores messages from other windows and changes while read-only', async () => {
    const { fixture, frame, emitted } = await mount();

    fixture.componentInstance.onFrameMessage({ source: window,
      data: { type: WORKBENCH_DECISION_CHANGE_MESSAGE, responses: ANSWER } } as unknown as MessageEvent);
    fixture.componentRef.setInput('readonly', true);
    fixture.detectChanges();
    fixture.componentInstance.onFrameMessage({ source: frame.contentWindow,
      data: { type: WORKBENCH_DECISION_CHANGE_MESSAGE, responses: ANSWER } } as unknown as MessageEvent);

    expect(emitted).toEqual([]);
  });

  it('opens at the stored place in reading mode and reports only valid progress', async () => {
    const { fixture, frame } = await mount();
    const progress: number[] = [];
    fixture.componentInstance.readingProgress.subscribe(value => progress.push(value));
    const message = (data: unknown) => fixture.componentInstance.onFrameMessage({ source: frame.contentWindow, data } as unknown as MessageEvent);
    message({ type: ISOLATED_HTML_READING_PROGRESS_MESSAGE, progress: 0.5 });
    expect(progress, 'the desktop has no reading mode').toEqual([]);

    fixture.componentRef.setInput('reading', { size: '17px', position: 0.4, heading: { id: 'own', index: 1 } });
    fixture.detectChanges();
    const post = vi.spyOn(frame.contentWindow!, 'postMessage');
    expect(frame.srcdoc).toContain(ISOLATED_HTML_READING_READY_MESSAGE);
    message({ type: ISOLATED_HTML_READING_READY_MESSAGE });
    expect(post).toHaveBeenCalledWith({ type: ISOLATED_HTML_READING_SET_MESSAGE, size: '17px', position: 0.4, anchor: 'own' }, '*');
    for (const value of [0.7, 2, 'x', Number.NaN]) message({ type: ISOLATED_HTML_READING_PROGRESS_MESSAGE, progress: value });
    expect(progress).toEqual([0.7]);

    // A new text size must not send the person back to the stored place.
    fixture.componentRef.setInput('reading', { size: '20px', position: 0.4, heading: null });
    fixture.detectChanges();
    expect(post).toHaveBeenLastCalledWith({ type: ISOLATED_HTML_READING_SET_MESSAGE, size: '20px' }, '*');
  });

  it('hands a link to another page to the reader in reading mode', async () => {
    const { fixture, frame } = await mount();
    const pages: (string | null)[] = [];
    fixture.componentInstance.pageLink.subscribe(page => pages.push(page));
    fixture.componentRef.setInput('reading', { size: '17px', position: 0, heading: null });
    fixture.detectChanges();
    fixture.componentInstance.onFrameMessage({ source: frame.contentWindow,
      data: { type: ISOLATED_HTML_LINK_MESSAGE, href: '../other-doc/index.html', button: 0 } } as unknown as MessageEvent);
    expect(pages).toEqual(['other-doc/index.html']);
  });
});
