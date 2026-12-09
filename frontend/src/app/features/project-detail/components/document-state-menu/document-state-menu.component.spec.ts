import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { DocumentStateMenuComponent } from './document-state-menu.component';

const DOCUMENT: WorkbenchDocument = {
  workbench: {
    id: 'delivery-plan',
    key: 'AGT-W4',
    title: 'Delivery plan',
    summary: 'A plan whose cards are running.',
    status: 'decision-pending',
    phase: 'decision-ready',
    updatedAtUtc: '2026-08-09T10:00:00Z',
    entryPath: 'docs/delivery-plan/index.html',
    valid: true,
    error: null,
    sourceTaskKeys: [],
    kind: 'plan',
    kindLabel: 'Plan',
    state: 'proposed',
    stateLabel: 'Proposed',
    column: 'proposed',
    columnLabel: 'Proposed',
    derivedState: 'in-delivery',
    derivedStateLabel: 'In delivery',
    derivedColumn: 'in-delivery',
    derivedReason: 'Cards: 1 of 3 done',
    stateCheck: true,
    owner: 'product-manager',
    ownerTitle: 'Product manager',
    contributors: ['quality-lead'],
    contributorTitles: ['Quality lead'],
    lifecycleHistory: [
      { state: 'review-requested', editedBy: 'operator', editedAtUtc: '2026-08-01T10:00:00Z', note: null },
      { state: 'proposed', editedBy: 'Operator', editedAtUtc: '2026-08-09T10:00:00Z', note: 'Ready for the decision.' },
    ],
  },
  states: [
    { state: 'draft', label: 'Draft', column: 'draft', columnLabel: 'Draft' },
    { state: 'proposed', label: 'Proposed', column: 'proposed', columnLabel: 'Proposed' },
    { state: 'in-delivery', label: 'In delivery', column: 'in-delivery', columnLabel: 'In delivery' },
    { state: 'current', label: 'Current', column: 'current', columnLabel: 'Current' },
    { state: 'archived', label: 'Archived', column: 'archived', columnLabel: 'Archived' },
  ],
  html: '<h1>Delivery plan</h1>',
  branch: 'develop',
  revision: '1234567890abcdef',
  workingTreeModified: false,
  fingerprint: 'a'.repeat(64),
};

async function render(document: WorkbenchDocument = DOCUMENT) {
  await TestBed.configureTestingModule({
    imports: [DocumentStateMenuComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }).compileComponents();
  const fixture = TestBed.createComponent(DocumentStateMenuComponent);
  fixture.componentRef.setInput('projectName', 'Agent Studio');
  fixture.componentRef.setInput('document', document);
  fixture.detectChanges();
  return { fixture, root: fixture.nativeElement as HTMLElement, http: TestBed.inject(HttpTestingController) };
}

function query<T extends HTMLElement>(root: HTMLElement, testId: string): T {
  return root.querySelector(`[data-testid="${testId}"]`) as T;
}

describe('DocumentStateMenuComponent', () => {
  it('shows the kind, the state, check with the derived reason, and the owner', async () => {
    const { fixture, root } = await render();

    expect(query(root, 'workbench-viewer-kind').textContent?.trim()).toBe('Plan');
    expect(query(root, 'workbench-viewer-state').textContent?.trim()).toBe('Proposed');
    expect(query(root, 'workbench-viewer-check').getAttribute('data-tone')).toBe('warning');
    expect(fixture.componentInstance.checkDetail()).toBe('Cards: 1 of 3 done. Suggested state: In delivery.');
    expect(query(root, 'workbench-viewer-owner').textContent?.trim()).toBe('Owner: Product manager');
    expect(fixture.componentInstance.peopleDetail()).toBe('Owner: Product manager\nContributors: Quality lead');
  });

  it('shows no check and no kind label where nothing differs or no kind is set', async () => {
    const { root } = await render({
      ...DOCUMENT,
      workbench: { ...DOCUMENT.workbench, kind: null, kindLabel: null, stateCheck: false, ownerTitle: null },
    });

    expect(query(root, 'workbench-viewer-kind')).toBeNull();
    expect(query(root, 'workbench-viewer-check')).toBeNull();
    expect(query(root, 'workbench-viewer-owner')).toBeNull();
  });

  it('moves the state with a reason and shows the latest history entries under the menu', async () => {
    const { fixture, root, http } = await render();
    const stateChanged = vi.fn();
    fixture.componentInstance.stateChanged.subscribe(stateChanged);

    query<HTMLButtonElement>(root, 'workbench-viewer-state').click();
    fixture.detectChanges();
    const form = query<HTMLFormElement>(root, 'workbench-state-form');
    expect([...form.querySelectorAll('input[type="radio"]')].map(input => (input as HTMLInputElement).value))
      .toEqual(['draft', 'proposed', 'in-delivery', 'current', 'archived']);
    const entries = [...query(form, 'workbench-state-history').querySelectorAll('li')]
      .map(entry => entry.textContent ?? '');
    expect(entries[0]).toContain('Proposed');
    expect(entries[0]).toContain('Ready for the decision.');
    expect(entries[1]).toContain('Review requested');
    const save = query<HTMLButtonElement>(form, 'workbench-state-save');
    query<HTMLInputElement>(form, 'workbench-state-option-in-delivery').click();
    fixture.detectChanges();
    expect(save.disabled).toBe(true);
    const reason = query<HTMLInputElement>(form, 'workbench-state-reason');
    reason.value = 'Decision taken; cards are running.';
    reason.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(save.disabled).toBe(false);
    save.click();

    const request = http.expectOne('/api/projects/Agent%20Studio/workbenches/delivery-plan/state');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({
      state: 'in-delivery', reason: 'Decision taken; cards are running.', actor: 'Operator',
    });
    request.flush({
      success: true, errorCode: null, error: null, workbenchId: 'delivery-plan', kind: 'plan',
      state: 'in-delivery', status: 'decided', owner: null, contributors: [], revision: 'abc', idempotent: false,
    });
    fixture.detectChanges();
    expect(stateChanged).toHaveBeenCalledOnce();
    expect(query(root, 'workbench-state-form')).toBeNull();
    http.verify();
  });

  it('keeps the menu open and shows the refusal of a state the kind does not have', async () => {
    const { fixture, root, http } = await render();

    query<HTMLButtonElement>(root, 'workbench-viewer-state').click();
    fixture.detectChanges();
    const form = query<HTMLFormElement>(root, 'workbench-state-form');
    query<HTMLInputElement>(form, 'workbench-state-option-current').click();
    const reason = query<HTMLInputElement>(form, 'workbench-state-reason');
    reason.value = 'Delivered.';
    reason.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    query<HTMLButtonElement>(form, 'workbench-state-save').click();
    http.expectOne('/api/projects/Agent%20Studio/workbenches/delivery-plan/state').flush(
      { success: false, errorCode: 'invalid-state', error: "'current' is not a state of this document." },
      { status: 400, statusText: 'Bad Request' },
    );
    fixture.detectChanges();

    expect(query(root, 'workbench-state-form').querySelector('[role="alert"]')?.textContent)
      .toContain("'current' is not a state of this document.");
    http.verify();
  });

  it('disables the menu in read-only mode', async () => {
    const { fixture, root } = await render();
    fixture.componentRef.setInput('readOnly', true);
    fixture.detectChanges();

    expect(query<HTMLButtonElement>(root, 'workbench-viewer-state').disabled).toBe(true);
  });
});
