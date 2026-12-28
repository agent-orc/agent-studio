import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { DecisionProgress, DecisionProgressStep } from '../../../../models/project-docs.model';
import { DossierDecisionProgressComponent } from './dossier-decision-progress';

const card = (key: string, lane: string | null, live: boolean | null = null) => ({ key, title: lane && `Card ${key}`, lane, live });
const progress = (step: DecisionProgressStep, more: Partial<DecisionProgress> = {}): DecisionProgress => ({ step, cards: [], heldBy: null, ...more });

function mount(value: DecisionProgress, planner: string | null = null) {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(DossierDecisionProgressComponent);
  fixture.componentRef.setInput('progress', value);
  fixture.componentRef.setInput('title', 'Start');
  fixture.componentRef.setInput('planner', planner);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const text = (id: string) => host.querySelector(`[data-testid="${id}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  return { fixture, host, text };
}

describe('DossierDecisionProgressComponent', () => {
  it.each([
    ['decided', 1, 'Step 1 of 4: Decided'], ['in-work', 2, 'Step 2 of 4: In work'],
    ['checked', 3, 'Step 3 of 4: Checked'], ['live', 4, 'Step 4 of 4: Live'],
  ] as const)('shows the four steps and names the reached one: %s', (step, reached, words) => {
    const { host, text } = mount(progress(step));
    const steps = Array.from(host.querySelectorAll('li'));
    expect(steps.map(item => item.textContent)).toEqual(['Decided', 'In work', 'Checked', 'Live']);
    expect(steps.filter(item => item.classList.contains('progress__step--reached'))).toHaveLength(reached);
    expect(steps.findIndex(item => item.getAttribute('aria-current') === 'step')).toBe(reached - 1);
    expect(text('decision-progress-step')).toBe(words);
  });

  it('opens the cards below with lane, live state and a link', () => {
    const { fixture, host, text } = mount(progress('in-work', { cards: [
      card('AGT-12', '6-completed', true), card('AGT-13', '6-completed', false), card('AGT-14', '2-ready'), card('AGT-99', null)] }));
    const toggle = host.querySelector<HTMLButtonElement>('[data-testid="decision-progress-toggle"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(text('decision-progress-toggle')).toBe('Cards (4)');
    expect(text('decision-progress-card')).toBeNull();
    expect(text('decision-progress-no-card')).toBeNull();

    toggle.click();
    fixture.detectChanges();

    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    const rows = Array.from(host.querySelectorAll('[data-testid="decision-progress-card"]'), row => row.textContent!.replace(/\s+/g, ' ').trim());
    expect(rows).toEqual([
      expect.stringMatching(/^AGT-12 Card AGT-12 ?Accepted ?Live$/), expect.stringMatching(/^AGT-13 Card AGT-13 ?Accepted ?Not live yet$/),
      expect.stringMatching(/^AGT-14 Card AGT-14 ?Ready$/), expect.stringMatching(/^AGT-99 ?No such card$/)]);
    expect(host.querySelector('a')!.getAttribute('href')).toBe('#/tasks/AGT-12');
    expect(host.querySelectorAll('a')).toHaveLength(3);
  });

  it('names the card that waits for a person', () => {
    const heldBy = { key: 'AGT-12', title: 'Export job', reason: 'escalated' as const, sentence: 'The disk is full.' };
    expect(mount(progress('in-work', { cards: [card('AGT-12', '5e-escalated')], heldBy })).text('decision-progress-held'))
      .toBe('Held by AGT-12 Export job: The disk is full.');
    TestBed.resetTestingModule();
    expect(mount(progress('decided')).text('decision-progress-held')).toBeNull();
  });

  it('says who plans an answer without cards', () => {
    for (const [plannedBy, planner, words] of [
      ['Harper', null, 'No card yet. Harper plans it.'], [undefined, 'Mira', 'No card yet. Mira plans it.'], [undefined, null, 'No card yet.'],
    ] as const) {
      const { host, text } = mount(progress('decided', { plannedBy }), planner);
      expect(text('decision-progress-no-card')).toBe(words);
      expect(host.querySelector('button')).toBeNull();
      TestBed.resetTestingModule();
    }
  });
});
