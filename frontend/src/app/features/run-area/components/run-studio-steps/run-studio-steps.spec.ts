import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import type { StudioStep } from '../../models/studio-version';
import { RunStudioStepsComponent } from './run-studio-steps';

const step = (values: Partial<StudioStep>): StudioStep => ({
  name: 'Built', tone: 'neutral', label: 'Open', atUtc: null, seconds: null, usualSeconds: null, current: false, note: null, ...values });

describe('RunStudioStepsComponent (AGT-5538)', () => {
  let fixture: ComponentFixture<RunStudioStepsComponent>;
  const item = (name: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-step="${name}"]`)!;
  const time = (name: string) => item(name).querySelector('.steps__time')!.textContent;
  const show = (...steps: StudioStep[]) => {
    fixture.componentRef.setInput('steps', steps);
    fixture.componentRef.setInput('timeZone', 'Europe/Berlin');
    fixture.detectChanges();
  };

  beforeEach(async () => {
    await TestBed.configureTestingModule({ imports: [RunStudioStepsComponent], providers: [provideZonelessChangeDetection()] }).compileComponents();
    fixture = TestBed.createComponent(RunStudioStepsComponent);
  });

  it('shows the state and the time of each step', () => {
    show(
      step({ name: 'Chosen', tone: 'success', label: 'Done', atUtc: '2026-12-28T11:00:00Z' }), // fixed-date: step fixture
      step({ name: 'Built', tone: 'success', label: 'Done', seconds: 420 }),
      step({ name: 'Full check', tone: 'success', label: 'Done' }),
      step({ name: 'Switch', usualSeconds: 120 }),
      step({ name: 'Hosts follow' }));
    expect(time('Chosen')).toBe('Mon 28 Dec, 12:00');
    expect(time('Built')).toBe('7 min');
    expect(item('Built').textContent).toContain('Done');
    expect(time('Full check')).toBe('No time reported');
    expect(time('Switch')).toBe('usually 2 min');
    expect(time('Hosts follow')).toBe('—');
  });

  it('marks the running step and keeps its bar below the end', () => {
    show(step({ name: 'Built' }), step({ name: 'Full check', tone: 'running', label: 'Running', seconds: 600, usualSeconds: 300, current: true }));
    expect(item('Full check').getAttribute('aria-current')).toBe('step');
    expect(item('Built').hasAttribute('aria-current')).toBe(false);
    expect(time('Full check')).toBe('10 min so far, usually 5 min');
    expect(item('Full check').querySelector<HTMLElement>('.steps__bar')!.style.width).toBe('95%');
    expect(item('Built').querySelector('.steps__bar')).toBeNull();
  });

  it('keeps the element of a step when its state changes', () => {
    show(step({ name: 'Built', label: 'Running', tone: 'running', current: true }), step({ name: 'Full check' }));
    const before = item('Built');
    show(step({ name: 'Built', label: 'Done', tone: 'success', seconds: 60 }), step({ name: 'Full check', label: 'Failed', tone: 'danger', current: true }));
    expect(item('Built')).toBe(before);
    expect(item('Full check').classList).toContain('steps__item--failed');
  });
});
