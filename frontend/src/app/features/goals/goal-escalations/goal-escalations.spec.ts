import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { GoalDecision } from '../../../models/project-goals.model';
import { exampleDecision, exampleDecisions } from '../testing/goal-page.fixture';
import { GoalEscalationsComponent } from './goal-escalations';

describe('GoalEscalationsComponent', () => {
  function render(decisions: GoalDecision[], showEmpty = false) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(GoalEscalationsComponent);
    fixture.componentRef.setInput('decisions', decisions);
    fixture.componentRef.setInput('showEmpty', showEmpty);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('shows each open hard-limit escalation with its recommendation and a Decision Desk link', () => {
    const host = render(exampleDecisions());
    expect(host.querySelectorAll('[data-testid^="goal-escalation-DEC"]')).toHaveLength(1);
    expect(host.querySelector('[data-testid="goal-escalation-DEC-MEMO-8"]')?.textContent).toContain('Skip the restore drill to meet M2?');
    expect(host.querySelector('[data-testid="goal-escalation-recommended-DEC-MEMO-8"]')?.textContent?.replace(/\s+/g, ' '))
      .toContain('Recommended: Hold the hard limit. The other option: Owner decides how to proceed.');
    expect(host.querySelector('[data-testid="goal-escalation-open-DEC-MEMO-8"]')?.getAttribute('href')).toBe('#/decisions/DEC-MEMO-8');
  });

  it('renders nothing without an escalation unless the empty case is named', () => {
    expect(render([exampleDecision()]).querySelector('[data-testid="goal-escalations"]')).toBeNull();
    TestBed.resetTestingModule();
    expect(render([], true).querySelector('[data-testid="goal-escalations-none"]')?.textContent).toContain('None.');
  });
});
