import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { TeamStandstill } from '../../models/team-standstill.model';
import { sessionSecurityInterceptor } from '../../services/session-security.interceptor';
import { TeamStandstillComponent } from './team-standstill';

const ended = { kind: 'permission-ended', text: 'The permission of 2 members ended on 23 December.', instanceIds: ['quinn', 'mara'] } as const;
const failed = { kind: 'sessions-failed', text: 'The last three sessions of Quinn failed: The text for the session was too long.',
  instanceIds: ['quinn'] } as const;
const RENEW = '/api/workspaces/ws/team-members/renew-grants';

function render(values: Partial<TeamStandstill> = {}, inputs: Record<string, unknown> = {}) {
  TestBed.configureTestingModule({ providers: [provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(TeamStandstillComponent);
  fixture.componentRef.setInput('standstill', { workspaceId: 'ws', workspaceName: 'Studio', cases: [ended], sinceUtc: '2026-12-23T00:00:00Z',
    lastCompletedAtUtc: null, lastCompletedText: 'No session was completed so far.', renewalDuration: '7-days', canRenew: true, ...values });
  for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
  let renewed = 0;
  fixture.componentInstance.renewed.subscribe(() => renewed++);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const settle = async () => { await new Promise(resolve => setTimeout(resolve)); fixture.detectChanges(); };
  return { fixture, host, settle, http: TestBed.inject(HttpTestingController), renewed: () => renewed,
    find: (id: string) => host.querySelector<HTMLElement>(`[data-testid="team-standstill-${id}"]`) };
}

describe('TeamStandstillComponent', () => {
  it('shows each sentence on its own line and one renewal for a permission case', () => {
    const { host, find } = render({ cases: [ended, failed] });
    expect(Array.from(host.querySelectorAll('.lines p'), line => line.textContent)).toEqual([ended.text, failed.text, 'No session was completed so far.']);
    expect(find('renew')?.textContent?.trim()).toBe('Renew for 7 days');
    expect(find('link')).toBeNull();
  });

  it('keeps the line of a case when a refresh changes its members and its sentence', () => {
    const { fixture, host, find } = render({ cases: [ended, failed] });
    const line = find('case');
    fixture.componentRef.setInput('standstill', { ...fixture.componentInstance.standstill(),
      cases: [{ ...ended, text: 'The permission of 3 members ended on 23 December.', instanceIds: ['quinn', 'mara', 'noa'] }, failed] });
    fixture.detectChanges();
    expect(find('case')).toBe(line);
    expect(line?.textContent).toBe('The permission of 3 members ended on 23 December.');
    expect(host.querySelectorAll('[data-testid="team-standstill-case"]')).toHaveLength(2);
  });

  it('names the duration the server would grant', () => {
    expect(render({ renewalDuration: '90-days' }).find('renew')?.textContent?.trim()).toBe('Renew for 90 days');
  });

  it('tells a person without the right who can renew', () => {
    const { find } = render({ canRenew: false });
    expect(find('renew')).toBeNull();
    expect(find('refusal')?.textContent).toBe('Only the owner can renew the permission.');
  });

  it('leads to the member when only sessions fail, and says nothing about renewing', () => {
    const { find } = render({ cases: [failed], canRenew: false });
    expect(find('renew')).toBeNull();
    expect(find('refusal')).toBeNull();
    expect(find('link')?.textContent).toBe('Open the member');
    expect(find('link')?.getAttribute('href')).toContain('/workspace/team/quinn?workspace=ws');
  });

  it.each([[false, 'Open the Team view'], [true, undefined]])('leads to the team for several failing members (on the Team page: %s)', (onTeamPage, label) => {
    const { find } = render({ cases: [{ ...failed, instanceIds: ['quinn', 'mara'] }] }, { onTeamPage });
    expect(find('link')?.textContent).toBe(label);
    // The tiles of the members are on People, not on the Work tab the page opens with.
    if (label) expect(find('link')?.getAttribute('href')).toContain('/workspace/team?tab=people&workspace=ws');
  });

  it('asks for the second factor when the server does and reports the renewal once', async () => {
    const { host, find, http, settle, renewed } = render();
    find('renew')!.click();
    http.expectOne(RENEW).flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(find('renew')).toBeNull();
    expect(host.querySelector('[role="alert"]')).toBeNull();
    const code = host.querySelector<HTMLInputElement>('app-owner-step-up input')!;
    code.value = '123456';
    code.dispatchEvent(new Event('input'));
    await settle();
    host.querySelector<HTMLButtonElement>('app-owner-step-up .btn--primary')!.click();
    expect(host.querySelector('[data-testid="step-up-action"]')?.textContent).toBe('You confirm: renew the team permission of Studio.');
    const factor = http.expectOne(request => request.url.endsWith('/auth/step-up'));
    expect(factor.request.body.purpose).toEqual({ action: 'team-grants.renew', method: 'POST', path: RENEW, query: '', body: '{}' });
    factor.flush(null);
    await settle();
    http.expectOne(RENEW).flush({ grants: [], skipped: [{ instanceId: 'mara', displayName: 'Mara' }] });
    await settle();
    expect(renewed()).toBe(1);
    expect(host.querySelector('app-owner-step-up')).toBeNull();
    expect(host.textContent).toContain('Mara has no access identity.');
  });

  it('keeps the sentences and shows the error of the server when the renewal fails', async () => {
    const { host, find, http, settle, renewed } = render();
    find('renew')!.click();
    http.expectOne(RENEW).flush({ error: 'busy', message: 'The access store is locked.' }, { status: 409, statusText: 'Conflict' });
    await settle();
    expect(host.querySelector('[role="alert"]')?.textContent).toBe('The access store is locked.');
    expect(find('case')).not.toBeNull();
    expect(find('renew')).not.toBeNull();
    expect(renewed()).toBe(0);
  });
});
