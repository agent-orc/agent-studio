import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FirstLinesComponent } from './first-lines.component';
import { heightOfFirstRows } from './text-rows';

const row = (index: number) => ({ top: index * 20, bottom: index * 20 + 16 });
const rows = (count: number) => Array.from({ length: count }, (_, index) => row(index));

describe('heightOfFirstRows', () => {
  it('leaves a text that fits as it is', () => {
    expect(heightOfFirstRows([], 12)).toBeNull();
    expect(heightOfFirstRows(rows(12), 12)).toBeNull();
  });

  it('ends between the last line shown and the next one', () => {
    expect(heightOfFirstRows(rows(13), 12)).toBe(238);
  });

  it('counts pieces side by side as one line, in any order', () => {
    const values = rows(12).map(({ top, bottom }) => ({ top: top + 2, bottom: bottom + 2 }));
    expect(heightOfFirstRows([...values, ...rows(12)], 12)).toBeNull();
    expect(heightOfFirstRows([row(12), ...values, ...rows(12)], 12)).toBe(239);
  });
});

describe('FirstLinesComponent', () => {
  let resized: () => void = () => undefined;
  beforeEach(() => vi.stubGlobal('ResizeObserver', class {
    constructor(callback: () => void) { resized = callback; }
    observe = vi.fn();
    disconnect = vi.fn();
  }));
  afterEach(() => vi.unstubAllGlobals());

  function mount(previewHeight: number | null) {
    TestBed.configureTestingModule({ imports: [FirstLinesComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(FirstLinesComponent);
    fixture.componentRef.setInput('subject', 'DEMO-1');
    fixture.detectChanges();
    fixture.componentInstance.previewHeight.set(previewHeight);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    return { fixture, more: () => root.querySelector<HTMLButtonElement>('[data-testid="first-lines-more"]'),
      height: () => root.querySelector<HTMLElement>('[data-testid="first-lines-window"]')!.style.maxHeight };
  }

  it('shows a short text in full without a button', () => {
    const { more, height } = mount(null);
    expect(more()).toBeNull();
    expect(height()).toBe('');
  });

  it('opens the rest in place, and another subject starts with the first lines', () => {
    const { fixture, more, height } = mount(238);
    expect(height()).toBe('238px');
    more()!.click();
    fixture.detectChanges();
    expect(height()).toBe('');
    expect(more()!.getAttribute('aria-expanded')).toBe('true');
    fixture.componentRef.setInput('subject', 'DEMO-2');
    fixture.detectChanges();
    expect(height()).toBe('238px');
  });

  it('shows everything without a button where the place scrolls by itself', () => {
    const { fixture, more, height } = mount(238);
    fixture.componentRef.setInput('whole', true);
    fixture.detectChanges();
    expect(more()).toBeNull();
    expect(height()).toBe('');
  });

  it('keeps the last measure while a closed disclosure hides the text', () => {
    const { fixture, height } = mount(238);
    resized();
    fixture.detectChanges();
    expect(height()).toBe('238px');
  });
});
