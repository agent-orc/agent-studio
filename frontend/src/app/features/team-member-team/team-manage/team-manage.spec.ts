import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { AuthService } from '../../../services/auth.service';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { ReadStatus } from '../../../utils/first-load';
import type { TeamRightsDuration } from '../../../models/team-standstill.model';
import type { TeamRights } from '../team-rights.model';
import { TeamManageComponent, type TeamManageAction, type TeamManageTarget } from './team-manage';

const workspace = { id: 'ws', displayName: 'Studio', projects: [
  { id: 'agt', displayName: 'Agent Studio', archived: false },
  { id: 'web', displayName: 'Website', archived: false },
  { id: 'old', displayName: 'Archive', archived: true },
] } as unknown as RegistryWorkspaceListItem;

const rights = (values: Partial<TeamRights> = {}): TeamRights =>
  ({ endsAt: '2099-01-03T10:40:00', duration: '7-days', untilEnded: false, paused: [], ...values });

function render(owner: boolean) {
  TestBed.configureTestingModule({ providers: [
    provideHttpClient(), provideHttpClientTesting(),
    { provide: AuthService, useValue: { status: () => ({ user: { role: owner ? 'owner' : 'member' } }) } },
    { provide: StudioTabStateService, useValue: {} },
  ] });
  const fixture = TestBed.createComponent(TeamManageComponent);
  const read = new ReadStatus(() => undefined);
  read.succeed();
  const inputs = { workspace, read, owner, ready: true, memberCount: 8, roleCount: 30,
    rights: rights(), totals: { used: 29135, allocated: 495000, pool: 6000000 } };
  for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
  const opened: TeamManageTarget[] = [];
  const run: TeamManageAction[] = [];
  fixture.componentInstance.openView.subscribe(target => opened.push(target));
  fixture.componentInstance.run.subscribe(action => run.push(action));
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne('/api/workspaces/ws/skills').flush(Array.from({ length: 41 }, () => ({})));
  http.expectOne('/api/workspaces/ws/team-members/issues').flush([
    { id: 'daily-1', kind: 'daily', masthead: 'Daily', periodStart: '2026-12-26' },
    { id: 'weekly-1', kind: 'weekly', masthead: 'A quiet week', publishedAtUtc: '2099-12-20T08:00:00Z', periodStart: '2026-12-14' },
  ]);
  http.expectOne('/api/versions/history/team/ws').flush({ current: 'b', entries: [
    { version: 'b', number: 2, atUtc: '2020-12-21T12:00:00Z', change: null }] });
  const root: HTMLElement = fixture.nativeElement;
  const text = (id: string) => [...root.querySelectorAll(`[data-testid="${id}"] .text > *`)]
    .map(part => part.textContent?.replace(/\s+/g, ' ').trim()).join(' ');
  const press = (id: string, label: string) => {
    [...root.querySelectorAll<HTMLButtonElement>(`[data-testid="${id}"] button`)]
      .find(button => button.textContent?.trim() === label)!.click();
    fixture.detectChanges();
  };
  return { fixture, http, root, text, press, opened, run };
}

describe('TeamManageComponent', () => {
  it('explains each setting and opens the page behind each button', () => {
    const { fixture, http, root, text, press, opened } = render(true);
    http.expectOne('/api/workspaces/ws/team-templates/list').flush({ templates: [{}, {}], places: [] });
    fixture.detectChanges();

    expect(text('manage-permission-row')).toBe('Team permission Ends on 3 January, 10:40. Without it no member starts.');
    expect(text('manage-workspace-row')).toBe('Team of the workspace 8 members, last changed on 21 December 2020');
    expect(text('manage-catalogue-row')).toContain('30 roles, 2 templates, 41 skills');
    expect(text('manage-issue-row')).toContain('A quiet week, 20 December');
    expect(text('manage-budget-row')).toContain('29,135 of 6,000,000 used, 495,000 allocated to members');

    const select = root.querySelector<HTMLSelectElement>('[data-testid="manage-project"]')!;
    expect([...select.options].map(option => option.value)).toEqual(['agt', 'web']);
    select.value = 'web';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    for (const [row, label] of [['workspace', 'Edit'], ['workspace', 'Evaluate'], ['project', 'Edit'], ['project', 'Evaluate'],
      ['project', 'Dispatch review'], ['catalogue', 'Roles'], ['catalogue', 'Templates'], ['catalogue', 'Skills'],
      ['installation', 'Open'], ['issue', 'Open'], ['limits', 'Open']]) press(`manage-${row}-row`, label);
    expect(opened).toEqual([{ page: 'editor' }, { page: 'evaluation' }, { page: 'editor:web' }, { page: 'evaluation:web' },
      { page: 'dispatch:web' }, { page: 'roles' }, { page: 'catalog' }, { page: 'skills' }, { page: 'installation' },
      { page: 'magazine', issueId: 'weekly-1' }, { page: 'line-guardian' }]);
  });

  it('states the token sums only from an answer (AGT-5403)', () => {
    const { fixture, root, text } = render(false);
    const read = new ReadStatus(() => undefined);
    fixture.componentRef.setInput('read', read);
    fixture.componentRef.setInput('ready', false);
    fixture.componentRef.setInput('totals', { used: 0, allocated: 0, pool: 0 });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="manage-budget-row"] [data-testid="first-load-skeleton"]')).not.toBeNull();
    expect(text('manage-budget-row')).not.toMatch(/\d/);
    read.fail();
    fixture.detectChanges();
    expect(text('manage-budget-row')).toContain('Not available');
    expect(text('manage-budget-row')).not.toMatch(/\d/);
  });

  it('opens assignments and monthly reviews below their own row', () => {
    const { http, root, press } = render(true);
    press('manage-monthly-row', 'Open');
    http.expectOne('/api/workspaces/ws/team-members/reviews').flush([]);
    expect(root.querySelector('[data-testid="manage-monthly-row"] app-team-monthly-reviews')).not.toBeNull();
    press('manage-assignments-row', 'Open');
    http.expectOne('/api/team-members/installation/assignments').flush({ roles: [], assignments: [], model: '', thinking: '' });
    expect(root.querySelector('[data-testid="manage-assignments-row"] .assignments')).not.toBeNull();
    press('manage-assignments-row', 'Close');
    expect(root.querySelector('.assignments')).toBeNull();
  });

  it('hides the owner rows and owner buttons from everyone else', () => {
    const { http, root } = render(false);
    http.expectNone('/api/workspaces/ws/team-templates/list');
    for (const row of ['installation', 'assignments', 'monthly']) {
      expect(root.querySelector(`[data-testid="manage-${row}-row"]`)).toBeNull();
    }
    const labels = [...root.querySelectorAll('button')].map(button => button.textContent?.trim());
    expect(labels).toEqual(['Renew for 7 days', 'Stop all members', 'Dispatch review', 'Roles', 'Templates', 'Skills', 'Open', 'Open']);
  });

  it('names a permission that has ended or was never given', () => {
    const { fixture, text } = render(false);
    fixture.componentRef.setInput('rights', rights({ endsAt: '2020-01-03T10:40:00' }));
    fixture.detectChanges();
    expect(text('manage-permission-row')).toContain('Ended on 3 January, 10:40.');
    fixture.componentRef.setInput('rights', rights({ endsAt: null }));
    fixture.detectChanges();
    expect(text('manage-permission-row')).toContain('No member has a permission yet.');
  });

  it('names rights without an end date and offers to continue paused ones', () => {
    const { fixture, root, text, press, run } = render(true);
    fixture.componentRef.setInput('rights', rights({ endsAt: null, duration: 'until-ended', untilEnded: true }));
    fixture.detectChanges();
    expect(text('manage-permission-row')).toBe('Team permission Lasts until you end it. A member without a completed run for 30 days pauses.');
    expect(root.querySelector('[data-testid="team-renew"]')!.textContent?.trim()).toBe('Renew now');
    fixture.componentRef.setInput('rights', rights({ endsAt: null, duration: 'until-ended', untilEnded: true, paused: ['Quinn', 'Mara'] }));
    fixture.detectChanges();
    expect(text('manage-permission-row')).toContain('Paused for Quinn and Mara: no completed run for 30 days.');
    press('manage-permission-row', 'Continue');
    expect(run).toEqual(['renew']);
  });

  it('emits a chosen duration and again after the second factor', () => {
    const { fixture, root } = render(true);
    const chosen: TeamRightsDuration[] = [];
    fixture.componentInstance.durationChosen.subscribe(value => chosen.push(value));
    const select = root.querySelector<HTMLSelectElement>('[data-testid="team-rights-duration"]')!;
    expect([...select.options].map(option => option.textContent?.trim())).toEqual(['7 days', '30 days', '90 days', 'Until I end them']);
    expect(select.value).toBe('7-days');
    select.value = '90-days';
    select.dispatchEvent(new Event('change'));
    fixture.componentRef.setInput('chosenDuration', '90-days');
    fixture.componentRef.setInput('verifying', { row: 'duration', target: { action: 'team-grants.duration', method: 'PUT',
      url: '/api/workspaces/ws/team-members/grant-duration', body: { duration: '90-days' },
      sentence: 'You confirm: set how long the team permission of Studio lasts: 90 days.' } });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="step-up-action"]')?.textContent)
      .toBe('You confirm: set how long the team permission of Studio lasts: 90 days.');
    fixture.debugElement.query(node => node.name === 'app-owner-step-up').triggerEventHandler('verified');
    expect(chosen).toEqual(['90-days', '90-days']);
    // A refused or abandoned choice shows the saved duration again.
    fixture.componentRef.setInput('chosenDuration', null);
    fixture.detectChanges();
    expect(select.value).toBe('7-days');
  });

  it('names a skipped member with a link to the member page, only for its own workspace', () => {
    const { fixture, root } = render(true);
    const lines = () => [...root.querySelectorAll('[data-testid="team-grant-renewal"] p')]
      .map(line => line.textContent!.replace(/\s+/g, ' ').trim());
    // Local time without a zone, so the expected clock time holds in every time zone.
    const expiresAt = '2027-01-03T10:40:00';
    const renewal = { workspaceId: 'ws', grants: [{ principalId: 'a', expiresAt }, { principalId: 'b', expiresAt }],
      skipped: [{ instanceId: 'prs_cost', displayName: 'Quinn', roleTitle: 'Cost controller', reason: 'team-member-principal-not-found' }] };
    expect(lines()).toEqual([]);
    fixture.componentRef.setInput('renewal', renewal);
    fixture.detectChanges();
    expect(lines()).toEqual([
      'Renewed for 2 members until 3 January, 10:40.',
      'Quinn (Cost controller) has no access identity. Deactivate and activate this member.',
    ]);
    const link = root.querySelector('[data-testid="team-grant-renewal"] a')!;
    expect(link.textContent).toBe('Quinn');
    expect(link.getAttribute('href')).toBe('#/workspace/team/prs_cost?workspace=ws');

    fixture.componentRef.setInput('renewal', { ...renewal, grants: renewal.grants.slice(1), skipped: [] });
    fixture.detectChanges();
    expect(lines()).toEqual(['Renewed for 1 member until 3 January, 10:40.']);
    // Rights without an end date have only an idle deadline, which is not an end.
    fixture.componentRef.setInput('renewal', { ...renewal, skipped: [], grants: renewal.grants.map(grant => ({ ...grant, untilEnded: true })) });
    fixture.detectChanges();
    expect(lines()).toEqual(['Renewed for 2 members.']);
    fixture.componentRef.setInput('renewal', { ...renewal, workspaceId: 'other' });
    fixture.detectChanges();
    expect(lines()).toEqual([]);
  });

  it('shows the code field only in the row whose action needs it', () => {
    const { fixture, root, press, run } = render(true);
    expect(root.querySelector('app-owner-step-up')).toBeNull();
    press('manage-permission-row', 'Renew for 7 days');
    fixture.componentRef.setInput('verifying', { row: 'renew', target: { action: 'team-grants.renew', method: 'POST',
      url: '/api/workspaces/ws/team-members/renew-grants', body: {}, sentence: 'You confirm: renew the team permission of Studio.' } });
    fixture.detectChanges();
    expect(root.querySelectorAll('app-owner-step-up')).toHaveLength(1);
    expect(root.querySelector('[data-testid="manage-permission-row"] app-owner-step-up')).not.toBeNull();
    expect(root.querySelector('[data-testid="manage-permission-row"] [data-testid="step-up-action"]')?.textContent)
      .toBe('You confirm: renew the team permission of Studio.');
    expect(run).toEqual(['renew']);
  });
});
