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
  function render(initial = plan(14_000), revised = plan(5000)) {
    const start = vi.fn().mockResolvedValueOnce({ kind: 'over-limit', plan: revised }).mockResolvedValue({ kind: 'done' });
    const project = signal('first');
    const board = {
      plan: async (scope: RoundScope) => scope === 'all' ? { kind: 'done', value: initial } : { kind: 'nothing' },
      start, run: signal(null),
    };
    TestBed.configureTestingModule({ providers: [
      { provide: RoundBoardService, useValue: board }, { provide: MorningRoundService, useValue: { project } },
    ] });
    const fixture = TestBed.createComponent(RoundRunComponent);
    fixture.componentRef.setInput('seats', [seat]);
    fixture.detectChanges();
    const element = (id: string) => fixture.nativeElement.querySelector(`[data-testid="round-run${id}"]`) as HTMLElement;
    const press = async (id: string) => {
      element(id).click();
      await fixture.whenStable();
    };
    return { fixture, element, press, project, start };
  }

  it('shows the individual estimate and describes the shortfall before confirming a mixed plan', async () => {
    const { element, press, start } = render({
      instanceIds: ['m1', 'm2'], estimatedTokens: 37_500, tokensLeft: 52_000, requiresConfirmation: true,
      memberBudgets: [
        { instanceId: 'm1', roleId: 'chief-of-staff', tokensLeft: 35_000, estimatedTokens: 17_000 },
        { instanceId: 'm2', roleId: 'quality-lead', tokensLeft: 17_000, estimatedTokens: 20_500 },
      ],
    });
    await press('');
    const balance = element('-balance-all-m2');
    expect(element('-all').textContent).toContain('About 37,500 tokens in total');
    expect(balance.textContent).toContain('needs 3,500 more');
    expect(Array.from(balance.querySelectorAll('td'), cell => cell.textContent)).toEqual(['20,500', '17,000']);
    expect(element('-confirm-all').getAttribute('aria-describedby')).toBe(balance.closest('table')?.id);
    expect(start).not.toHaveBeenCalled();
  });

  it('updates the balance in place after a refusal and confirms only the names shown', async () => {
    const { element, press, start } = render();
    await press('');
    const balance = element('-balance-all-m1');
    expect(balance.textContent).toContain('14,000');
    await press('-start-all');
    expect(start).toHaveBeenCalledWith('all', null);
    expect(element('-balance-all-m1')).toBe(balance);
    expect(balance.textContent).toContain('Casey needs 8,500 more');
    balance.click();
    expect(start).toHaveBeenCalledTimes(1);
    await press('-confirm-all');
    expect(start).toHaveBeenLastCalledWith('all', ['m1']);
    expect(element('-all')).toBeNull();
  });

  it('moves each existing balance with its member when the revised plan changes the order', async () => {
    const other = { instanceId: 'm2', roleId: ROUND_ROLES[2].id, tokensLeft: 21_000 };
    const initial = plan(14_000);
    const revised = plan(5000);
    const { element, press } = render(
      { ...initial, instanceIds: ['m1', 'm2'], memberBudgets: [...initial.memberBudgets, other], estimatedTokens: 27_000, tokensLeft: 35_000 },
      { ...revised, instanceIds: ['m2', 'm1'], memberBudgets: [other, ...revised.memberBudgets], estimatedTokens: 27_000, tokensLeft: 26_000 },
    );
    await press('');
    const first = element('-balance-all-m1');
    const second = element('-balance-all-m2');
    expect(first.nextElementSibling).toBe(second);
    await press('-start-all');
    expect(element('-balance-all-m2')).toBe(second);
    expect(second.nextElementSibling).toBe(first);
    expect(first.textContent).toContain('Casey needs 8,500 more');
  });

  it('does not show a new occupant as the writer of an earlier plan', async () => {
    const { fixture, element, press, project } = render();
    await press('');
    const balance = element('-balance-all-m1');
    fixture.componentRef.setInput('seats', [{ ...seat, member: { state: 'ready', value: { id: 'm2', name: 'Alex' } } }]);
    await fixture.whenStable();
    expect(element('-balance-all-m1')).toBe(balance);
    expect(balance.textContent).toContain(role.title);
    expect(element('-all').textContent).not.toContain('Alex');
    project.set('second');
    await fixture.whenStable();
    expect(element('-all')).toBeNull();
  });
});
