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

  it('shows each refused answer with a link to its stored text', () => {
    const { host } = render([{ ...session('a', 'failed', 'response-schema-invalid'), refusedAnswers: [
      { id: 'one', atUtc: '2026-12-27T03:01:00Z', detail: '$.figures[0].value: number expected', url: '/answers/one' },
      { id: 'two', atUtc: '2026-12-27T03:02:00Z', detail: '$.items: list expected', url: null },
    ] }, session('b', 'failed', 'response-schema-invalid')]);
    const lines = Array.from(host.querySelectorAll('p'), line => line.textContent?.replace(/\s+/g, ' ').trim());
    expect(lines).toEqual(['03:01 The answer had the wrong format: $.figures[0].value: number expected Open answer',
      '03:02 The answer had the wrong format: $.items: list expected', 'The answer had the wrong format.']);
    expect(Array.from(host.querySelectorAll('a'), link => link.getAttribute('href'))).toEqual(['/answers/one']);
  });

  it('shows waiting sessions in a row as one line with the reason of the server', () => {
    const { host } = render([
      { ...session('a', 'waiting', 'permission-ended', ['permission-ended']), reasonText: 'The permission of this member has ended.',
        waitingSinceUtc: '2025-12-23T03:00:00Z' },
      { ...session('b', 'waiting', 'host-busy'), reasonText: 'The host is busy.' },
    ]);
    const rows = Array.from(host.querySelectorAll('li'), row => row.textContent?.replace(/\s+/g, ' ').trim());
    expect(rows[0]).toBe('No session since 23 December 2025: The permission of this member has ended.');
    expect(rows[1]).toContain('Waiting');
    expect(rows[1]).toContain('The host is busy.');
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
