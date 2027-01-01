import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { SettingsReview } from '../settings-review';
import { ComparisonComponent } from './comparison';

describe('ComparisonComponent', () => {
  it('keeps the batch size accessible and opens the project setting for the selected value', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), SettingsReview] });
    const fixture = TestBed.createComponent(ComparisonComponent);
    const standard = { enabled: true, maximumSize: 8 };
    const value = { ...standard, maximumSize: 4 };
    const project = { id: 'one', name: 'Birch', workspace: 'North', values: new Map([['batchGate', value]]) };
    fixture.componentRef.setInput('projects', [project]);
    fixture.componentRef.setInput('different', [project]);
    fixture.componentInstance.review.snapshot.set({ version: 3, settings: [{
      id: 'batchGate', type: 'object', standard, builtIn: standard, following: 0,
      own: [{ project: project.name, value }], ownerOnly: false, secondFactor: false,
    }] });
    const edit = vi.fn();
    fixture.componentInstance.edit.subscribe(edit);
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const button = root.querySelector<HTMLButtonElement>('[data-testid="own-value"]')!;
    expect(button.textContent?.trim()).toBe('On');
    expect(button.getAttribute('aria-label')).toContain('4');
    button.click();
    expect(edit).toHaveBeenCalledWith({ name: project.name, id: 'batchGate' });
  });
});
