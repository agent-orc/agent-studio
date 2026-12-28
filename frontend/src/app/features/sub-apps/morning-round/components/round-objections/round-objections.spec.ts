import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { RoundPageObjection } from '../../models/round-page';
import { ROUND_ROLES } from '../../models/round-role';
import type { RoundStop } from '../../models/round-seat';
import { RoundObjectionsComponent } from './round-objections';

const NAMES: Readonly<Record<string, string>> = { 'quality-lead': 'Jordan', 'review-lead': 'Riley' };
const STOPS: readonly RoundStop[] = ROUND_ROLES.map(role => ({
  seat: { role, figure: { state: 'loading' }, member: NAMES[role.id]
    ? { state: 'ready', value: { id: role.id, name: NAMES[role.id], line: null, portraitUrl: null, report: { state: 'loading' } } } : { state: 'failed' } },
  href: '', current: false, open: 0,
}));
const context = { project: { id: 'PROJ-001', name: 'One', shortCode: 'ONE', workspaceId: 'ws', workspaceName: 'Main', segment: 'one' }, memberId: 'I3', cards: [] };
const JORDAN: RoundPageObjection = { roleId: 'quality-lead', instanceId: 'I4', text: 'The proof is missing.', sources: [{ kind: 'card', ref: 'ONE-9' }] };
const RILEY: RoundPageObjection = { roleId: 'review-lead', instanceId: 'I5', text: 'The wait is not named.', sources: [{ kind: 'card', ref: 'ONE-7' }] };

function render(objections: readonly RoundPageObjection[]) {
  const fixture = TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] }).createComponent(RoundObjectionsComponent);
  const show = (next: readonly RoundPageObjection[]) => {
    fixture.componentRef.setInput('objections', next);
    fixture.detectChanges();
  };
  fixture.componentRef.setInput('stops', STOPS);
  fixture.componentRef.setInput('context', context);
  show(objections);
  const host = fixture.nativeElement as HTMLElement;
  return { show, title: () => host.querySelector('h2')!.textContent, rows: () => [...host.querySelectorAll<HTMLElement>('[data-testid="morning-round-objection"]')] };
}

describe('RoundObjectionsComponent', () => {
  it('names the author and shows the words with their source and no mark', () => {
    const { title, rows } = render([JORDAN]);
    expect(title()).toBe('Objection');
    expect(rows()).toHaveLength(1);
    expect(rows()[0].textContent).toContain('Jordan, Quality lead');
    expect(rows()[0].textContent).toContain('The proof is missing.');
    expect(rows()[0].querySelector('a')!.textContent).toBe('ONE-9');
    expect(rows()[0].querySelector('[data-testid="morning-round-mark"]')).toBeNull();
  });

  it('keeps the row of a member when another objection arrives before it', () => {
    const { show, title, rows } = render([JORDAN]);
    const [jordan] = rows();
    show([RILEY, { ...JORDAN }]);
    expect(title()).toBe('Objections');
    expect(rows()[0].textContent).toContain('Riley, Review');
    expect(rows()[1]).toBe(jordan);
  });

  it('names the role while the team could not be read', () => {
    const { rows } = render([{ ...JORDAN, roleId: 'cost-controller' }]);
    expect(rows()[0].querySelector('.objection__who')!.textContent).toBe('Cost controller');
  });
});
