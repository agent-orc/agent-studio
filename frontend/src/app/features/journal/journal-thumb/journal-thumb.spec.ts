import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { JournalEntry } from '../models/journal.model';
import { journalEntriesFixture } from '../testing/journal-fixtures';
import { JournalThumbComponent } from './journal-thumb';

describe('JournalThumbComponent (AGT-5599)', () => {
  const [change, decision, check] = journalEntriesFixture();

  function render(entry: JournalEntry): HTMLElement {
    TestBed.configureTestingModule({ imports: [JournalThumbComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(JournalThumbComponent);
    fixture.componentRef.setInput('entry', entry);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('shows the new view of a change', () => {
    expect(render(change).querySelector('img')?.getAttribute('src')).toContain('after-1440-light.png');
  });

  it('shows the two values of a check', () => {
    const root = render(check);
    expect(root.querySelectorAll('[data-bar]').length).toBe(2);
    expect(root.textContent?.trim()).toBe('29 → 18 min');
  });

  it('shows one bar without numbers when a week has no value, and the icon without any', () => {
    expect(render({ ...check, result: { ...check.result!, before: null } }).textContent?.trim()).toBe('');
    TestBed.resetTestingModule();
    expect(render({ ...check, result: { ...check.result!, before: null, after: null } }).querySelector('app-icon')).not.toBeNull();
    TestBed.resetTestingModule();
    expect(render(decision).querySelector('app-icon')).not.toBeNull();
  });
});
