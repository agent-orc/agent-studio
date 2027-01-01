import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { SubAppRootComponent } from '../components/sub-app-root/sub-app-root';
import { SubAppRouteService } from '../services/sub-app-route.service';
import { ROUND_PROJECT_KEY } from './morning-round';
import { dayBefore, localDay } from './models/round-page';

const project = (id: string, displayName: string) => ({ id, displayName, shortCode: id, archived: false });
const WORKSPACES = [{ id: 'ws', displayName: 'W', isDefault: true, projects: [project('P-1', 'First'), project('P-2', 'Second')] }];

function setHash(hash: string): void {
  window.history.replaceState(null, '', window.location.pathname + window.location.search + hash);
}

/** The page inside its frame, with answers from a test backend. */
describe('MorningRoundComponent', () => {
  const originalHash = window.location.hash;
  let stored: string | null;
  let http: HttpTestingController;
  let fixture: ComponentFixture<SubAppRootComponent>;
  const find = (id: string) => document.querySelector<HTMLElement>(`[data-testid="${id}"]`);

  async function open(hash: string, workspaces: object = WORKSPACES): Promise<void> {
    setHash(hash);
    fixture = TestBed.createComponent(SubAppRootComponent);
    http.expectOne('/api/operator/sub-apps/reviews').flush({});
    await vi.waitFor(async () => {
      fixture.detectChanges();
      await Promise.resolve();
      http.expectOne(request => request.url === '/api/v1/workspaces').flush(workspaces);
    }, { timeout: 10_000 });
    await settle();
  }
  async function settle(): Promise<void> {
    for (let turn = 0; turn < 5; turn++) {
      await new Promise(resolve => setTimeout(resolve));
      fixture.detectChanges();
    }
  }
  /** The open reads of the round. Who can answer a question to the team is part of `round-ask.spec.ts`. */
  const pending = () => http.match(request => !request.url.endsWith('/orchestrator-chat/recipient') && !request.url.endsWith('/orchestrator-chat/team-question'));
  /** Answer every open read for a project without members or events; `failing` marks one that fails. Returns their number. */
  function answer(failing = 'none', instances: object[] = []): number {
    const answers: readonly [string, object][] = [
      ['/instances', instances], ['/reports', []], ['/brief', { items: [], unread: 0 }],
      ['/page', { items: [], total: 0 }], ['/operations', { environments: [] }],
      ['/bugs', { days: [{ openBugCards: { count: 0, references: [] }, bugCardsOpened: { references: [] } }] }],
      ['/cycle-time', { aggregates: [{ stage: 'reviewWait', count: 0, p50: null }], tasks: [] }],
      ['/morning-round', { date: null, members: [] }], ['/board', { members: [] }], ['/settings', { enabled: false }], ['/speech', { state: 'off', members: [] }], ['/runs', []],
      ['/cockpit', { clis: [{ cliId: 'claude', windows: [{ label: 'Week', usedPct: 10 }] }] }],
    ];
    const reads = pending();
    for (const read of reads) {
      if (read.request.url.endsWith('/instances')) expect(read.request.params.get('projectId')).toBe('P-1');
      if (read.request.url.endsWith(failing)) read.flush('', { status: 500, statusText: 'Error' });
      else read.flush(answers.find(([end]) => read.request.url.endsWith(end))![1]);
    }
    return reads.length;
  }

  beforeEach(() => {
    stored = localStorage.getItem(ROUND_PROJECT_KEY);
    localStorage.removeItem(ROUND_PROJECT_KEY);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    if (stored === null) localStorage.removeItem(ROUND_PROJECT_KEY);
    else localStorage.setItem(ROUND_PROJECT_KEY, stored);
    setHash(originalHash);
  });

  it('completes the address without a new history entry and remembers the project', async () => {
    const entries = window.history.length;
    await open('#/apps/morning-round');
    expect(window.location.hash).toBe('#/apps/morning-round/first/all');
    expect(window.history.length).toBe(entries);
    expect(localStorage.getItem(ROUND_PROJECT_KEY)).toBe('P-1');
    expect(find('morning-round-rail')).not.toBeNull();

    const picker = find('morning-round-project') as HTMLSelectElement;
    picker.value = 'second';
    picker.dispatchEvent(new Event('change'));
    await settle();
    expect(window.location.hash).toBe('#/apps/morning-round/second/all');
    expect(localStorage.getItem(ROUND_PROJECT_KEY)).toBe('P-2');
  });

  it('puts project and navigation into the bar, and opens a followed page at the top with the keyboard on it', async () => {
    await open('#/apps/morning-round/first');
    const bar = document.querySelector('.sub-app__bar')!;
    expect(bar.contains(find('morning-round-project'))).toBe(true);
    expect(bar.contains(find('morning-round-rail'))).toBe(true);
    const page = find('sub-app-page')!;
    expect(document.activeElement).not.toBe(page);
    page.scrollTop = 40;
    TestBed.inject(SubAppRouteService).open(['first', 'review-lead']);
    await settle();
    expect(find('morning-round-member-review-lead')).not.toBeNull();
    expect(find('morning-round-nav-review-lead')?.getAttribute('aria-current')).toBe('page');
    expect(document.activeElement).toBe(page);
    expect(page.scrollTop).toBe(0);
  });

  it('opens an unknown page of a project at its start, and names an unknown project', async () => {
    await open('#/apps/morning-round/second/nobody');
    expect(window.location.hash).toBe('#/apps/morning-round/second/all');
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    await open('#/apps/morning-round/nope/all');
    expect(find('morning-round-unknown')?.textContent).toContain('nope');
    expect(pending()).toEqual([]);
  });

  it('opens a page without a project in the project shown last', async () => {
    localStorage.setItem(ROUND_PROJECT_KEY, 'P-2');
    await open('#/apps/morning-round/quality-lead');
    expect(window.location.hash).toBe('#/apps/morning-round/second/quality-lead');
  });

  it('says when there is no project', async () => {
    await open('#/apps/morning-round', []);
    expect(find('morning-round-empty')).not.toBeNull();
    expect(find('morning-round-rail')).toBeNull();
  });

  it('counts the open questions at the portrait and lists them on the minutes', async () => {
    await open('#/apps/morning-round/first/all');
    const question = { occurrenceId: 'environment.incident-open|e-1', subjectKind: 'attention', subjectKey: 'environment.incident-open|e-1',
      group: 'questions', title: 'Demo does not answer', shortText: '', waitingSince: '2026-12-27T05:00:00Z', project: 'P-1' };
    http.expectOne('/api/operator/attention/brief').flush({ items: [question, { ...question, occurrenceId: 'x', project: 'P-2' }], unread: 0 });
    answer();
    await settle();
    expect(find('morning-round-open-deployment-hosting')?.textContent?.trim()).toBe('1');
    expect(find('morning-round-nav-deployment-hosting')?.getAttribute('aria-label')).toMatch(/, 1 open question$/);
    expect(find('morning-round-open-chief-of-staff')).toBeNull();
    TestBed.inject(SubAppRouteService).open(['first', 'minutes']);
    await settle();
    expect(find('morning-round-nav-minutes')?.getAttribute('aria-current')).toBe('page');
    expect(document.querySelectorAll('[data-testid="morning-round-minutes-row"]').length).toBe(1);
    expect(find('morning-round-minutes-row')?.textContent).toContain('No answer yet');
    expect((find('morning-round-send') as HTMLButtonElement).disabled).toBe(true);
    expect(pending(), 'a question is read on the page of its member only').toEqual([]);
  });

  it('repeats only the reads that failed', async () => {
    await open('#/apps/morning-round/first/all');
    expect(answer('/bugs')).toBe(14);
    await settle();
    expect(find('round-tile-quality-lead')?.textContent).toContain('Not available');
    expect(find('round-tile-release-manager')?.textContent).toContain('no deploy finished');
    expect(find('round-tile-quality-lead')?.textContent).toContain('Not staffed');
    expect(find('round-board-times')?.textContent).toBe('No round yet · schedule off');
    find('morning-round-retry')!.click();
    await settle();
    expect(pending().map(read => read.request.url)).toEqual(['/api/projects/First/bugs']);
  });

  it('shows line and picture of the team file, and those of the role without values', async () => {
    const member = (roleId: string, name: string, presentation?: object) =>
      ({ teamMemberId: roleId, instanceId: roleId, roleId, name, state: 'active', place: { kind: 'project', id: 'P-1' }, presentation });
    const picture = '/api/workspaces/ws/portraits/abc';
    const images = (id: string) => [...find(id)!.querySelectorAll('img')].map(image => image.getAttribute('src'));
    await open('#/apps/morning-round/first/all');
    answer('none', [member('quality-lead', 'Quinn', { line: 'Asks for the proof.', portraitUrl: picture }), member('review-lead', 'Mara')]);
    await settle();
    expect(images('round-tile-quality-lead')).toEqual([picture]);
    expect(images('round-tile-review-lead')).toEqual(['assets/portraits/review-lead.svg']);
    expect(images('morning-round-nav-quality-lead')).toEqual([picture]);
    expect(images('morning-round-nav-review-lead')).toEqual(['assets/portraits/review-lead.svg']);

    TestBed.inject(SubAppRouteService).open(['first', 'quality-lead']);
    await settle();
    expect(find('morning-round-line')?.textContent).toBe('Asks for the proof.');
    expect(find('morning-round-face')?.getAttribute('src')).toBe(picture);
    expect(images('morning-round-report-of-quality-lead')).toEqual([picture]);
    expect(images('morning-round-report-of-review-lead')).toEqual(['assets/portraits/review-lead.svg']);

    TestBed.inject(SubAppRouteService).open(['first', 'review-lead']);
    await settle();
    expect(find('morning-round-line')?.textContent).toBe('Measures waiting time.');
    expect(find('morning-round-face')?.getAttribute('src')).toBe('assets/portraits/review-lead.svg');
  });

  it('reads the texts, the board and the runs once a report is open, and hides how it was made without that route', async () => {
    await open('#/apps/morning-round/first/all');
    answer();
    await settle();
    TestBed.inject(SubAppRouteService).open(['first', 'quality-lead']);
    await settle();
    const reads = pending();
    expect(reads.map(read => read.request.url)).toEqual(['', '/board', '/runs'].map(end => `/api/projects/First/morning-round${end}`));
    reads[0].flush({ projectId: 'P-1', date: null, members: [] });
    reads[1].flush('', { status: 500, statusText: 'Error' });
    reads[2].flush('', { status: 404, statusText: 'Not found' });
    await settle();
    expect(find('morning-round-name')?.textContent).toBe('Not staffed');
    expect(find('morning-round-board-failed')).not.toBeNull();
    expect(find('morning-round-own-figure')?.textContent).toContain('Open bugs');
    expect(find('morning-round-runs-failed')).toBeNull();
    find('morning-round-board-failed')!.querySelector('button')!.click();
    await settle();
    expect(pending().map(read => read.request.url), 'only the part that failed').toEqual(['/api/projects/First/morning-round/board']);
  });

  it('offers the player with its time only for a text of today, and starts it from the head', async () => {
    const play = vi.fn(() => Promise.resolve());
    vi.stubGlobal('Audio', class extends EventTarget { play = play; pause = () => undefined; });
    await open('#/apps/morning-round/first/quality-lead');
    const today = localDay(new Date());
    const stored = { writtenAtUtc: new Date().toISOString(), say: 'Two new bugs.', mark: 'proven', details: [], sources: [], questions: [], decisionNotes: [], facts: [] };
    const rounds = (date: string) => ({ date, members: [{ roleId: 'quality-lead', instanceId: 'TMI-4', state: 'written', changedAtUtc: stored.writtenAtUtc, text: stored }] });
    http.expectOne('/api/workspaces/ws/team-members/instances?projectId=P-1').flush([{ teamMemberId: 'q', instanceId: 'TMI-4', roleId: 'quality-lead', name: 'Jordan', displayName: 'Jordan',
      handle: 'jordan', previousHandles: [], state: 'active', place: { kind: 'project', id: 'P-1' } }]);
    http.expectOne('/api/projects/First/morning-round').flush(rounds(dayBefore(today, 1)));
    await settle();
    expect(find('morning-round-text')?.textContent).toContain('Two new bugs.');
    expect(find('morning-round-listen-card')).toBeNull();
    http.expectNone('/api/projects/First/morning-round/speech');

    // The person comes back later, and the member has written.
    const now = Date.now();
    vi.spyOn(Date, 'now').mockReturnValue(now + 61_000);
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    document.dispatchEvent(new Event('visibilitychange'));
    await settle();
    http.expectOne('/api/projects/First/morning-round').flush(rounds(today));
    await settle();
    expect(find('morning-round-listen-card')?.textContent).toContain('Listen to Jordan');
    expect(find('morning-round-listen'), 'no button before the sound is known').toBeNull();
    http.expectOne('/api/projects/First/morning-round/speech').flush({ state: 'ready', members: [
      { instanceId: 'TMI-4', roleId: 'quality-lead', voice: 'v', rate: 1, fixedParts: 1, parts: [{ text: 'Two new bugs.', seconds: 5, levels: [], url: '/s' }] },
    ] });
    await settle();
    expect(find('morning-round-listen')?.textContent?.trim()).toBe('Listen 0:05');
    find('morning-round-listen')!.click();
    expect(play, 'within the click').toHaveBeenCalledTimes(1);
    await settle();
    expect(document.activeElement).toBe(find('morning-round-listen-card'));
    find('morning-round-listen')!.click();
    expect(play, 'a report that plays goes on').toHaveBeenCalledTimes(1);
  });

  it('reads again when the person returns after a while', async () => {
    await open('#/apps/morning-round/first/all');
    expect(answer()).toBe(14);
    await settle();
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    document.dispatchEvent(new Event('visibilitychange'));
    await settle();
    expect(pending()).toEqual([]);
    const now = Date.now();
    vi.spyOn(Date, 'now').mockReturnValue(now + 61_000);
    document.dispatchEvent(new Event('visibilitychange'));
    await settle();
    expect(pending().length).toBe(13);
  });
});
