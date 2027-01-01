import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { sessionSecurityInterceptor } from '../../../services/session-security.interceptor';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { OrchestratorPanelStateService } from '../../orchestrator/state/orchestrator-panel-state.service';
import { TeamMemberTeamViewComponent } from './team-member-team-view';
import type { TeamMemberEntry, TeamMemberItem } from './team-member-team.model';

describe('TeamMemberTeamViewComponent', () => {
  it('retains the report deep link and updates the section when navigating to and from Memory', () => {
    const route = { kind: 'team', teamMemberId: 'member-1', workspaceId: 'ws-one', memberSection: 'notes' };
    const tabs = { activeTab: () => route, open: vi.fn() };
    const fixture = TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: tabs },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] }).createComponent(TeamMemberTeamViewComponent);
    const view = fixture.componentInstance;
    fixture.componentRef.setInput('teamMemberId', 'member-1');
    fixture.componentRef.setInput('reportId', 'r1');
    expect(view.sections.selection()).toBe('reports');

    fixture.componentRef.setInput('reportId', undefined);
    fixture.componentRef.setInput('memberSection', 'notes');
    expect(view.sections.selection()).toBe('notes');
    expect(view.sections.selected()).toBe('feed');

    view.selectSection('charter');
    expect(tabs.open).toHaveBeenCalledWith({ ...route, memberSection: undefined });
    fixture.componentRef.setInput('memberSection', null);
    expect(view.sections.selection()).toBe('charter');
    fixture.componentRef.setInput('memberSection', 'notes');
    expect(view.sections.selection()).toBe('notes');

    fixture.componentRef.setInput('memberSection', null);
    fixture.componentRef.setInput('teamMemberId', 'member-2');
    expect(view.sections.selection()).toBe('feed');
  });

  it('knows the team budget only from an answer, per workspace (AGT-5403)', () => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: {} },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] });
    const view = TestBed.createComponent(TeamMemberTeamViewComponent).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const lookup = TestBed.inject(ProjectLookupService);
    expect(view.teamRead().state()).toBe('not-loaded');
    lookup.registryRead.fail();
    expect(view.teamRead().state()).toBe('failed');
    const answer = (fail: boolean) => {
      for (const [path, body] of [['', { teamMembers: [] }], ['/budget', { poolTokens: 9, teamMembers: [] }], ['/items', []], ['/reports', []]] as const) {
        const request = http.expectOne('/api/workspaces/one/team-members' + path);
        if (request.cancelled) continue;
        if (fail) request.flush({}, { status: 500, statusText: 'Server Error' });
        else request.flush(body);
      }
    };
    view.workspaceId.set('one');
    expect(view.teamRead().state()).toBe('not-loaded');
    view.load();
    answer(true);
    expect([view.teamRead().state(), view.teamRead().loadedAt()]).toEqual(['failed', null]);
    view.teamRead().retry();
    answer(false);
    expect([view.teamRead().state(), view.totals().pool]).toEqual(['loaded', 9]);
    view.workspaceId.set('two');
    view.load();
    expect(view.teamRead().state()).toBe('not-loaded');
  });

  it('asks for a second factor for exactly the change the server refused', async () => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: {} },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] });
    const view = TestBed.createComponent(TeamMemberTeamViewComponent).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    view.workspaceId.set('team');
    vi.spyOn(view, 'load').mockImplementation(() => undefined);
    for (const id of ['first', 'second', 'third']) {
      expect(view.verification()).toBeNull();
      view.change({ id, title: 'Quality' } as TeamMemberEntry, 'activate');
      http.expectNone(request => request.url.includes('/auth/'));
      const activation = http.expectOne('/api/workspaces/team/team-members/' + id + '/activate');
      if (id === 'third') {
        activation.flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
      } else activation.flush({});
      await Promise.resolve();
    }
    expect(view.verification()).toEqual({
      action: 'team-member.change', method: 'POST', url: '/api/workspaces/team/team-members/third/activate', body: {}, sentence: 'You confirm: activate Quality.',
    });
    expect(view.error()).toContain('Verify again');

    view.verificationCompleted();
    expect(view.verification()).toBeNull();
    http.verify();
  });

  it('asks for the second factor in the renewal row and renews once it is verified', async () => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: {} },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] });
    const view = TestBed.createComponent(TeamMemberTeamViewComponent).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const url = '/api/workspaces/team/team-members/renew-grants';
    view.workspaceId.set('team');
    const load = vi.spyOn(view, 'load').mockImplementation(() => undefined);

    const refused = view.manage.run('renew');
    expect([view.manage.pending(), view.manage.verifying()]).toEqual(['renew', null]);
    http.expectOne(url).flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await refused;
    expect([view.manage.pending(), view.verification(), view.error()]).toEqual([null, null, '']);
    expect(view.manage.verifying()).toEqual({ row: 'renew', target: {
      action: 'team-grants.renew', method: 'POST', url, body: {}, sentence: 'You confirm: renew the team permission of this workspace.',
    } });
    expect(view.manage.renewal()).toBeNull();
    expect(load).not.toHaveBeenCalled();

    const renewed = view.manage.run('renew');
    const answer = { grants: [{ principalId: 'a', expiresAt: '2027-01-03T10:40:00Z' }], skipped: [] };
    http.expectOne(url).flush(answer);
    await renewed;
    expect(view.manage.renewal()).toEqual({ ...answer, workspaceId: 'team' });
    expect(view.manage.verifying()).toBeNull();
    expect(load).toHaveBeenCalledOnce();

    const stopped = view.manage.run('stop');
    expect(view.manage.renewal()).toBeNull();
    http.expectOne('/api/workspaces/team/team-members/stop-all').flush({});
    await stopped;
    http.verify();
  });

  it('keeps a chosen duration visible until its second factor is verified and saves it once', async () => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: {} },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] });
    const view = TestBed.createComponent(TeamMemberTeamViewComponent).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const url = '/api/workspaces/team/team-members/grant-duration';
    view.workspaceId.set('team');
    const load = vi.spyOn(view, 'load').mockImplementation(() => undefined);

    const refused = view.manage.saveDuration('until-ended');
    http.expectOne(url).flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await refused;
    expect([view.manage.pending(), view.manage.chosenDuration(), view.verification(), view.error()]).toEqual([null, 'until-ended', null, '']);
    expect(view.manage.verifying()).toEqual({ row: 'duration', target: {
      action: 'team-grants.duration', method: 'PUT', url, body: { duration: 'until-ended' },
      sentence: 'You confirm: set how long the team permission of this workspace lasts: Until I end them.',
    } });

    const saved = view.manage.saveDuration('until-ended');
    const request = http.expectOne(url);
    expect([request.request.method, request.request.body]).toEqual(['PUT', { duration: 'until-ended' }]);
    const grants = [{ principalId: 'a', expiresAt: '2027-01-26T10:40:00Z', untilEnded: true }];
    request.flush({ duration: 'until-ended', grants, skipped: [] });
    await saved;
    expect([view.manage.verifying(), view.manage.chosenDuration()]).toEqual([null, null]);
    expect(view.manage.renewal()).toEqual({ workspaceId: 'team', grants, skipped: [] });
    expect(load).toHaveBeenCalledOnce();
    http.verify();
  });

  it('does not let a refused decision restore a stale snapshot over the workspace now shown (AGT-5751)', async () => {
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: {} },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] });
    const view = TestBed.createComponent(TeamMemberTeamViewComponent).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const itemOne: TeamMemberItem = { id: 'item-1', teamMemberId: 'm', roleId: 'r', kind: 'task', title: 'One',
      body: '', importance: 1, state: 'open', createdAtUtc: '2027-01-01T00:00:00Z', impact: 1, urgency: 1, confidence: 1, floor: 1 };
    view.workspaceId.set('one');
    view.items.set([itemOne]);

    const decision = view.decide(itemOne, 'accepted');
    const request = http.expectOne('/api/workspaces/one/team-members/items/item-1/decision');

    // The operator switches to another workspace before the decision resolves; its own
    // items replace the list, as they would after the workspace-change effect loads them.
    view.workspaceId.set('two');
    const itemTwo: TeamMemberItem = { ...itemOne, id: 'item-2', title: 'Two' };
    view.items.set([itemTwo]);

    request.flush({}, { status: 500, statusText: 'Server Error' });
    await decision;

    expect(view.items()).toEqual([itemTwo]);
    http.verify();
  });

  it('keeps the chosen tab in the address and leads back from the role pages to Manage', () => {
    const tabs = { open: vi.fn() };
    const fixture = TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: tabs },
      { provide: OrchestratorPanelStateService, useValue: {} },
    ] }).createComponent(TeamMemberTeamViewComponent);
    fixture.componentRef.setInput('workspaces', [{ id: 'ws', displayName: 'Studio', projects: [] }]);
    fixture.componentRef.setInput('teamMemberId', 'roles');
    fixture.detectChanges();
    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.team-link')!.click();
    expect(tabs.open).toHaveBeenLastCalledWith({ kind: 'team', teamMemberId: null, tab: 'manage', workspaceId: 'ws' });
    fixture.componentInstance.showPage('people');
    expect(tabs.open).toHaveBeenLastCalledWith({ kind: 'team', teamMemberId: null, tab: 'people', workspaceId: 'ws' });
    fixture.componentInstance.showPage('work');
    expect(tabs.open).toHaveBeenLastCalledWith({ kind: 'team', teamMemberId: null, workspaceId: 'ws' });
    fixture.componentRef.setInput('pageTab', 'manage');
    fixture.componentInstance.changeWorkspace('other');
    expect(tabs.open).toHaveBeenLastCalledWith({ kind: 'team', teamMemberId: null, tab: 'manage', workspaceId: 'other' });
  });

  describe('member page', () => {
    const root = '/api/workspaces/ws/team-members';
    const member = (kind: 'workspace' | 'project', activation: object) => ({
      id: 'cost-controller', title: 'Quinn', aspect: 'cost', kind: 'team-member', revision: '1', adoptableRevision: null,
      descriptor: { charter: '', cadence: { report: 'P7D' }, budget: { tokensPerWeek: 1 }, attributes: {} },
      activation: { teamMemberId: 'cost-controller', roleId: 'cost-controller', state: 'active', descriptorRevision: '1',
        activationRevision: 1, attributes: {}, allowance: { tokensPerWeek: 1 }, history: [],
        place: { kind, id: kind === 'project' ? 'PROJ-1' : 'ws' }, ...activation },
    });
    function open(entry: ReturnType<typeof member>) {
      TestBed.configureTestingModule({ providers: [
        provideHttpClient(), provideHttpClientTesting(),
        { provide: StudioTabStateService, useValue: { activeTab: () => null, open: vi.fn() } },
        { provide: OrchestratorPanelStateService, useValue: {} },
      ] });
      const fixture = TestBed.createComponent(TeamMemberTeamViewComponent);
      const http = TestBed.inject(HttpTestingController);
      const page = fixture.nativeElement as HTMLElement;
      const answer = (current: ReturnType<typeof member>) => {
        http.expectOne(root).flush({ teamMembers: [current] });
        http.expectOne(root + '/budget').flush({ poolTokens: 1, teamMembers: {} });
        http.expectOne(root + '/items').flush([]);
        http.expectOne(root + '/reports').flush([]);
        fixture.detectChanges();
      };
      fixture.componentRef.setInput('workspaces', [{ id: 'ws', displayName: 'Studio', projects: [] }]);
      fixture.componentRef.setInput('teamMemberId', 'cost-controller');
      fixture.detectChanges();
      answer(entry);
      return { fixture, http, page, answer,
        state: () => page.querySelector('[data-testid="team-member-state"]')?.textContent?.trim(),
        button: (label: string) => [...page.querySelectorAll<HTMLButtonElement>('app-team-member-controls button')]
          .find(button => button.textContent?.trim() === label) };
    }

    it('says since when a workspace member is deactivated once the server has stored it', async () => {
      const { fixture, http, page, answer, state, button } = open(member('workspace', {}));
      expect(state()).toBeUndefined();
      button('Deactivate')!.click();
      http.expectOne(root + '/cost-controller/deactivate').flush({});
      await fixture.whenStable();
      answer(member('workspace', { state: 'inactive', deactivatedAt: '2026-12-28T12:13:04Z' }));
      expect(state()).toBe('Deactivated since Dec 28, 2026');
      expect(page.querySelector('.team-header h1')!.nextElementSibling!.textContent).toContain('Deactivated since');
      expect([button('Pause'), button('Deactivate'), button('Reactivate')]).toEqual([undefined, undefined, undefined]);
    });

    it('names a paused member and an inactive project member, also without a stored time', () => {
      const first = open(member('project', { state: 'inactive', deactivatedAt: null }));
      expect(first.state()).toBe('Deactivated');
      expect(first.button('Reactivate')).toBeDefined();
      TestBed.resetTestingModule();
      expect(open(member('workspace', { state: 'paused', pausedAt: '2026-12-27T12:00:00Z' })).state()).toBe('Paused since Dec 27, 2026');
    });

    it('shows a failed action below the buttons until the next one, not below the profile', async () => {
      const { fixture, http, page, button } = open(member('workspace', {}));
      const message = () => page.querySelector('.member-actions + [role="alert"]')?.textContent?.trim();
      button('Deactivate')!.click();
      http.expectOne(root + '/cost-controller/deactivate').flush({}, { status: 500, statusText: 'Error' });
      await fixture.whenStable();
      fixture.detectChanges();
      expect(message()).toBe('Deactivate failed. Try again.');
      expect(page.querySelector('.team-error')).toBeNull();
      button('Run now')!.click();
      fixture.detectChanges();
      expect(message()).toBeUndefined();
      http.expectOne(root + '/cost-controller/run-now').flush({}, { status: 500, statusText: 'Error' });
      await fixture.whenStable();
      fixture.detectChanges();
      expect(message()).toBe('Run now failed. Try again.');
      fixture.componentRef.setInput('teamMemberId', 'other');
      fixture.detectChanges();
      expect(fixture.componentInstance.controlError()).toBe('');
    });
  });
});
