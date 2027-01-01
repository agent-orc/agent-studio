import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { SettingsReview } from '../settings-review';
import { ComparisonComponent } from './comparison';

describe('ComparisonComponent', () => {
  it('counts only displayed differences and keeps the expanded project through a refresh', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), SettingsReview] });
    const fixture = TestBed.createComponent(ComparisonComponent);
    const speech = { id: 'one', name: 'Birch', workspace: 'North', values: new Map([['dailyUpdateAloud', true]]) };
    const testing = { id: 'two', name: 'Oak', workspace: 'North', values: new Map([['testing', 'fast']]) };
    fixture.componentRef.setInput('projects', [speech, testing]);
    const rule = { builtIn: 'strict', following: 1, own: [], ownerOnly: false, secondFactor: false };
    fixture.componentInstance.review.snapshot.set({ version: 3, settings: [
      { ...rule, id: 'testing', type: 'string', standard: 'strict' },
      { ...rule, id: 'dailyUpdateAloud', type: 'boolean', builtIn: false, standard: false },
    ] });
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const names = () => root.querySelectorAll<HTMLButtonElement>('[data-testid="project-values"]');
    const first = names()[0];
    expect(first.closest('tr')?.lastElementChild?.textContent?.trim()).toBe('');
    first.click();
    fixture.detectChanges();
    fixture.componentRef.setInput('projects', [{ ...testing }, { ...speech, name: 'Birch Grove' }]);
    fixture.detectChanges();
    expect(names()[1]).toBe(first);
    expect(first.getAttribute('aria-expanded')).toBe('true');
    expect(root.querySelector('[data-testid="project-detail-value"]')?.getAttribute('aria-label')).toContain('Birch Grove');
    const filter = root.querySelector<HTMLButtonElement>('[aria-label="Projects shown"] button[aria-pressed=false]')!;
    expect(filter.textContent).toContain('Different 1');
    filter.click();
    fixture.detectChanges();
    expect(names()).toHaveLength(1);
    expect(names()[0].textContent).toContain('Oak');
  });

  it('keeps the batch size accessible and opens the project setting for the selected value', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), SettingsReview] });
    const fixture = TestBed.createComponent(ComparisonComponent);
    const standard = { enabled: true, maximumSize: 8 };
    const value = { ...standard, maximumSize: 4 };
    const project = { id: 'one', name: 'Birch', workspace: 'North', values: new Map([['batchGate', value]]) };
    fixture.componentRef.setInput('projects', [project]);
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
