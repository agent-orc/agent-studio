import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import type { TeamRights } from '../team-rights.model';
import { TeamOverviewComponent } from './team-overview';

const rights = (values: Partial<TeamRights> = {}): TeamRights =>
  ({ endsAt: null, duration: '7-days', untilEnded: false, paused: [], ...values });

function render(inputs: Record<string, unknown>) {
  const fixture = TestBed.createComponent(TeamOverviewComponent);
  const values = { workspaces: [], workspaceId: 'team', cards: [], ready: true, owner: true, page: 'manage', ...inputs };
  for (const [name, value] of Object.entries(values)) fixture.componentRef.setInput(name, value);
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  return { fixture, line: () => root.querySelector('[data-testid="team-rights"] span')?.textContent ?? null,
    proceed: () => root.querySelector<HTMLButtonElement>('[data-testid="team-rights-continue"]') };
}

describe('TeamOverviewComponent rights line', () => {
  beforeEach(() => TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] }));

  it.each([
    [rights({ endsAt: '2099-01-03T10:40:00' }), 'Rights last until 3 January 2099, 10:40'],
    [rights({ untilEnded: true }), 'Rights last until you end them'],
    [rights({ untilEnded: true, paused: ['Quinn', 'Mara', 'Sam', 'Noa'] }), 'Rights paused for Quinn, Mara and 2 more: no completed run for 30 days'],
    [rights({ endsAt: '2020-01-03T10:40:00' }), null],
    [rights(), null],
  ])('says how long the rights last (%#)', (value, expected) => {
    expect(render({ rights: value }).line()).toBe(expected);
  });

  it('leaves the Work tab to its own notice', () => {
    expect(render({ page: 'work', rights: rights({ untilEnded: true }) }).line()).toBeNull();
  });

  it('stays out until the team has loaded', () => {
    expect(render({ ready: false, rights: rights({ untilEnded: true }) }).line()).toBeNull();
  });

  it('offers to continue paused rights to the owner on People only', () => {
    const { fixture, proceed } = render({ page: 'people', rights: rights({ untilEnded: true, paused: ['Quinn'] }) });
    let continued = 0;
    fixture.componentInstance.continueRights.subscribe(() => continued++);
    proceed()!.click();
    expect(continued).toBe(1);
    fixture.componentRef.setInput('page', 'manage');
    fixture.detectChanges();
    expect(proceed()).toBeNull();
    fixture.componentRef.setInput('page', 'people');
    fixture.componentRef.setInput('owner', false);
    fixture.detectChanges();
    expect(proceed()).toBeNull();
  });

  it('shows on People why the team stands still, with the only renewal of the page', () => {
    const { fixture, proceed } = render({ page: 'people', rights: rights({ untilEnded: true, paused: ['Quinn'] }), standstill: {
      workspaceId: 'team', workspaceName: 'Team', sinceUtc: '2026-12-23T00:00:00Z', lastCompletedAtUtc: null, lastCompletedText: 'None.',
      renewalDuration: 'until-ended', canRenew: true, cases: [{ kind: 'permission-ended', text: 'It ended.', instanceIds: ['quinn'] }] } });
    const line = () => (fixture.nativeElement as HTMLElement).querySelector('app-team-standstill');
    expect(line()?.textContent).toContain('It ended.');
    expect(proceed()).toBeNull();
    fixture.componentRef.setInput('page', 'manage');
    fixture.detectChanges();
    expect(line()).toBeNull();
  });
});
