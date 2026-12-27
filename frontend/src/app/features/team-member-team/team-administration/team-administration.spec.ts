import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TeamAdministrationComponent } from './team-administration';

describe('TeamAdministrationComponent', () => {
  const url = '/api/workspaces/ws-one/team-members/renew-grants';
  // Local time without a zone, so the expected clock time holds in every time zone.
  const expiresAt = new Date(2027, 0, 3, 10, 40).toISOString();

  function setup() {
    const fixture = TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] })
      .createComponent(TeamAdministrationComponent);
    fixture.componentRef.setInput('workspaceId', 'ws-one');
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const status = () => root.querySelector('[data-testid="team-grant-renewal"]')!;
    const texts = () => [...status().querySelectorAll('p')].map(line => line.textContent!.replace(/\s+/g, ' ').trim());
    const button = (name: string) => [...root.querySelectorAll('button')].find(item => item.textContent!.includes(name))!;
    const settle = async () => { await fixture.whenStable(); fixture.detectChanges(); };
    return { fixture, status, texts, button, settle, http: TestBed.inject(HttpTestingController) };
  }

  it('names a skipped member with a link to the member page', async () => {
    const { fixture, status, texts, button, settle, http } = setup();
    const renewed = vi.fn();
    fixture.componentInstance.renewed.subscribe(renewed);
    button('Renew team grants').click();
    http.expectOne(url).flush({
      grants: [{ principalId: 'a', expiresAt }, { principalId: 'b', expiresAt }],
      skipped: [{ instanceId: 'prs_cost', displayName: 'Quinn', roleTitle: 'Cost controller', reason: 'team-member-principal-not-found' }],
    });
    await settle();

    expect(texts()).toEqual([
      'Renewed for 2 members until 3 January, 10:40.',
      'Quinn (Cost controller) has no access identity. Deactivate and activate this member.',
    ]);
    const link = status().querySelector('a')!;
    expect(link.textContent).toBe('Quinn');
    expect(link.getAttribute('href')).toBe('#/workspace/team/prs_cost?workspace=ws-one');
    expect(renewed).toHaveBeenCalledOnce();
    expect(fixture.componentInstance.busy()).toBe('');

    button('Stop all team members').click();
    fixture.detectChanges();
    expect(texts()).toEqual([]);
  });

  it('shows one line when every member was renewed, and only for its own workspace', async () => {
    const { fixture, texts, button, settle, http } = setup();
    button('Renew team grants').click();
    http.expectOne(url).flush({ grants: [{ principalId: 'a', expiresAt }], skipped: [] });
    await settle();
    expect(texts()).toEqual(['Renewed for 1 member until 3 January, 10:40.']);

    fixture.componentRef.setInput('workspaceId', 'ws-two');
    fixture.detectChanges();
    expect(texts()).toEqual([]);
  });

  it('hands a refusal to the page and shows no result', async () => {
    const { fixture, texts, button, settle, http } = setup();
    const failed = vi.fn();
    fixture.componentInstance.renewFailed.subscribe(failed);
    button('Renew team grants').click();
    http.expectOne(url).flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(failed).toHaveBeenCalledOnce();
    expect(texts()).toEqual([]);
    expect(fixture.componentInstance.busy()).toBe('');
  });
});
