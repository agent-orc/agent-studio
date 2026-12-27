import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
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
    /** Waits until the page shows the expected state, or has sent the expected request. */
    const waitForPage = <T>(expectState: () => T): Promise<T> => vi.waitFor(async () => {
      await fixture.whenStable();
      fixture.detectChanges();
      return expectState();
    }, { timeout: 10_000 });
    const request = (url: string) => waitForPage(() => http.expectOne(url));
    const list = () => {
      http.match('/api/workbenches?view=brief').filter(request => !request.cancelled).forEach(request => request.flush({ count: 1, projects: [{
        id: 'PROJ-1', name: 'Demo App', documents: [{ id: 'doc', key: null, title: 'Doc', kind: null, updatedAt: '2026-12-01T10:00:00Z', sentence: '',
          minutes: 8, questions: 1, current: true }] }] }));
    };
    const document = async (body: object) => { (await request(DOCUMENT_URL)).flush(body); };
    const choose = async (index: number) => {
      const option = await waitForPage(() => {
        const options = element.querySelectorAll<HTMLElement>('[data-testid="read-option"]');
        expect(options).toHaveLength(2);
        return options[index];
      });
      option.click();
    };
    const send = async () => {
      const button = await waitForPage(() => {
        const found = get('read-send');
        expect(found?.hasAttribute('disabled')).toBe(false);
        return found!;
      });
      button.click();
    };
    return { element, get, waitForPage, request, list, document, choose, send };
  }

  it('sends one answer against the revision it was given for and then shows the stored state', async () => {
    const { get, waitForPage, request, list, document, choose, send } = mount();
    list();
    await document(answer('r1'));
    await waitForPage(() => expect(get('read-minutes')?.textContent).toBe('8 minutes left'));
    expect(get('read-send'), 'nothing chosen yet').toBeNull();

    await choose(1);
    await send();
    await waitForPage(() => expect(get('read-send')?.hasAttribute('disabled')).toBe(true));
    const prepare = await request(`${DOCUMENT_URL}/decisions/prepare`);
    expect(prepare.request.body).toMatchObject({ outcome: 'record-only', expectedRevision: 'r1', expectedFingerprint: 'print-r1', actor: 'Owner',
      responses: [{ decisionId: 'one', selectedOptionIds: ['b'] }] });
    const responses = [{ decisionId: 'one', kind: 'single', selectedOptionIds: ['b'], comment: null }];
    prepare.flush({ success: true, revision: 'r2', fingerprint: 'print-r2', responses });
    (await request(`${DOCUMENT_URL}/decisions/confirm`)).flush({ success: true, revision: 'r3', fingerprint: 'print-r3', responses });
    await waitForPage(() => {
      expect(get('read-sent')?.textContent).toBe('Your answer is saved.');
      expect(get('read-question')).toBeNull();
    });
    await document(answer('r3', { title: 'Doc with the answer', recordedResponses: responses }));
    await waitForPage(() => {
      expect(get('mobile-page-title')?.textContent).toBe('Doc with the answer');
      expect(get('read-question')).toBeNull();
    });
    expect(TestBed.inject(ReadingMemoryStore).marks()['PROJ-1/doc'].answered).toEqual([]);
  });

  it('keeps the answer after a conflict and sends it again against the new revision', async () => {
    const { get, waitForPage, request, list, document, choose, send } = mount();
    list();
    await document(answer('r1'));
    await choose(0);
    await send();
    (await request(`${DOCUMENT_URL}/decisions/prepare`)).flush({ success: false }, { status: 409, statusText: 'Conflict' });
    await document(answer('r9'));
    await waitForPage(() => {
      expect(get('read-send-error')?.textContent).toContain('The document has changed.');
      expect(get('read-send')?.textContent).toContain('Send 1 answer');
    });
    await send();
    expect((await request(`${DOCUMENT_URL}/decisions/prepare`)).request.body).toMatchObject({ expectedRevision: 'r9' });
  });

  it('keeps the answer when there is no connection', async () => {
    const { get, waitForPage, request, list, document, choose, send } = mount();
    list();
    await document(answer('r1'));
    await choose(0);
    await send();
    (await request(`${DOCUMENT_URL}/decisions/prepare`)).error(new ProgressEvent('error'), { status: 0 });
    await waitForPage(() => {
      expect(get('read-send-error')?.textContent).toContain('There is no connection.');
      expect(get('read-send')?.hasAttribute('disabled')).toBe(false);
    });
    expect(localStorage.getItem(MOBILE_READING_STORAGE_KEY)).toContain('"answered":["one"]');
  });

  it.each([[404, 'This document is not here any more.'], [403, 'Your account may not read this document.'], [500, 'This document could not be opened.']])(
    'says in plain words what a %s means', async (status, text) => {
      const { element, waitForPage, request, list } = mount();
      list();
      (await request(DOCUMENT_URL)).flush(null, { status, statusText: 'Failure' });
      await waitForPage(() => expect(element.textContent).toContain(text));
    });

  it('opens a document by its address alone when the list cannot be read', async () => {
    const { get, waitForPage, request } = mount();
    (await request('/api/workbenches?view=brief')).flush(null, { status: 500, statusText: 'Error' });
    (await request('/api/projects/PROJ-1/workbenches/doc')).flush(answer('r1'));
    await waitForPage(() => expect(get('mobile-page-title')?.textContent).toBe('Doc'));
  });
});
