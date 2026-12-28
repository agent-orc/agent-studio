import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { GEMINI_KEY_NAME } from '../../../models/gemini-key.model';
import { overview, record, setup } from '../testing/gemini-key.fixtures';
import { GeminiKeyCardComponent } from './gemini-key-card.component';

const ROUTE = `/api/secrets/workspace/${GEMINI_KEY_NAME}`;

afterEach(() => TestBed.resetTestingModule());

describe('GeminiKeyCardComponent', () => {
  it('keeps the key in the field when saving fails, and clears it when the key is stored', () => {
    const page = setup(GeminiKeyCardComponent, 'owner');
    page.answer(overview([]));
    expect(page.find('gemini-key-status')!.textContent).toContain('Not stored');
    const value = `value-${crypto.randomUUID()}`;
    page.type(`  ${value}\n`);

    page.click('gemini-key-save');
    page.http.expectOne('/api/secrets/workspace').flush({ message: 'No key file.' }, { status: 503, statusText: 'Unavailable' });
    page.detect();
    expect(page.find('gemini-key-error')!.textContent).toContain('No key file.');
    expect(page.find<HTMLInputElement>('gemini-key-value')!.value).toContain(value);

    page.click('gemini-key-save');
    const save = page.http.expectOne('/api/secrets/workspace');
    expect(save.request.body).toEqual({ name: GEMINI_KEY_NAME, value });
    save.flush(record());
    page.detect();
    expect(page.find('gemini-key-facts')!.textContent).toMatch(/27 Dec 2026.*second\.owner.*Never/);
    page.click('gemini-key-replace');
    expect(page.find<HTMLInputElement>('gemini-key-value')!.value).toBe('');
  });

  it.each([['ok', 'works'], ['refused', 'refused'], ['quota', 'quota'], ['unreachable', 'did not answer']])(
    'says what the answer %s means and reads the last use again', (result, words) => {
      const page = setup(GeminiKeyCardComponent, 'owner');
      page.answer(overview([record()]));
      page.click('gemini-key-test');
      page.http.expectOne({ method: 'POST', url: '/api/workspace/gemini/test' }).flush({ result });
      page.answer(overview([record('active', '2026-12-28T12:00:00Z')]));
      expect(page.find('gemini-key-result')!.textContent).toContain(words);
      expect(page.find('gemini-key-facts')!.textContent).toContain('28 Dec 2026');
    });

  it('asks once before it removes the key', () => {
    const page = setup(GeminiKeyCardComponent, 'owner');
    page.answer(overview([record()]));
    page.click('gemini-key-remove');
    page.click('gemini-key-remove-cancel');
    page.http.expectNone(ROUTE);
    expect(page.find('gemini-key-test')).not.toBeNull();
    page.click('gemini-key-remove');
    page.click('gemini-key-remove-confirm');
    page.http.expectOne({ method: 'DELETE', url: ROUTE }).flush(null);
    page.detect();
    expect(page.find('gemini-key-status')!.textContent).toContain('Not stored');
    expect(page.find('gemini-key-form')).not.toBeNull();
  });

  it('shows a person who is not the Owner the state without any action', () => {
    const page = setup(GeminiKeyCardComponent, 'operator');
    page.answer(overview([record()]));
    expect(page.find('gemini-key-status')!.textContent).toContain('Stored');
    expect(page.find('gemini-key-owner-only')).not.toBeNull();
    expect(page.root.querySelectorAll('button, input')).toHaveLength(0);
  });

  it('does not call a key that cannot be opened missing', () => {
    const page = setup(GeminiKeyCardComponent, 'owner');
    page.answer(overview([], [{ id: '1', scope: 'workspace', name: GEMINI_KEY_NAME, problem: 'key-unavailable', reason: '' }]));
    expect(page.find('gemini-key-status')!.textContent).toContain('Cannot be read');
    expect(page.find('gemini-key-form')).toBeNull();
  });
});
