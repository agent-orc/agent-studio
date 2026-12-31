import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { EMPTY } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { AuthSessionState, type AuthStatus } from '../../../../../services/auth.service';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { ReadingListStore } from './reading-list.store';

const BRIEF = '/api/workbenches?view=brief';
const RELEASES = '/api/projects/PROJ-1/deploy/release-pages';
const REPORTS = '/api/workspaces/ws/team-members/reports';
const DOCUMENT = { id: 'doc', key: 'DEMO-W1', title: 'Doc', kind: null, updatedAt: '2026-12-01T10:00:00Z', sentence: '', minutes: 1, questions: 0, current: true };
const report = (id: string, change = {}) => ({ id, teamMemberId: 'qa', publishedAtUtc: new Date().toISOString(), state: 'published', openItems: [], ...change });

function create(blocked = false) {
  TestBed.configureTestingModule({ providers: [
    provideZonelessChangeDetection(), provideHttpClient(withInterceptors(blocked ? [() => EMPTY] : [])), provideHttpClientTesting(),
  ] });
  const http = TestBed.inject(HttpTestingController);
  return { store: TestBed.inject(ReadingListStore), http,
    brief: () => http.expectOne(BRIEF).flush({ count: 1, projects: [{ id: 'PROJ-1', name: 'Demo App', documents: [DOCUMENT] }] }) };
}

describe('ReadingListStore', () => {
  it('ignores a device read that finishes after sign-out', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const session = TestBed.inject(AuthSessionState);
    session.status.set({ profile: 'local' } as AuthStatus);
    const store = TestBed.inject(ReadingListStore);
    TestBed.tick();
    const read = Promise.resolve({ at: 100, value: { documents: [{ title: 'Private plan' }], extras: [] } });
    vi.spyOn(TestBed.inject(DeviceCopyStore), 'read').mockReturnValueOnce(read);
    store.refresh();
    const request = TestBed.inject(HttpTestingController).expectOne(BRIEF);
    session.status.set(null);
    TestBed.tick();
    expect(request.cancelled).toBe(true);
    await read;
    expect(store.items()).toEqual([]);
    expect(store.pageState().at).toBeNull();
  });

  it('shows the documents at once and adds release pages and recent published reports', () => {
    const { store, http, brief } = create();
    store.refresh();
    brief();
    expect(store.state()).toBe('ready');
    expect(store.items()).toHaveLength(1);
    http.expectOne(RELEASES).flush([{ release: { version: '1.0', createdAtUtc: '2026-12-01T10:00:00Z' }, cardCount: 1, liveIn: [] }]);
    http.expectOne('/api/workspaces').flush([{ id: 'ws' }]);
    http.expectOne(REPORTS).flush([report('new'), report('draft', { state: 'draft' }), report('old', { publishedAtUtc: '2020-01-01T00:00:00Z' })]);
    http.expectOne('/api/workspaces/ws/team-members').flush({ teamMembers: [{ id: 'qa', title: 'Quality' }] });
    expect(store.items().map(item => item.title)).toEqual(['Doc', 'What changed in version 1.0', 'Report from Quality']);
    expect(store.extrasFailed()).toBe(false);
    expect(store.find('Demo App', 'DEMO-W1')).toBe(store.find('PROJ-1', 'doc'));
    expect(store.find('demo-app', 'doc')).toBe(store.find('PROJ-1', 'doc'));
    expect(store.find('PROJ-1', 'other')).toBeNull();
  });

  it('leaves out what the person may not read and says when a source failed', () => {
    const { store, http, brief } = create();
    store.refresh();
    brief();
    http.expectOne(RELEASES).flush(null, { status: 403, statusText: 'Forbidden' });
    http.expectOne('/api/workspaces').flush([{ id: 'ws' }]);
    http.expectOne(REPORTS).flush(null, { status: 403, statusText: 'Forbidden' });
    expect(store.extrasFailed()).toBe(false);

    store.refresh();
    brief();
    http.expectOne(RELEASES).flush(null, { status: 500, statusText: 'Error' });
    http.expectOne('/api/workspaces').flush([]);
    expect(store.extrasFailed()).toBe(true);
    expect(store.items()).toHaveLength(1);
  });

  it('tells offline, denied and failed apart, and keeps a list that was loaded once', async () => {
    const { store, http, brief } = create();
    store.ensureLoaded();
    store.ensureLoaded();
    http.expectOne(BRIEF).error(new ProgressEvent('error'), { status: 0 });
    await vi.waitFor(() => expect(store.state()).toBe('offline'));
    store.refresh();
    expect(store.state()).toBe('loading');
    http.expectOne(BRIEF).flush(null, { status: 403, statusText: 'Forbidden' });
    await vi.waitFor(() => expect(store.state()).toBe('denied'));
    store.refresh();
    http.expectOne(BRIEF).flush(null, { status: 500, statusText: 'Error' });
    await vi.waitFor(() => expect(store.state()).toBe('error'));
    store.refresh();
    brief();
    store.refresh();
    http.expectOne(BRIEF).error(new ProgressEvent('error'), { status: 0 });
    expect(store.state()).toBe('ready');
  });

  it('shows a read the shell does not allow as denied', async () => {
    const { store } = create(true);
    store.refresh();
    await vi.waitFor(() => expect(store.state()).toBe('denied'));
  });

  it('finds one report also when it is old, and names no one when the team cannot be read', () => {
    const { store, http } = create();
    const found: unknown[] = [];
    store.report('ws', 'old').subscribe(value => found.push(value));
    http.expectOne(REPORTS).flush([report('old', { publishedAtUtc: '2020-01-01T00:00:00Z' })]);
    http.expectOne('/api/workspaces/ws/team-members').flush(null, { status: 500, statusText: 'Error' });
    store.report('ws', 'gone').subscribe(value => found.push(value));
    http.expectOne(REPORTS).flush([]);
    expect(found).toMatchObject([{ report: { id: 'old' }, member: null }, null]);
  });
});
