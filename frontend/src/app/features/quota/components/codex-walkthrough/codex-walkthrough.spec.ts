import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { CodexWalkthroughComponent } from './codex-walkthrough';

describe('CodexWalkthroughComponent', () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('derives the same image on the way back and hides autoplay for reduced motion', () => {
    vi.stubGlobal('matchMedia', () => ({ matches: true, addEventListener: vi.fn(), removeEventListener: vi.fn() }));
    const fixture = TestBed.createComponent(CodexWalkthroughComponent);
    fixture.detectChanges();
    const view = fixture.componentInstance;
    const frame = () => {
      fixture.detectChanges();
      // Angular leaves an empty class attribute when the last bound class clears.
      return fixture.nativeElement.querySelector('svg').outerHTML.replaceAll(' class=""', '');
    };
    expect(fixture.nativeElement.querySelectorAll('button')).toHaveLength(2);
    const states = [frame()];
    for (let i = 2; i <= 7; i++) {
      view.move(1);
      states.push(frame());
      expect(view.runs()).toEqual([0, 0, 0, 3, 3, 5, 5][i - 1]);
    }
    for (let i = 5; i >= 0; i--) {
      view.move(-1);
      expect(frame()).toBe(states[i]);
    }
  });

  it('starts on demand, pauses, stops on the last step and replays', () => {
    vi.useFakeTimers();
    const fixture = TestBed.createComponent(CodexWalkthroughComponent);
    const view = fixture.componentInstance;
    fixture.detectChanges();
    vi.advanceTimersByTime(4000);
    expect(view.step()).toBe(1);
    view.toggle();
    fixture.detectChanges();
    vi.advanceTimersByTime(4000);
    expect(view.step()).toBe(2);
    view.toggle();
    fixture.detectChanges();
    vi.advanceTimersByTime(4000);
    expect(view.step()).toBe(2);
    view.toggle();
    fixture.detectChanges();
    vi.advanceTimersByTime(20000);
    expect(view.step()).toBe(7);
    expect(view.playing()).toBe(false);
    view.toggle();
    expect(view.step()).toBe(1);
  });
});
