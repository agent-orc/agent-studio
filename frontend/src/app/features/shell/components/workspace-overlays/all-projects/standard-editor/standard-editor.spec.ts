import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { SettingsReview } from '../settings-review';
import { speechIds } from '../standard-rows';
import { StandardEditorComponent } from './standard-editor';

describe('StandardEditorComponent', () => {
  it('uses a single disclosure for both the setting name and count, separate from the mixed checkbox', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), SettingsReview] });
    const fixture = TestBed.createComponent(StandardEditorComponent);
    fixture.componentRef.setInput('projects', []);
    fixture.componentRef.setInput('different', []);
    fixture.componentRef.setInput('knownHosts', []);
    const review = fixture.componentInstance.review;
    review.snapshot.set({ version: 3, settings: speechIds.map((id, index) => ({
      id, type: 'boolean', standard: index === 0, builtIn: false, following: 0,
      own: [], ownerOnly: false, secondFactor: false,
    })) });
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const row = root.querySelector('#row-' + speechIds[0])!;
    const label = row.querySelector<HTMLLabelElement>('label[for]')!;
    const button = row.querySelector<HTMLButtonElement>('button[aria-expanded]')!;
    expect(row.querySelectorAll('button[aria-expanded]')).toHaveLength(1);
    expect(label.control).toBe(button);
    label.click();
    fixture.detectChanges();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(row.querySelector('[role="region"]')).toBeTruthy();
    button.click();
    fixture.detectChanges();
    expect(button.getAttribute('aria-expanded')).toBe('false');
    const control = row.querySelector<HTMLInputElement>('input')!;
    expect(control.indeterminate).toBe(true);
    expect(control.getAttribute('role')).toBeNull();
    expect(review.draft()).toEqual({});
    control.click();
    fixture.detectChanges();
    expect(control.getAttribute('role')).toBe('switch');
    expect(control.indeterminate).toBe(false);
  });
});
