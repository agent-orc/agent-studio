import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { MilestoneFilter } from '../models/milestone';
import { FIXTURE_CALLER, fixtureMilestoneList, fixtureMilestones } from '../testing/milestone-fixtures';
import { MilestoneDigestStore } from '../state/milestone-digest.store';
import { fixtureDesignWalkList } from '../testing/design-walk-fixtures';
import { ProgressStoryComponent } from './progress-story';

const PATH = '/api/projects/demo-app/milestones';
const WALKS_PATH = '/api/projects/demo-app/design-walks';

describe('ProgressStoryComponent (AGT-5026)', () => {
  let fixture: ComponentFixture<ProgressStoryComponent>;
  let http: HttpTestingController;
  let root: HTMLElement;
  let milestones = fixtureMilestones();

  beforeEach(async () => {
    milestones = fixtureMilestones();
    TestBed.configureTestingModule({
      imports: [ProgressStoryComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    TestBed.inject(MilestoneDigestStore).setProject('demo-app');
    fixture = TestBed.createComponent(ProgressStoryComponent);
    root = fixture.nativeElement as HTMLElement;
    // The first change detection starts the design walk read (AGT-5057).
    await settle();
    serve();
    await settle();
  });

  afterEach(() => http.verify({ ignoreCancelled: true }));

  /** Answer every open list read from the current fixture state, like the API would. */
  function serve(): void {
    for (const request of http.match(candidate => candidate.url === PATH && candidate.method === 'GET')) {
      if (request.cancelled) continue;
      request.flush(fixtureMilestoneList(milestones, (request.request.params.get('filter') ?? 'all') as MilestoneFilter));
    }
    for (const request of http.match(candidate => candidate.url === WALKS_PATH && candidate.method === 'GET')) {
      if (!request.cancelled) request.flush(fixtureDesignWalkList('demo-app'));
    }
  }

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  const byTestId = (id: string, scope: ParentNode = root) => Array.from(scope.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const text = (id: string, scope: ParentNode = root) => byTestId(id, scope)[0]?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
  const card = (id: string) => root.querySelector<HTMLElement>(`[data-testid="milestone-card"][data-milestone="${id}"]`)!;

  it('shows unread, open course corrections, autonomy share and the code change by area from the summary', () => {
    expect(text('progress-summary-unread')).toBe('2');
    expect(text('progress-summary-corrections')).toBe('1');
    // Records DEC-DEMO-58, -55, -51 by team members and -56, -14 by the owner: 3 of 5.
    expect(text('progress-summary-autonomy')).toBe('60%');
    expect(text('progress-summary-autonomy-detail')).toBe('3 by team members · 2 by the owner');
    expect(byTestId('progress-area-name').map(area => area.textContent!.trim())).toEqual([
      'frontend/src/app/features/board', 'frontend/src/app/features/chat', 'frontend/src/app/features/structure',
      'backend/Features/Operations', 'backend/Features/Concepts', 'docs/design',
    ]);
    const added = byTestId('progress-area-added').map(cell => Number(cell.textContent!.replace(/[^0-9]/g, '')));
    expect(text('progress-areas-total')).toContain(`+${added.reduce((sum, value) => sum + value, 0).toLocaleString('en-US')}`);
  });

  it('lists one entry per design walk of the project below the milestones (AGT-5057)', () => {
    const section = byTestId('design-walks')[0];
    expect(section).toBeDefined();
    expect(byTestId('design-walk', section).map(walk => walk.getAttribute('data-walk')))
      .toEqual(['design-walk-2026-12-11', 'design-walk-2026-12-04']);
    expect(text('design-walk-week', section)).toBe('2026-W50');
    expect(byTestId('design-walk-card', section).map(card => card.getAttribute('data-card'))).toEqual(['DEMO-118', null, 'DEMO-112']);
  });

  it('groups the milestones into day chapters, newest first, with the day numbers', () => {
    const days = byTestId('progress-day');
    expect(days.map(day => day.dataset['date'])).toEqual(['2026-12-13', '2026-12-12', '2026-12-10']);
    expect(byTestId('milestone-card', days[0]).map(entry => entry.dataset['milestone'])).toEqual(['MS-4', 'MS-3']);
    expect(text('progress-day-count', days[0])).toBe('2 milestones');
    expect(text('progress-day-lines', days[0])).toBe('+2,920 / −295 lines');
    expect(text('progress-day-views', days[0])).toBe('2 views changed');
    expect(text('progress-day-usage', days[0])).toBe('812k tok · $5.48 · 2 models: claude-opus-5-5, claude-sonnet-5-5');
  });

  it('renders story, pitch, decision links, decider, second opinion, numbers and usage on a confirmed milestone', () => {
    const confirmed = card('MS-4');
    expect(confirmed.dataset['state']).toBe('confirmed');
    expect(text('milestone-category', confirmed)).toBe('UI');
    expect(text('milestone-decided-by', confirmed)).toBe('Decided by Chief of staff (team member)');
    expect(text('milestone-second-opinion', confirmed)).toBe('Second opinion Quality lead: Agreed');
    expect(text('milestone-story', confirmed)).toContain('never turn red');
    expect(text('milestone-pitch', confirmed)).toContain('released DEC-DEMO-55');
    expect(byTestId('milestone-decision', confirmed).map(link => link.getAttribute('href'))).toEqual([
      '#/decisions/DEC-DEMO-58', '#/decisions/DEC-DEMO-55', '#/decisions/DEC-DEMO-56',
    ]);
    expect(text('milestone-views-changed', confirmed)).toBe('2');
    expect(text('milestone-files', confirmed)).toBe('12');
    expect(text('milestone-lines', confirmed)).toBe('+1,940 / −185');
    expect(text('milestone-test-lines', confirmed)).toBe('+410 / −12 in 3 files');
    expect(byTestId('milestone-top-file', confirmed)).toHaveLength(4);
    expect(text('milestone-usage', confirmed)).toBe('346k tok · $2.38');
  });

  it('marks a proposed milestone as waiting for the team lead', () => {
    const proposed = card('MS-3');
    expect(proposed.dataset['state']).toBe('proposed');
    expect(proposed.querySelector('[data-testid="milestone-state"]')?.textContent).toContain('Proposed');
    expect(text('milestone-waiting', proposed)).toBe('Proposed by Chronicler · waits for the team lead to confirm it');
    expect(byTestId('milestone-waiting', card('MS-4'))).toHaveLength(0);
  });

  it('shows the before screenshot and loads the live after view of the Studio in a frame', async () => {
    const confirmed = card('MS-4');
    expect(byTestId('milestone-before', confirmed)[0].querySelector('img')?.getAttribute('src')).toBe('/fixture-shots/board-before.png');
    expect(byTestId('milestone-live-frame', confirmed)).toHaveLength(0);
    byTestId('milestone-live-after', confirmed)[0].click();
    await settle();
    const frame = byTestId('milestone-live-frame', confirmed)[0] as HTMLIFrameElement;
    const url = new URL(frame.src);
    expect(url.origin).toBe(window.location.origin);
    expect(url.hash).toBe('#/board');
  });

  it('shows the after screenshot for a view without a route', async () => {
    const confirmed = card('MS-4');
    const select = byTestId('milestone-view-select', confirmed)[0] as HTMLSelectElement;
    select.value = '1';
    select.dispatchEvent(new Event('change'));
    await settle();
    expect(byTestId('milestone-live-after', confirmed)).toHaveLength(0);
    expect(byTestId('milestone-after-shot', confirmed)[0].getAttribute('src')).toBe('/fixture-shots/concept-after.png');
  });

  it('marks a milestone as seen, which lowers the unread count and leaves the state alone', async () => {
    expect(text('milestone-mark-seen', card('MS-4'))).toBe('Mark as seen');
    byTestId('milestone-mark-seen', card('MS-4'))[0].click();
    const post = http.expectOne(`${PATH}/MS-4/seen`);
    milestones = milestones.map(milestone => milestone.id === 'MS-4' ? { ...milestone, seenBy: [FIXTURE_CALLER] } : milestone);
    post.flush(milestones[0]);
    await settle();
    serve();
    await settle();
    expect(text('progress-summary-unread')).toBe('1');
    expect(text('milestone-mark-seen', card('MS-4'))).toBe('Seen');
    expect(card('MS-4').dataset['state']).toBe('confirmed');
  });

  it('sends a course correction, which shows under the card as open', async () => {
    const proposed = card('MS-3');
    byTestId('milestone-course-correction', proposed)[0].click();
    await settle();
    const field = byTestId('milestone-correction-text', proposed)[0] as HTMLTextAreaElement;
    field.value = 'Keep the old chat header.';
    field.dispatchEvent(new Event('input'));
    await settle();
    byTestId('milestone-correction-send', proposed)[0].click();
    const post = http.expectOne(`${PATH}/MS-3/course-corrections`);
    expect(post.request.body).toEqual({ text: 'Keep the old chat header.' });
    milestones = milestones.map(milestone => milestone.id === 'MS-3' ? { ...milestone, courseCorrections: [{
      id: 'CC-1', text: 'Keep the old chat header.', author: FIXTURE_CALLER, at: '2026-12-14T08:00:00Z', state: 'open', decisionRecordKey: 'DEC-DEMO-60',
    }] } : milestone);
    post.flush(milestones[1], { status: 201, statusText: 'Created' });
    await settle();
    serve();
    await settle();
    const after = card('MS-3');
    expect(text('milestone-correction', after)).toContain('Keep the old chat header.');
    expect(text('milestone-correction-state', after)).toContain('Open');
    expect(byTestId('milestone-correction-form', after)).toHaveLength(0);
    expect(after.dataset['state']).toBe('proposed');
    expect(text('progress-summary-corrections')).toBe('2');
  });

  it('changes the list through the API filter', async () => {
    root.querySelector<HTMLButtonElement>('[data-testid="progress-filter-ops"]')!.click();
    await settle();
    const ops = http.match(request => request.url === PATH && request.params.get('filter') === 'ops');
    expect(ops).toHaveLength(1);
    ops[0].flush(fixtureMilestoneList(milestones, 'ops'));
    serve();
    await settle();
    expect(byTestId('milestone-card').map(entry => entry.dataset['milestone'])).toEqual(['MS-2']);
    expect(text('progress-summary-unread')).toBe('2');
  });
});
