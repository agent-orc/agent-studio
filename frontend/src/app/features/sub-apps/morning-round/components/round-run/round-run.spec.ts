import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import type { RoundPlan, RoundScope } from '../../models/round-plan';
import { ROUND_ROLES } from '../../models/round-role';
import type { RoundSeat } from '../../models/round-seat';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundBoardService } from '../../services/round-board.service';
import { RoundRunComponent } from './round-run';

const role = ROUND_ROLES[1];
const seat: RoundSeat = {
  role, figure: { state: 'loading' },
  member: { state: 'ready', value: { id: 'm1', name: 'Casey', line: null, portraitUrl: null, report: { state: 'loading' } } },
};

function plan(left: number): RoundPlan {
  return {
    instanceIds: ['m1'], estimatedTokens: 13_500, tokensLeft: left, requiresConfirmation: left < 13_500,
    memberBudgets: [{ instanceId: 'm1', roleId: role.id, tokensLeft: left }],
  };
}

describe('RoundRunComponent', () => {
  function render() {
    const start = vi.fn().mockResolvedValueOnce({ kind: 'over-limit', plan: plan(5000) }).mockResolvedValue({ kind: 'done' });
    const project = signal('first');
    const board = {
      plan: async (scope: RoundScope) => scope === 'all' ? { kind: 'done', value: plan(14_000) } : { kind: 'nothing' },
      start, run: signal(null),
    };
    TestBed.configureTestingModule({ providers: [
      { provide: RoundBoardService, useValue: board }, { provide: MorningRoundService, useValue: { project } },
    ] });
    const fixture = TestBed.createComponent(RoundRunComponent);
    fixture.componentRef.setInput('seats', [seat]);
    fixture.detectChanges();
    const button = (id: string) => fixture.nativeElement.querySelector(`[data-testid="round-run${id}"]`) as HTMLButtonElement;
    const press = async (id: string) => {
      button(id).click();
      await fixture.whenStable();
    };
    return { fixture, button, press, project, start };
  }

  it('updates the balance in place after a refusal and confirms only the names shown', async () => {
    const { button, press, start } = render();
    await press('');
    const all = button('-all');
    const balance = all.querySelector('.balance');
    expect(balance?.textContent).toContain('14,000');
    await press('-all');
    expect(start).toHaveBeenCalledWith('all', null);
    expect(button('-all').querySelector('.balance')).toBe(balance);
    expect(balance?.textContent).toContain('Casey needs 8,500 more');
    expect(all.textContent).toContain('Confirm this run');
    await press('-all');
    expect(start).toHaveBeenLastCalledWith('all', ['m1']);
    expect(button('-all')).toBeNull();
  });

  it('does not show a new occupant as the writer of an earlier plan', async () => {
    const { fixture, button, press, project } = render();
    await press('');
    fixture.componentRef.setInput('seats', [{ ...seat, member: { state: 'ready', value: { id: 'm2', name: 'Alex' } } }]);
    await fixture.whenStable();
    expect(button('-all').textContent).toContain(role.title);
    expect(button('-all').textContent).not.toContain('Alex');
    project.set('second');
    await fixture.whenStable();
    expect(button('-all')).toBeNull();
  });
});
