import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { GoalDecision, GoalProblem } from '../../../models/project-goals.model';
import { exampleDecisions } from '../testing/goal-page.fixture';
import { GoalProblemsComponent } from './goal-problems';

const problems: GoalProblem[] = [
  { kind: 'escalated', ref: 'MEMO-42', title: 'Verify the backup restore on Stage', since: '2027-01-19T06:00:00Z', onIt: 'hosting-lead' },
  { kind: 'guardrail-breached', ref: 'MEMO-G2', title: 'Backups are restorable', since: '2027-01-19T07:00:00Z', onIt: null },
  { kind: 'milestone-overdue', ref: 'M2', title: 'Stage runs with verified backup', since: '2027-01-22T00:00:00Z', onIt: 'hosting-lead' },
];

describe('GoalProblemsComponent', () => {
  function render(inputs: { problems?: GoalProblem[] | null; decisions?: GoalDecision[] | null; problemsFailed?: boolean; decisionsFailed?: boolean }) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(GoalProblemsComponent);
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }

  it('puts the hard-limit escalation first, then problems, then open and recent decisions', () => {
    const { host } = render({ problems, decisions: exampleDecisions() });
    const order = [...host.querySelectorAll('[data-testid^="goal-escalation-DEC"], [data-testid^="goal-problem-"], [data-testid^="goal-decision-"]')]
      .map(node => node.getAttribute('data-testid'));
    expect(order).toEqual([
      'goal-escalation-DEC-MEMO-8',
      'goal-problem-escalated-MEMO-42', 'goal-problem-guardrail-breached-MEMO-G2', 'goal-problem-milestone-overdue-M2',
      'goal-decision-DEC-MEMO-7', 'goal-decision-DEC-MEMO-9',
    ]);
    expect(host.querySelector('[data-testid="goal-problems-summary"]')?.textContent).toContain('3 problems, 2 open decisions');
  });

  it('shows since-when and who is on each problem, with links to cards and Guardrails', () => {
    const { host } = render({ problems, decisions: [] });
    const card = host.querySelector('[data-testid="goal-problem-escalated-MEMO-42"]')!;
    expect(card.textContent).toContain('Since');
    expect(card.textContent).toContain('on it: Hosting lead');
    expect(card.querySelector('a')?.getAttribute('href')).toBe('#/tasks/MEMO-42');
    const guardrail = host.querySelector('[data-testid="goal-problem-guardrail-breached-MEMO-G2"]')!;
    expect(guardrail.textContent).toContain('on it: nobody named');
    expect(guardrail.querySelector('a')?.getAttribute('href')).toBe('#/goals/PROJ-002/MEMO-G2');
    expect(host.querySelector('[data-testid="goal-problem-milestone-overdue-M2"] a')).toBeNull();
  });

  it('describes decided records by who decided and the choice', () => {
    const { host } = render({ problems: [], decisions: exampleDecisions() });
    const decided = host.querySelector('[data-testid="goal-decision-DEC-MEMO-9"]')!.textContent!.replace(/\s+/g, ' ');
    expect(decided).toContain('Decided');
    expect(decided).toContain('Owner,');
    expect(decided).toContain('chose Keep it');
    expect(host.querySelector('[data-testid="goal-decision-DEC-MEMO-7"] a')?.getAttribute('href')).toBe('#/decisions/DEC-MEMO-7');
    expect(host.querySelector('[data-testid="goal-problems-none"]')).not.toBeNull();
  });

  it('names failed reads and offers to reload the decisions', () => {
    const { fixture, host } = render({ problemsFailed: true, decisionsFailed: true });
    expect(host.querySelector('[data-testid="goal-problems-error"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="goal-escalations"]')).toBeNull();
    const reload = vi.fn();
    fixture.componentInstance.reloadDecisions.subscribe(reload);
    host.querySelector<HTMLButtonElement>('[data-testid="goal-decisions-error"] button')!.click();
    expect(reload).toHaveBeenCalled();
  });
});
