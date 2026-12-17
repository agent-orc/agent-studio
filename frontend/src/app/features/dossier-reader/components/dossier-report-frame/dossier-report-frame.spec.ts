import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import type { WorkbenchDecisionResponse, WorkbenchDocument } from '../../../../models/project-docs.model';
import {
  WORKBENCH_DECISION_CHANGE_MESSAGE, WORKBENCH_DECISION_HYDRATE_MESSAGE, WORKBENCH_DECISION_REVEAL_MESSAGE,
} from '../../../../services/sandboxed-html.util';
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
});
