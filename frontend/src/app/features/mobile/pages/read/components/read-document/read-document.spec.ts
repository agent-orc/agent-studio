import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { MOBILE_READING_STORAGE_KEY } from '../../../../../../services/auth.service';
import { ReadingMemoryStore } from '../../state/reading-memory.store';
import { ReadDocumentComponent } from './read-document';

const DOCUMENT_URL = '/api/projects/Demo%20App/workbenches/doc';
const HTML = `<h1>Doc</h1><section data-decision-id="one" data-decision-kind="single"><h3>One?</h3>
  <p data-option-id="a">First</p><p data-option-id="b">Second</p></section>`;
const answer = (revision: string, change = {}) => ({
  workbench: { id: 'doc', title: 'Doc', summary: 'Text.', status: 'decision-pending', entryFormat: 'html', updatedAtUtc: '2026-12-01T10:00:00Z',
    sourceTaskKeys: [], openDecisionCount: 1, ...change },
  html: HTML, revision, fingerprint: `print-${revision}`,
});

describe('ReadDocumentComponent', () => {
  beforeEach(() => localStorage.clear());
  afterEach(() => localStorage.clear());

  function mount() {
    TestBed.configureTestingModule({ imports: [ReadDocumentComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(ReadDocumentComponent);
    fixture.componentRef.setInput('path', ['PROJ-1', 'doc']);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const get = (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`);
    const settle = async () => { await fixture.whenStable(); fixture.detectChanges(); };
    const list = async () => {
      http.match('/api/workbenches?view=brief').filter(request => !request.cancelled).forEach(request => request.flush({ count: 1, projects: [{
        id: 'PROJ-1', name: 'Demo App', documents: [{ id: 'doc', key: null, title: 'Doc', kind: null, updatedAt: '2026-12-01T10:00:00Z', sentence: '',
          minutes: 8, questions: 1, current: true }] }] }));
      await settle();
    };
    const document = async (body: object) => { http.expectOne(DOCUMENT_URL).flush(body); await settle(); };
    return { http, element, get, settle, list, document, fixture };
  }

  it('sends one answer against the revision it was given for and then shows the stored state', async () => {
    const { http, element, get, settle, list, document } = mount();
    await list();
    await document(answer('r1'));
    expect(get('read-minutes')!.textContent).toBe('8 minutes left');
    expect(get('read-send'), 'nothing chosen yet').toBeNull();

    element.querySelectorAll<HTMLElement>('[data-testid="read-option"]')[1].click();
    await settle();
    get('read-send')!.click();
    await settle();
    expect(get('read-send')!.hasAttribute('disabled')).toBe(true);
    const prepare = http.expectOne(`${DOCUMENT_URL}/decisions/prepare`);
    expect(prepare.request.body).toMatchObject({ outcome: 'record-only', expectedRevision: 'r1', expectedFingerprint: 'print-r1', actor: 'Owner',
      responses: [{ decisionId: 'one', selectedOptionIds: ['b'] }] });
    const responses = [{ decisionId: 'one', kind: 'single', selectedOptionIds: ['b'], comment: null }];
    prepare.flush({ success: true, revision: 'r2', fingerprint: 'print-r2', responses });
    http.expectOne(`${DOCUMENT_URL}/decisions/confirm`).flush({ success: true, revision: 'r3', fingerprint: 'print-r3', responses });
    await settle();
    expect(get('read-sent')!.textContent).toBe('Your answer is saved.');
    expect(get('read-question')).toBeNull();
    await document(answer('r3', { recordedResponses: responses }));
    expect(get('read-question')).toBeNull();
    expect(TestBed.inject(ReadingMemoryStore).marks()['PROJ-1/doc'].answered).toEqual([]);
  });

  it('keeps the answer after a conflict and sends it again against the new revision', async () => {
    const { http, element, get, settle, list, document } = mount();
    await list();
    await document(answer('r1'));
    element.querySelector<HTMLElement>('[data-testid="read-option"]')!.click();
    await settle();
    get('read-send')!.click();
    http.expectOne(`${DOCUMENT_URL}/decisions/prepare`).flush({ success: false }, { status: 409, statusText: 'Conflict' });
    await document(answer('r9'));
    expect(get('read-send-error')!.textContent).toContain('The document has changed.');
    expect(get('read-send')!.textContent).toContain('Send 1 answer');
    get('read-send')!.click();
    expect(http.expectOne(`${DOCUMENT_URL}/decisions/prepare`).request.body).toMatchObject({ expectedRevision: 'r9' });
  });

  it('keeps the answer when there is no connection', async () => {
    const { http, element, get, settle, list, document } = mount();
    await list();
    await document(answer('r1'));
    element.querySelector<HTMLElement>('[data-testid="read-option"]')!.click();
    await settle();
    get('read-send')!.click();
    http.expectOne(`${DOCUMENT_URL}/decisions/prepare`).error(new ProgressEvent('error'), { status: 0 });
    await settle();
    expect(get('read-send-error')!.textContent).toContain('There is no connection.');
    expect(get('read-send')!.hasAttribute('disabled')).toBe(false);
    expect(localStorage.getItem(MOBILE_READING_STORAGE_KEY)).toContain('"answered":["one"]');
  });

  it.each([[404, 'This document is not here any more.'], [403, 'Your account may not read this document.'], [500, 'This document could not be opened.']])(
    'says in plain words what a %s means', async (status, text) => {
      const { http, element, settle, list } = mount();
      await list();
      http.expectOne(DOCUMENT_URL).flush(null, { status, statusText: 'Failure' });
      await settle();
      expect(element.textContent).toContain(text);
    });

  it('opens a document by its address alone when the list cannot be read', async () => {
    const { http, get, settle } = mount();
    http.expectOne('/api/workbenches?view=brief').flush(null, { status: 500, statusText: 'Error' });
    await settle();
    http.expectOne('/api/projects/PROJ-1/workbenches/doc').flush(answer('r1'));
    await settle();
    expect(get('mobile-page-title')!.textContent).toBe('Doc');
  });
});
