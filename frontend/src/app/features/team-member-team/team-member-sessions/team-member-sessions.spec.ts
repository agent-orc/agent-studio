import { TestBed } from '@angular/core/testing';
import type { TeamMemberSheetSession } from '../team-member-team-view/team-member-team.model';
import { TeamMemberSessionsComponent } from './team-member-sessions';

const session = (key: string, state: string, reason: string | null = null, codes: string[] = []): TeamMemberSheetSession => ({
  key, state, reason, wakeCause: 'base-rhythm', createdAtUtc: '2026-12-27T03:00:00Z', lastNoCallAtUtc: null,
  noCalls: codes.map((code, index) => ({ atUtc: `2026-12-27T03:0${index + 1}:00Z`, reason: code })),
});

function render(sessions: TeamMemberSheetSession[]) {
  const fixture = TestBed.createComponent(TeamMemberSessionsComponent);
  fixture.componentRef.setInput('sessions', sessions);
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement };
}

describe('TeamMemberSessionsComponent', () => {
  it('shows nothing without sessions', () => {
    expect(render([]).host.querySelector('section')).toBeNull();
  });

  it.each([['admitted', 'neutral'], ['waiting', 'neutral'], ['claimed', 'running'], ['completed', 'success'],
    ['failed', 'warning'], ['later-state', 'neutral']])('shows %s with the %s tone', (state, tone) => {
    expect(render([session('a', state)]).host.querySelector('[data-tone]')?.getAttribute('data-tone')).toBe(tone);
  });

  it('shows the end reason and each skip reason, and a shared reason once', () => {
    const { host } = render([
      session('a', 'failed', 'runner-lease-unclaimed', ['member-not-onboarded', 'no-model-route']),
      session('b', 'failed', 'goal-lead-changed', ['goal-lead-changed']),
    ]);
    const texts = Array.from(host.querySelectorAll('li'), row =>
      Array.from(row.querySelectorAll('p'), line => line.textContent?.trim()));
    expect(texts).toEqual([
      ['No host took this session within 30 minutes.', '03:01 The hiring of this member is not finished.',
        '03:02 The host offers no model that this member may use.'],
      ['03:01 The goal has a new lead.'],
    ]);
  });

  it('keeps a row when a refresh adds a newer session', () => {
    const { fixture, host } = render([session('a', 'admitted')]);
    const row = host.querySelector('li');
    fixture.componentRef.setInput('sessions', [session('b', 'admitted'), session('a', 'claimed')]);
    fixture.detectChanges();
    expect(host.querySelectorAll('li')[1]).toBe(row);
    expect(row?.textContent).toContain('Claimed');
  });
});
