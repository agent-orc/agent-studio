import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { sessionSecurityInterceptor } from '../../../services/session-security.interceptor';
import { AuthSessionState, type AuthStatus } from '../../../services/auth.service';
import { FakeDeviceCopy } from './device-copy.fake';
import { DeviceCopyStore } from './device-copy.store';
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
  let copy: FakeDeviceCopy;
  let stored: string | null;

  beforeEach(() => {
    stored = localStorage.getItem('studio.workspaceScope');
    localStorage.removeItem('studio.workspaceScope');
    copy = new FakeDeviceCopy();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting(),
      { provide: DeviceCopyStore, useValue: copy }] });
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

  it('finds a goal of a project outside the workspace of the team', async () => {
    const goal = service.goal('PROJ-4', 'FIX-G1');
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(1));
    await settle();
    http.expectOne(url('main') + '/brief/goals/PROJ-4/FIX-G1').flush(null, { status: 404, statusText: 'Not Found' });
    await settle();
    http.expectOne('/api/operator/projects/brief').flush({ measuredAt: null, workspaces: [], totals: [], projects: [{ id: 'PROJ-4', name: 'Learning site', workspace: 'other', success: null, stages: [] }] });
    await settle();
    http.expectOne(url('other') + '/brief/goals/PROJ-4/FIX-G1').flush({ goal: { title: 'Found' } });
    expect((await goal).goal.title).toBe('Found');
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

  const members = () => service.brief()?.members.length;
  const keep = (workspace: string, chosen: string | null, count: number) =>
    copy.write('team', { workspace, chosen, brief: team(count) }, 1000);
  const lost = () => http.expectOne('/api/v1/workspaces').error(new ProgressEvent('error'), { status: 0 });

  it('shows the copy of this device first, with its time, and replaces and saves it by the answer', async () => {
    await keep('main', null, 3);
    const read = service.load();
    await vi.waitFor(() => expect(members()).toBe(3));
    expect(service.pageState()).toEqual({ at: 1000, fromCopy: true, failed: false });
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(2));
    await read;
    expect(members()).toBe(2);
    expect(service.pageState()).toMatchObject({ fromCopy: false, failed: false });
    expect(copy.entries.get('team')).toMatchObject({ at: service.pageState().at, value: { workspace: 'main', chosen: null, brief: team(2) } });
  });

  it('keeps the copy without a connection, and asks for the workspaces again afterwards', async () => {
    await keep('gone', null, 3);
    const read = service.load();
    lost();
    await read;
    expect(members()).toBe(3);
    expect(service.pageState()).toEqual({ at: 1000, fromCopy: true, failed: true });
    const again = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(1));
    await again;
    expect(members()).toBe(1);
  });

  it('does not show the copy of another workspace than the chosen one', async () => {
    await keep('main', 'main', 3);
    localStorage.setItem('studio.workspaceScope', 'other');
    const read = service.load();
    await settle();
    expect(service.state()).toBe('loading');
    lost();
    await read;
    expect(service.state()).toBe('offline');
    expect(service.brief()).toBeNull();
  });

  it('forgets the shown team when another workspace is chosen', async () => {
    localStorage.setItem('studio.workspaceScope', 'main');
    const read = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(team(1));
    await read;
    localStorage.setItem('studio.workspaceScope', 'other');
    const next = service.load();
    expect(service.brief()).toBeNull();
    listWorkspaces();
    await settle();
    http.expectOne(url('other') + '/brief').flush(team(2));
    await next;
    expect(members()).toBe(2);
  });

  it('removes the copy when the person may not read the team any more', async () => {
    await keep('main', null, 3);
    const read = service.load();
    listWorkspaces();
    await settle();
    http.expectOne(url('main') + '/brief').flush(null, { status: 403, statusText: 'Forbidden' });
    await read;
    expect(service.state()).toBe('error');
    expect(service.pageState().at).toBeNull();
    expect(copy.entries.has('team')).toBe(false);
  });

  it('forgets the team at a sign-out, and an answer that arrives later is neither shown nor saved', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: DeviceCopyStore, useValue: copy }] });
    const session = TestBed.inject(AuthSessionState);
    session.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'a', username: 'a', displayName: 'a', role: 'owner', projects: [], disabled: false, mustChangePassword: false } } as AuthStatus);
    service = TestBed.inject(TeamBriefService);
    http = TestBed.inject(HttpTestingController);
    TestBed.tick();
    await keep('main', null, 3);
    const read = service.load();
    listWorkspaces();
    await vi.waitFor(() => expect(members()).toBe(3));
    const late = http.expectOne(url('main') + '/brief');
    session.status.set(null);
    TestBed.tick();
    await copy.clear();
    expect(service.brief()).toBeNull();
    late.flush(team(2));
    await read;
    expect(service.brief()).toBeNull();
    expect(copy.entries.size).toBe(0);
  });
});
