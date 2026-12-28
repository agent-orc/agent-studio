import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { overview, record, setup } from '../testing/gemini-key.fixtures';
import { GeminiKeyLinkComponent } from './gemini-key-link.component';

afterEach(() => TestBed.resetTestingModule());

describe('GeminiKeyLinkComponent', () => {
  it.each([
    ['no key', [] as object[], true],
    ['a revoked key', [record('revoked')], true],
    ['a key', [record()], false],
  ])('leads the Owner to the card with %s: %s', (_, secrets, shown) => {
    const page = setup(GeminiKeyLinkComponent, 'owner');
    expect(page.find('gemini-key-link')).toBeNull();
    page.answer(overview(secrets));
    expect(page.find('gemini-key-link') !== null).toBe(shown);
    if (shown) expect(page.root.querySelector('a')!.getAttribute('href')).toBe('#/workspace/settings/gemini');
  });

  it('asks and shows nothing for a person who cannot store the key', () => {
    const page = setup(GeminiKeyLinkComponent, 'operator');
    page.http.expectNone('/api/secrets');
    expect(page.find('gemini-key-link')).toBeNull();
  });
});
