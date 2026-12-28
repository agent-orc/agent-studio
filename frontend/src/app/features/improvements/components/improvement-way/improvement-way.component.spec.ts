import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { ImprovementCard } from '../../models/improvements.model';
import { improvementCard, improvementCardsFixture, improvementLesson } from '../improvements-page/improvements-fixtures';
import { causeAndProposal } from './improvement-way-steps';
import { ImprovementWayComponent } from './improvement-way.component';

describe('ImprovementWayComponent', () => {
  /** The words of an element; neighbouring elements have no space between them in the page. */
  const words = (element: Element | null): string => {
    const walker = document.createTreeWalker(element!, NodeFilter.SHOW_TEXT);
    const parts: string[] = [];
    while (walker.nextNode()) parts.push(walker.currentNode.textContent ?? '');
    return parts.join(' ').replace(/\s+/g, ' ').trim();
  };

  async function render(card: ImprovementCard) {
    TestBed.configureTestingModule({ imports: [ImprovementWayComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(ImprovementWayComponent);
    fixture.componentRef.setInput('card', card);
    await fixture.whenStable();
    const steps = [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('[data-step]')];
    return { steps, texts: steps.map(words), recorded: steps.map(step => step.classList.contains('way__step--recorded')) };
  }

  const fixtureCard = (key: string) => improvementCardsFixture().cards.find(card => card.key === key)!;

  it('shows the six steps in order with all data', async () => {
    const { steps, texts, recorded } = await render(fixtureCard('AGT-5312'));
    expect(texts).toEqual([
      'Fault Builds in coding runs 29 min per card, target 20',
      'Cause The agent check built every project, also for a change in one of them.',
      'Proposal After this card it builds the changed projects and those that use them.',
      'Trial Live since 10 Dec',
      'Result Before 29 min After 18 min The value fell by more than its week-to-week variation of 3.2 minutes before the deploy.',
      'Standard Kept as the standard Author checks build the affected projects; only the release builds everything. '
        + 'The builds are 11 minutes shorter per card and no gate missed a compile error. docs/ operations/ testing/ backend-test-projects.md',
    ]);
    expect(recorded).toEqual([true, true, true, true, true, true]);
    expect(steps[5].querySelector('.way__path')!.textContent!.trim()).toBe('docs/operations/testing/backend-test-projects.md');
    const [before, after] = [...steps[4].querySelectorAll<HTMLElement>('.bar__fill')].map(bar => parseFloat(bar.style.width));
    expect(before).toBe(100);
    expect(after).toBeCloseTo(61.6, 1);
  });

  it('says "Not recorded" for each step without data', async () => {
    const { steps, texts, recorded } = await render(improvementCard('AGT-1'));
    expect(texts).toEqual(['Fault Builds in coding runs 29 min per card, target 20', 'Cause Not recorded', 'Proposal Not recorded',
      'Trial Not recorded', 'Result Not recorded', 'Standard Not recorded']);
    expect(recorded).toEqual([true, false, false, false, false, false]);
    expect(steps[4].querySelector('.bar__fill')).toBeNull();
  });

  it('ends the row of a change that was taken back with the reason and the card that removes it', async () => {
    const { steps } = await render(fixtureCard('AGT-5298'));
    const last = steps.at(-1)!;
    expect(words(last)).toBe('Standard Taken back Reviews took the memory of coding runs, and both waited longer. Next card AGT-5452');
    expect(last.querySelector('[data-testid="improvement-decision"]')!.getAttribute('data-tone')).toBe('neutral');
    expect(last.querySelector('a')!.getAttribute('href')).toBe('#/tasks/AGT-5452');
  });

  it('shows that the team tries something else', async () => {
    const { texts } = await render(improvementCard('AGT-1', { lesson: improvementLesson('try-other', 'No gain.') }));
    expect(texts.at(-1)).toBe('Standard Try something else No gain.');
  });

  it.each([
    [null, null, null],
    ['   ', null, null],
    ['Builds run once.', null, 'Builds run once.'],
    ['Builds run once. They ran twice. Nothing else changes.', 'They ran twice.', 'Builds run once.'],
    ['Builds ran twice. That cost 3.5 hours. After this card they run once. Tests stay.', 'Builds ran twice. That cost 3.5 hours.', 'After this card they run once.'],
    ['This card runs builds once. They ran twice.', 'They ran twice.', 'This card runs builds once.'],
  ])('reads cause and proposal from the summary %j', (summary, cause, proposal) => {
    expect(causeAndProposal(summary)).toEqual({ cause, proposal });
  });
});
