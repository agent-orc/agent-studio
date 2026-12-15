import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { FIXTURE_CALLER, fixtureMilestoneList, fixtureMilestones } from '../testing/milestone-fixtures';
import type { MilestoneFilter } from '../models/milestone';
import { MilestoneDigestStore } from './milestone-digest.store';

const PATH = '/api/projects/demo-app/milestones';

describe('MilestoneDigestStore (AGT-5026)', () => {
  let store: MilestoneDigestStore;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    store = TestBed.inject(MilestoneDigestStore);
    http = TestBed.inject(HttpTestingController);
  });

  // A newer read cancels the older one; cancelled requests are not outstanding.
  afterEach(() => http.verify({ ignoreCancelled: true }));

  function answer(filter: string | null, body = fixtureMilestoneList(fixtureMilestones(), (filter ?? 'all') as MilestoneFilter)): void {
    http.expectOne(request => request.url === PATH && request.params.get('filter') === filter).flush(body);
  }

  it('reads the project digest and the unread ids, and counts unread from the summary', () => {
    store.setProject('demo-app');
    answer(null);
    answer('unread');
    expect(store.list()?.milestones.map(milestone => milestone.id)).toEqual(['MS-4', 'MS-3', 'MS-2', 'MS-1']);
    expect(store.unreadCount()).toBe(2);
    expect(store.isUnread('MS-4')).toBe(true);
    expect(store.isUnread('MS-2')).toBe(false);
  });

  it('merges the digests of the workspace projects and acts on a milestone through its own project (AGT-5116)', async () => {
    const platform = '/api/projects/Demo%20Platform/milestones';
    const own = fixtureMilestones().slice(0, 2);
    const other = fixtureMilestones().slice(2).map(milestone => ({ ...milestone, project: 'Demo Platform' }));
    store.setWorkspace(['demo-app', 'Demo Platform']);
    expect(store.workspace()).toBe(true);
    expect(store.project()).toBeNull();
    for (const [path, milestones] of [[PATH, own], [platform, other]] as const) {
      http.expectOne(request => request.url === path && request.params.get('filter') === null).flush(fixtureMilestoneList(milestones));
      http.expectOne(request => request.url === path && request.params.get('filter') === 'unread').flush(fixtureMilestoneList(milestones, 'unread'));
    }
    expect(store.list()?.milestones.map(milestone => milestone.id)).toEqual(['MS-4', 'MS-3', 'MS-2', 'MS-1']);
    expect(store.unreadCount()).toBe(fixtureMilestoneList(own).summary.unreadCount + fixtureMilestoneList(other).summary.unreadCount);
    expect(store.isUnread('MS-4')).toBe(true);
    expect(store.failedProjects()).toEqual([]);

    const id = other[0].id;
    expect(own.map(milestone => milestone.id)).not.toContain(id);
    const seen = store.markSeen(id);
    http.expectOne(request => request.url === `${platform}/${id}/seen`).flush(other[0]);
    expect(await seen).toBe(true);
    // The digest is read again for both projects.
    expect(http.match(request => request.url === PATH || request.url === platform)).toHaveLength(4);
  });

  it('keeps the readable projects of the workspace and names the one that failed (AGT-5116)', () => {
    store.setWorkspace(['demo-app', 'Broken']);
    answer(null);
    answer('unread');
    // The failed list read cancels the project's unread read.
    for (const request of http.match(request => request.url === '/api/projects/Broken/milestones')) {
      if (!request.cancelled) request.flush('down', { status: 500, statusText: 'Error' });
    }
    expect(store.list()?.milestones).toHaveLength(4);
    expect(store.failedProjects()).toEqual(['Broken']);
    expect(store.error()).toBeNull();
  });

  it('sends each filter to the API, and needs no second read for unread', () => {
    store.setProject('demo-app');
    answer(null);
    answer('unread');
    store.setFilter('ops');
    answer('ops');
    answer('unread');
    expect(store.list()?.milestones.map(milestone => milestone.id)).toEqual(['MS-2']);
    store.setFilter('unread');
    answer('unread');
    expect(store.isUnread('MS-4')).toBe(true);
    expect(store.list()?.milestones.every(milestone => !milestone.seenBy.includes(FIXTURE_CALLER))).toBe(true);
  });

  it('ignores an older answer that arrives after a newer request', () => {
    store.setProject('demo-app');
    const stale = http.match(request => request.url === PATH);
    store.setFilter('ui');
    for (const request of stale) expect(request.cancelled).toBe(true);
    answer('ui');
    answer('unread');
    expect(store.filter()).toBe('ui');
    expect(store.list()?.milestones.map(milestone => milestone.id)).toEqual(['MS-4']);
  });

  it('marks a milestone seen and reads the digest again, so the unread count comes from the server', async () => {
    store.setProject('demo-app');
    answer(null);
    answer('unread');
    const done = store.markSeen('MS-4');
    const post = http.expectOne(`${PATH}/MS-4/seen`);
    expect(post.request.method).toBe('POST');
    post.flush(fixtureMilestones()[0]);
    expect(await done).toBe(true);
    const seen = fixtureMilestones().map(milestone => milestone.id === 'MS-4' ? { ...milestone, seenBy: [FIXTURE_CALLER] } : milestone);
    answer(null, fixtureMilestoneList(seen));
    answer('unread', fixtureMilestoneList(seen, 'unread'));
    expect(store.unreadCount()).toBe(1);
    expect(store.isUnread('MS-4')).toBe(false);
  });

  it('sends a course correction with its text and keeps a failure on the milestone', async () => {
    store.setProject('demo-app');
    answer(null);
    answer('unread');
    const sent = store.correctCourse('MS-4', '  Keep the old board header.  ');
    const post = http.expectOne(`${PATH}/MS-4/course-corrections`);
    expect(post.request.body).toEqual({ text: 'Keep the old board header.' });
    post.flush(fixtureMilestones()[0], { status: 201, statusText: 'Created' });
    expect(await sent).toBe(true);
    answer(null);
    answer('unread');

    const failed = store.correctCourse('MS-4', 'Again');
    http.expectOne(`${PATH}/MS-4/course-corrections`)
      .flush({ error: 'invalid-course-correction', message: 'The text is too long.' }, { status: 400, statusText: 'Bad Request' });
    expect(await failed).toBe(false);
    expect(store.actionErrors()['MS-4']).toBe('The text is too long.');
    answer(null);
    answer('unread');
    expect(await store.correctCourse('MS-4', '   ')).toBe(false);
  });

  it('shows a load failure and reads nothing without a project', () => {
    store.setProject('demo-app');
    http.expectOne(request => request.url === PATH && !request.params.has('filter'))
      .flush({ error: 'project-not-found', message: 'Project not found.' }, { status: 404, statusText: 'Not Found' });
    expect(store.error()).toBe('Project not found.');
    expect(store.loading()).toBe(false);
    store.setProject(null);
    expect(store.list()).toBeNull();
    expect(store.unreadCount()).toBe(0);
  });
});
