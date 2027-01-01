import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { GoalView } from '../goals-view/goals.model';
import { GoalCardComponent } from './goal-card';

const outcome: GoalView = {
  key: 'AGT-G9', type: 'outcome', title: 'Goals are visible', state: 'achieved', owner: 'product-manager', responsible: { name: 'Pat', filled: true },
  contributors: ['design-lead', 'quality-lead'], measure: 'The Goals page ships', targetDate: '2027-01-31', health: null,
  heldAs: 'AGT-G10', check: null, threshold: null, consequence: null, reviewDate: null, rank: null, hardLimit: false,
  continuesOutcome: null, history: [], lastStateChange: null, documents: [], path: 'docs/goals/AGT-G9.json', revision: 'r1',
};

describe('GoalCardComponent', () => {
  it('renders an Outcome with its measure, target, held-as key and no rank or state change', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(GoalCardComponent);
    fixture.componentRef.setInput('goal', outcome);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const text = (id: string) => host.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();
    expect(host.querySelector('[data-testid="goal-rank"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-hard-limit"]')).toBeNull();
    expect(text('goal-state-AGT-G9')).toContain('Achieved');
    expect(text('goal-measure')).toBe('The Goals page ships');
    expect(text('goal-target-date')).toBe('2027-01-31');
    expect(text('goal-held-as')).toBe('AGT-G10');
    expect(text('goal-contributors')).toBe('Design lead, Quality lead');
    expect(text('goal-last-change')).toBe('No state change yet');
  });
});
