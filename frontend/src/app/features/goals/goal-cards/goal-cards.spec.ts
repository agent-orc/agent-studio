import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TaskInfo } from '../../../models/task.model';
import { boardCards, goalCards } from '../goal-cards.model';
import { exampleBoard, exampleGoal } from '../testing/goal-page.fixture';
import { GoalCardsComponent } from './goal-cards';

describe('GoalCardsComponent', () => {
  function render(cards: TaskInfo[] | null, failed = false) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(GoalCardsComponent);
    fixture.componentRef.setInput('cards', cards);
    fixture.componentRef.setInput('failed', failed);
    fixture.componentRef.setInput('milestones', exampleGoal().milestones);
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }

  const keys = (group: Element | null) => [...group?.querySelectorAll('[data-testid^="goal-card-"]') ?? []].map(row => row.getAttribute('data-testid'));

  it('shows the cards under their milestone, then No milestone, with key, title, lane and time in lane', () => {
    const { host } = render(goalCards(boardCards(exampleBoard()), 'MEMO-G10'));
    const groups = [...host.querySelectorAll('[data-testid^="goal-cards-group-"]')].map(group => group.getAttribute('data-testid'));
    expect(groups).toEqual(['goal-cards-group-M1', 'goal-cards-group-M2', 'goal-cards-group-M3', 'goal-cards-group-none']);
    expect(keys(host.querySelector('[data-testid="goal-cards-group-M2"]'))).toEqual(['goal-card-MEMO-42', 'goal-card-MEMO-44']);
    expect(keys(host.querySelector('[data-testid="goal-cards-group-none"]'))).toEqual(['goal-card-MEMO-39']);
    expect(host.querySelector('[data-testid="goal-cards-group-M3"]')?.textContent).toContain('No cards yet.');
    expect(host.querySelector('[data-testid="goal-cards-group-none"] h3')?.textContent?.trim()).toBe('No milestone');
    const row = host.querySelector('[data-testid="goal-card-MEMO-42"]')!;
    expect(row.textContent).toContain('Verify the backup restore on Stage');
    expect(row.textContent).toContain('Escalated');
    expect(row.querySelector('[data-lane-tone]')?.getAttribute('data-lane-tone')).toBe('escalated');
    expect(row.querySelector('.cards__age')?.textContent?.trim()).toMatch(/^\d+ (min|h|d)$/);
    expect(host.querySelector('[data-testid="goal-cards-summary"]')?.textContent).toContain('4 cards');
  });

  it('links each row to its card by the public card key', () => {
    const { host } = render(goalCards(boardCards(exampleBoard()), 'MEMO-G10'));
    expect(host.querySelector('[data-testid="goal-card-MEMO-44"]')?.getAttribute('href')).toBe('#/tasks/MEMO-44');
  });

  it('names an empty goal and a failed read with a reload', () => {
    expect(render([]).host.querySelector('[data-testid="goal-cards-empty"]')).not.toBeNull();
    TestBed.resetTestingModule();
    const { fixture, host } = render(null, true);
    const reload = vi.fn();
    fixture.componentInstance.reload.subscribe(reload);
    host.querySelector<HTMLButtonElement>('[data-testid="goal-cards-error"] button')!.click();
    expect(reload).toHaveBeenCalled();
  });
});
