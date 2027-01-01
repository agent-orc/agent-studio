import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { RoundSettings } from '../../../../../../models/morning-round-settings.model';
import { ROUND_ROLES } from '../../../models/round-role';
import type { SetupPart } from '../../models/setup-part';
import type { SetupPerson } from '../../models/setup-person';
import { RoundSetupService } from '../../services/round-setup.service';
import { RoundScheduleComponent } from './round-schedule';

describe('RoundScheduleComponent', () => {
  it('keeps the row of a member through a balance refresh, rename and reorder', async () => {
    const people = signal<SetupPerson[]>(ROUND_ROLES.slice(0, 2).map((role, i) => ({
      role, memberId: role.id, name: i ? 'Casey' : 'Rowan', picture: '',
    })));
    const memberBudgets = people().map(person => ({ instanceId: person.memberId!, roleId: person.role.id, tokensLeft: 52_000 }));
    const current: RoundSettings = { enabled: false, start: '07:00', days: 'working', nextRunUtc: null, memberBudgets };
    const settings = signal<SetupPart<RoundSettings>>({ state: 'ready', value: current });
    const service = { people, settings, scheduleFailure: signal(null), label: (id: string) => id };
    TestBed.configureTestingModule({ providers: [{ provide: RoundSetupService, useValue: service }] });
    const fixture = TestBed.createComponent(RoundScheduleComponent);
    await fixture.whenStable();
    const rows = () => fixture.nativeElement.querySelectorAll('[data-testid="round-setup-tokens"] div');
    const row = rows()[1];
    expect(row.textContent).toContain('Casey');
    people.update(list => [list[0], { ...list[1], name: 'Robin' }]);
    settings.set({ state: 'ready', value: { ...current, memberBudgets: [{ ...memberBudgets[1], tokensLeft: 0 }, memberBudgets[0]] } });
    await fixture.whenStable();
    expect(rows()[0]).toBe(row);
    expect(row.textContent.trim()).toBe('Robin 0');
    settings.set({ state: 'ready', value: { ...current, memberBudgets: [] } });
    await fixture.whenStable();
    expect(rows()).toHaveLength(0);
    expect(fixture.nativeElement.textContent).toContain('No member budgets available.');
  });
});
