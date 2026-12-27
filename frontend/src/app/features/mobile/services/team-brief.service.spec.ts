import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { sessionSecurityInterceptor } from '../../../services/session-security.interceptor';
import { TeamBriefService } from './team-brief.service';

const url = (workspace: string) => `/api/workspaces/${workspace}/team-members`;
const team = (members: number) => ({
  team: { state: 'working', canRenew: true, members, workingMembers: members }, goals: [], activity: [],
  members: Array.from({ length: members }, (_, index) => ({ id: `prs_${index}`, name: 'Quinn', role: 'Product manager', department: 'product', state: 'working' })),
});
const workspaces = [{ id: 'other', isDefault: false, projects: [] }, { id: 'main', isDefault: true, projects: [] }];
const settle = () => new Promise(resolve => setTimeout(resolve, 0));

describe('TeamBriefService', () => {
  let service: TeamBriefService;
  let http: HttpTestingController;
  let stored: string | null;

  beforeEach(() => {
    stored = localStorage.getItem('studio.workspaceScope');
    localStorage.removeItem('studio.workspaceScope');
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
    service = TestBed.inject(TeamBriefService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    if (stored === null) localStorage.removeItem('studio.workspaceScope');
    else localStorage.setItem('studio.workspaceScope', stored);
    TestBed.resetTestingModule();
  });

  const listWorkspaces = () => http.expectOne('/api/v1/workspaces').flush(workspaces);

  it('shows the first workspace that has a team, the default one first', async () => {
    const read = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(0));
    await settle();
    http.expectOne(url('other') + '/brief').flush(team(2));
    await read;
    expect(service.state()).toBe('ready');
    expect(service.brief()?.members).toHaveLength(2);
  });

  it('keeps to the workspace chosen on this device, even without a team', async () => {
    localStorage.setItem('studio.workspaceScope', 'other');
    const read = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('other') + '/brief').flush(team(0));
    await read;
    expect(service.brief()?.members).toHaveLength(0);
  });

  it('asks for the second factor, then renews and reads the team again', async () => {
    const read = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(1));
    await read;
    const refused = service.renew();
    await settle();
    http.expectOne(url('main') + '/renew-grants').flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    expect(await refused).toEqual({ kind: 'step-up', target: {
      action: 'team-grants.renew', method: 'POST', url: url('main') + '/renew-grants', body: {},
      sentence: 'You confirm: renew the permission of the team.',
    } });
    const renewed = service.renew();
    await settle();
    http.expectOne(url('main') + '/renew-grants').flush({ grants: [] });
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(1));
    expect(await renewed).toEqual({ kind: 'renewed' });
    const denied = service.renew();
    await settle();
    http.expectOne(url('main') + '/renew-grants').flush({ error: 'owner-required' }, { status: 403, statusText: 'Forbidden' });
    expect(await denied).toMatchObject({ kind: 'failed', message: 'You do not have the right to renew the permission.' });
  });

  it('shows an error for an answer that is no team, and keeps an earlier team', async () => {
    const read = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush([]);
    await read;
    expect(service.state()).toBe('error');
    const again = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(1));
    await again;
    const failing = service.load();
    await settle();
    http.expectOne(url('main') + '/brief').flush(null, { status: 500, statusText: 'Broken' });
    await failing;
    expect(service.state()).toBe('ready');
  });
});
