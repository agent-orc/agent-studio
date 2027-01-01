import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { exampleGoal, exampleStatus } from '../testing/goal-page.fixture';
import { GoalMilestonesComponent } from './goal-milestones';

describe('GoalMilestonesComponent', () => {
  function setup(milestones = exampleGoal().milestones!) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(GoalMilestonesComponent);
    fixture.componentRef.setInput('milestones', milestones);
    fixture.componentRef.setInput('forecast', exampleStatus().forecast);
    fixture.componentRef.setInput('goalKey', 'MEMO-G10');
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }
  const text = (host: HTMLElement, testId: string) => host.querySelector(`[data-testid="${testId}"]`)?.textContent?.replace(/\s+/g, ' ').trim();

  it('orders milestones by due date with display state and criteria done of total', () => {
    const { host } = setup();
    expect([...host.querySelectorAll('li[data-testid^="goal-milestone-M"]')].map(node => node.getAttribute('data-testid')))
      .toEqual(['goal-milestone-M1', 'goal-milestone-M2', 'goal-milestone-M3']);
    expect(text(host, 'goal-milestones-summary')).toContain('3 milestones, 1 reached');
    expect(text(host, 'goal-milestone-state-M1')).toBe('Reached');
    expect(host.querySelector('[data-testid="goal-milestone-state-M2"]')?.getAttribute('data-tone')).toBe('info');
    expect(text(host, 'goal-milestone-state-M2')).toBe('Moved');
    expect(text(host, 'goal-milestone-criteria-M2')).toBe('1 of 3 criteria done');
    expect(text(host, 'goal-milestone-forecast-M2')).toBe('Forecast 27 Jan, after its due date');
    expect(host.querySelector('[data-testid="goal-milestone-forecast-M3"]')).toBeNull();
  });

  it('discloses criteria and moves with their reasons, one milestone at a time', async () => {
    const { fixture, host } = setup();
    const toggle = host.querySelector<HTMLButtonElement>('[data-testid="goal-milestone-toggle-M2"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(toggle.querySelector('app-disclosure-marker')).not.toBeNull();
    expect(host.querySelector('[data-testid="goal-milestone-detail-M2"]')).toBeNull();
    toggle.click();
    await fixture.whenStable();
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    const detail = host.querySelector('[data-testid="goal-milestone-detail-M2"]')!;
    expect(toggle.getAttribute('aria-controls')).toBe(detail.id);
    expect(text(host, 'goal-milestone-moves-M2')).toContain('Reason: Backup target not reachable.');
    expect(detail.textContent).toContain('A backup restore is verified');
    host.querySelector<HTMLButtonElement>('[data-testid="goal-milestone-toggle-M1"]')!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goal-milestone-detail-M2"]')).toBeNull();
    expect(text(host, 'goal-milestone-moves-M1')).toBe('Never moved.');
    host.querySelector<HTMLButtonElement>('[data-testid="goal-milestone-toggle-M1"]')!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goal-milestone-detail-M1"]')).toBeNull();
  });

  it('names an Outcome without milestones', () => {
    const { host } = setup([]);
    expect(text(host, 'goal-milestones-empty')).toBe('This goal has no milestones yet.');
  });
});
