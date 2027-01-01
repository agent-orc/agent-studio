import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { FilterSelectComponent } from './filter-select.component';

describe('FilterSelectComponent', () => {
  it('keeps the active option when choices move and emits only the user selection', () => {
    TestBed.configureTestingModule({
      imports: [FilterSelectComponent],
      providers: [provideZonelessChangeDetection()],
    });
    const fixture = TestBed.createComponent(FilterSelectComponent);
    const ref = fixture.componentRef;
    const compiler = { value: 'compiler', label: 'Build server' };
    const tester = { value: 'tester', label: 'Test server' };
    const changes: string[] = [];
    ref.instance.valueChange.subscribe(value => changes.push(value));
    ref.setInput('label', 'Machine');
    ref.setInput('allLabel', 'All machines');
    ref.setInput('options', [compiler, tester]);
    ref.setInput('value', tester.value);
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const picker = root.querySelector('select')!;
    const option = picker.selectedOptions[0];
    expect(option.value).toBe('tester');

    ref.setInput('options', [{ ...tester, label: 'Review server' }, { ...compiler }]);
    fixture.detectChanges();
    expect(picker.selectedOptions[0]).toBe(option);
    expect(option.label).toBe('Review server');
    expect(changes).toEqual([]);

    picker.value = '';
    picker.dispatchEvent(new Event('change'));
    expect(changes).toEqual(['']);
    ref.setInput('value', '');
    ref.setInput('options', [compiler]);
    fixture.detectChanges();
    expect(picker.selectedOptions[0].label).toBe('All machines');
  });
});
