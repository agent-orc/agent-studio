import { cardNow } from '../card-now/card-now.model';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import type { RunActivityBadge } from '../../../../services/run-activity.util';
import type { TaskInfo } from '../../../../models/task.model';
import { runActivityTone, type StudioTabTriage, type TaskToolbar } from '../../state/task-toolbar.model';
import { TaskHeaderComponent, type TaskRunControl } from './task-header.component';

/**
 * AGT-5021: the Increment 3 task header took over the open task's cluster from
 * the view bar's action strip (AGT-2819). These cases pin what it renders for
 * the shell's toolbar view model, what each control emits, and the rename.
 */
function info(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return {
    id: 'task-1',
    key: 'AGT-1',
    taskKey: 'ws::task-1',
    title: 'A task',
    state: '5-human-review',
    order: 1,
    agent: 'claude',
    createdAt: '2026-09-16T12:00:00Z',
    watchPath: 'ws',
    projectName: 'demo',
    folderPath: '/tmp/task-1',
    lastActivity: '2026-09-16T12:00:00Z',
    ...overrides,
  } as TaskInfo;
}

const NO_TRIAGE: StudioTabTriage = {
  hasActions: false,
  primaryId: null,
  primaryLabel: '',
  primaryTooltip: '',
  awaitingGit: false,
  blockedByIntegration: false,
  actingId: null,
  menuItems: [],
};

const WITH_PRIMARY: StudioTabTriage = {
  ...NO_TRIAGE,
  hasActions: true,
  primaryId: 'mark-done',
  primaryLabel: 'Accept',
  primaryTooltip: 'Accept (Enter)',
  menuItems: [{ kind: 'row', id: 'delete', label: 'Delete' }],
};

function toolbar(overrides: Partial<TaskToolbar> = {}): TaskToolbar {
  return {
    runActivity: null,
    pager: { position: 0, total: 0, laneState: '5-human-review' },
    laneOptions: [
      { state: '5-human-review', label: 'Human review' },
      { state: '6-completed', label: 'Completed' },
    ],
    triage: NO_TRIAGE,
    ...overrides,
  };
}

interface Overrides {
  info?: TaskInfo;
  toolbar?: TaskToolbar | null;
  mutationsBlocked?: boolean;
  runControl?: TaskRunControl | null;
}

async function build(overrides: Overrides = {}) {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [TaskHeaderComponent],
    providers: [
      provideZonelessChangeDetection(),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(TaskHeaderComponent);
  const shown = overrides.info ?? info();
  fixture.componentRef.setInput('info', shown);
  fixture.componentRef.setInput('now', cardNow({ info: shown, running: false, escalated: false, delivery: null }));
  fixture.componentRef.setInput('toolbar', overrides.toolbar === undefined ? toolbar() : overrides.toolbar);
  fixture.componentRef.setInput('mutationsBlocked', overrides.mutationsBlocked ?? false);
  fixture.componentRef.setInput('runControl', overrides.runControl ?? null);
  fixture.componentInstance.moreInfo.set(true);
  fixture.detectChanges();
  return fixture;
}

function query(fixture: Awaited<ReturnType<typeof build>>, testId: string): HTMLElement | null {
  return fixture.nativeElement.querySelector(`[data-testid="${testId}"]`);
}

afterEach(() => {
  TestBed.resetTestingModule();
});

describe('TaskHeaderComponent - identity', () => {
  it('shows the action and provenance in human review while planning text stays hidden', async () => {
    const fixture = await build({ info: info({ shortVersion: 'Receipts are ready. Please check the latest one.',
      summary: 'Full planning text.', shortVersionGenerated: true }) });
    const text = query(fixture, 'detail-short-version')?.textContent;
    expect(text).toContain('Please check the latest one.');
    expect(text).toContain('Generated');
    expect(text).not.toContain('Full planning text.');
  });

  it('shows just the first sentence when the reader service is unavailable', async () => {
    const fixture = await build({ info: info({ summary: 'People can see each receipt. The schedule follows.' }) });
    expect(query(fixture, 'detail-short-version')?.textContent).toBe('People can see each receipt.');
  });

  it('names the task by key and title as the view title, with its project', async () => {
    const fixture = await build();
    expect(query(fixture, 'task-header-key')?.textContent).toContain('AGT-1');
    expect(query(fixture, 'task-header-title')?.textContent?.trim()).toBe('A task');
    expect(query(fixture, 'task-header-project')?.textContent).toContain('demo');
  });

  it('shows the goal link only for a card with a goal (AGT-5275)', async () => {
    expect(query(await build(), 'task-goal-link')).toBeNull();
    const linked = await build({ info: info({ goal: { key: 'AGT-G12', milestone: 'M2' } }) });
    TestBed.inject(HttpTestingController).expectOne('/api/projects/demo/goals')
      .flush({ items: [{ key: 'AGT-G12', title: 'Cards serve a named undertaking' }] });
    await linked.whenStable();
    expect(query(linked, 'task-goal-key')?.textContent?.trim()).toBe('AGT-G12');
    expect(query(linked, 'task-goal-title')?.textContent?.trim()).toBe('Cards serve a named undertaking');
    expect(query(linked, 'task-goal-milestone')?.textContent).toContain('M2');
  });

  it('marks a concept card and leaves a coding card unmarked', async () => {
    expect(query(await build(), 'detail-mode-badge')).toBeNull();
    const conceptCard = await build({ info: info({ mode: 'concept' }) });
    expect(query(conceptCard, 'detail-mode-badge')?.getAttribute('data-mode')).toBe('concept');
  });

  it.each([
    [{ mode: 'coding', allowWebAccess: true }, true],
    [{ allowWebAccess: true }, true],
    [{ mode: 'planning', allowWebAccess: true }, true],
    [{ mode: 'research', allowWebAccess: true }, false],
    [{ mode: 'research', allowWebAccess: true, cliType: 'gemini' }, true],
    [{ mode: 'coding', allowWebAccess: false }, false],
    [{ mode: 'coding' }, false],
  ] as [Partial<TaskInfo>, boolean][])('says when a run may read the web and change files: %j (AGT-5655)', async (card, shown) => {
    const notice = query(await build({ info: info(card) }), 'detail-web-access');
    expect(notice?.textContent?.trim() ?? null).toBe(shown ? 'This run may read the web and change files.' : null);
  });

  it('shows the review round budget and the recorded spend', async () => {
    const fixture = await build({
      info: info({
        reviewProjection: { roundBudget: { delivered: 2, maximum: 3, spentBy: null } } as TaskInfo['reviewProjection'],
        tokenSummary: { calls: 4, totalTokens: 12_000, estimatedApiCostUsd: 0.5 } as TaskInfo['tokenSummary'],
      }),
    });
    expect(query(fixture, 'task-detail-review-round-budget')?.textContent?.trim()).toBe('Review round 2 of 3');
    expect(query(fixture, 'task-header-usage')?.textContent).toContain('$0.50');
    // AGT-5028: the chip is focusable and opens the usage inspector.
    expect(query(fixture, 'task-header-usage')?.getAttribute('tabindex')).toBe('0');
    expect(query(fixture, 'task-header-usage')?.getAttribute('aria-haspopup')).toBe('dialog');
    expect(query(fixture, 'task-header-usage')?.getAttribute('aria-label')).toBe('Token usage: 12.0k tokens, $0.50');
  });

  it('names the aspect that spent the review round budget', async () => {
    const fixture = await build({
      info: info({
        reviewProjection: { roundBudget: { delivered: 4, maximum: 4, spentBy: 'code-quality' } } as TaskInfo['reviewProjection'],
      }),
    });
    expect(query(fixture, 'task-detail-review-round-budget')?.textContent?.replace(/\s+/g, ' ').trim())
      .toBe('Review round 4 of 4 · code-quality spent the budget');
  });

  it('renames optimistically and reports the save', async () => {
    const fixture = await build();
    const http = TestBed.inject(HttpTestingController);
    const saved: string[] = [];
    fixture.componentInstance.titleSaved.subscribe(() => saved.push('saved'));
    query(fixture, 'task-header-title')!.click();
    fixture.detectChanges();
    const field = query(fixture, 'task-header-title-input') as HTMLInputElement;
    field.value = 'A better task';
    field.dispatchEvent(new Event('input'));
    field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    fixture.detectChanges();
    expect(query(fixture, 'task-header-title')?.textContent?.trim()).toBe('A better task');
    const request = http.expectOne(req => req.method === 'PUT' && req.url.includes('task-1'));
    request.flush({});
    expect(saved).toEqual(['saved']);
  });

  async function rename(fixture: Awaited<ReturnType<typeof build>>, title: string): Promise<void> {
    query(fixture, 'task-header-title')!.click();
    fixture.detectChanges();
    const field = query(fixture, 'task-header-title-input') as HTMLInputElement;
    field.value = title;
    field.dispatchEvent(new Event('input'));
    field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    fixture.detectChanges();
  }

  it('keeps a saved title with its task when the header pages to the next one', async () => {
    const fixture = await build();
    await rename(fixture, 'A better task');
    fixture.componentRef.setInput('info', info({ id: 'task-2', key: 'AGT-2', taskKey: 'ws::task-2', title: 'Another task' }));
    fixture.detectChanges();
    expect(query(fixture, 'task-header-title')?.textContent?.trim()).toBe('Another task');
    TestBed.inject(HttpTestingController).expectOne(req => req.method === 'PUT' && req.url.includes('task-1')).flush({});
  });

  it('restores the previous title when the save fails', async () => {
    const fixture = await build();
    await rename(fixture, 'A better task');
    TestBed.inject(HttpTestingController).expectOne(req => req.method === 'PUT' && req.url.includes('task-1'))
      .flush('nope', { status: 500, statusText: 'Server Error' });
    fixture.detectChanges();
    expect(query(fixture, 'task-header-title')?.textContent?.trim()).toBe('A task');
  });
});

describe('TaskHeaderComponent - run control', () => {
  it('shows why Run is disabled as text beside the button', async () => {
    const fixture = await build({ runControl: { kind: 'run', busy: false, disabledReason: 'Another task in this project is running.' } });
    const reason = query(fixture, 'task-header-run-disabled-reason');
    expect(reason?.textContent?.trim()).toBe('Another task in this project is running.');
    const run = query(fixture, 'task-header-run') as HTMLButtonElement;
    expect(run.disabled).toBe(true);
    expect(run.getAttribute('aria-describedby')).toBe(reason?.id);
  });

  it('shows no reason for an enabled Run', async () => {
    const fixture = await build({ runControl: { kind: 'run', busy: false, disabledReason: null } });
    expect(query(fixture, 'task-header-run-disabled-reason')).toBeNull();
    expect((query(fixture, 'task-header-run') as HTMLButtonElement).disabled).toBe(false);
  });
});

describe('TaskHeaderComponent - pager and lane', () => {
  it('renders no pager or lane choice without the shell toolbar', async () => {
    const fixture = await build({ toolbar: null });
    expect(query(fixture, 'task-header-pager')).toBeNull();
    expect(query(fixture, 'studio-lane-select')).toBeNull();
  });

  it('keeps the picker available until the lane has been measured', async () => {
    expect(query(await build(), 'studio-task-pager-position')?.textContent?.trim()).toBe('Cards');
    const measured = await build({ toolbar: toolbar({ pager: { position: 2, total: 7, laneState: '5-human-review' } }) });
    expect(query(measured, 'studio-task-pager-position')?.textContent?.trim()).toBe('2 of 7');
  });

  it('renders an em dash when the open task has left the captured iteration', async () => {
    const fixture = await build({ toolbar: toolbar({ pager: { position: 0, total: 7, laneState: '5-human-review' } }) });
    expect(query(fixture, 'studio-task-pager-position')?.textContent?.trim()).toBe('– of 7');
  });

  it('emits pager navigation and the way back', async () => {
    const fixture = await build();
    const seen: string[] = [];
    fixture.componentInstance.previousTask.subscribe(() => seen.push('prev'));
    fixture.componentInstance.nextTask.subscribe(() => seen.push('next'));
    fixture.componentInstance.back.subscribe(() => seen.push('back'));
    query(fixture, 'studio-task-prev')!.click();
    query(fixture, 'studio-task-next')!.click();
    query(fixture, 'task-header-back')!.click();
    expect(seen).toEqual(['prev', 'next', 'back']);
  });

  it('adds an option for a lane the dropdown does not list', async () => {
    const fixture = await build({
      info: info({ state: '3-progress' }),
      toolbar: toolbar({ pager: { position: 1, total: 1, laneState: '3-progress' } }),
    });
    const options = Array.from((query(fixture, 'studio-lane-select') as HTMLSelectElement).options).map(option => option.value);
    expect(options).toEqual(['5-human-review', '6-completed', '3-progress']);
  });

  it('shows the run-activity state only when the shell derived one', async () => {
    expect(query(await build(), 'studio-run-activity')).toBeNull();
    const badge = await build({
      toolbar: toolbar({
        runActivity: { kind: 'active', tone: 'active', label: 'Running', tooltip: { title: 'Running now' } } as RunActivityBadge,
      }),
    });
    expect(query(badge, 'studio-run-activity')?.getAttribute('data-run-activity-kind')).toBe('active');
    expect(query(badge, 'studio-run-activity-state')?.getAttribute('data-tone')).toBe('running');
  });

  it('maps run-activity kinds to tones and falls back to neutral', () => {
    expect(runActivityTone('active')).toBe('running');
    expect(runActivityTone('continuing-after-restart')).toBe('running');
    expect(runActivityTone('failed-backoff')).toBe('danger');
    expect(runActivityTone('no-active-run')).toBe('neutral');
    expect(runActivityTone('later-kind')).toBe('neutral');
  });

  it('shows no running host while the run waits for a sign-in (AGT-5481)', async () => {
    const executionLocation = { state: 'remote-running', executionKind: 'remote', runnerId: 'runner-berlin' } as TaskInfo['executionLocation'];
    const tone = (element: Element | null) => element?.querySelector('[data-tone]')?.getAttribute('data-tone');
    const working = await build({ info: info({ state: '3-progress', executionLocation }) });
    expect(tone(query(working, 'studio-execution-location'))).toBe('running');
    TestBed.resetTestingModule();
    const waiting = await build({ info: info({
      state: '3-progress', executionLocation,
      liveStatus: { queue: { kind: 'runner', state: 'capacity-wait' } } as TaskInfo['liveStatus'],
    }) });
    expect(tone(query(waiting, 'studio-execution-location'))).toBe('neutral');
  });

  it('hides the execution-location badge while nothing is executing', async () => {
    const fixture = await build({
      info: info({ executionLocation: { state: 'no-active-execution' } as TaskInfo['executionLocation'] }),
    });
    expect(query(fixture, 'studio-execution-location')).toBeNull();
  });
});

describe('TaskHeaderComponent - actions', () => {
  it('renders no triage cluster while the open task has no actions', async () => {
    expect(query(await build(), 'studio-triage-panel')).toBeNull();
  });

  it('names the primary by its action id and emits its press', async () => {
    const fixture = await build({ toolbar: toolbar({ triage: WITH_PRIMARY }) });
    const primary = query(fixture, 'studio-triage-action-mark-done');
    expect(primary?.textContent?.trim()).toBe('Accept');
    let pressed = 0;
    fixture.componentInstance.triagePrimary.subscribe(() => (pressed += 1));
    primary!.click();
    expect(pressed).toBe(1);
  });

  it('shows an acceptance refusal directly before the held primary (AGT-3704)', async () => {
    const fixture = await build({
      toolbar: toolbar({ triage: { ...WITH_PRIMARY, blockedByIntegration: true, refusal: {
        reason: 'The delivery is not in develop yet.', action: 'override',
        actionLabel: 'Accept with override…', source: 'hold',
      } } }),
    });
    const refusal = query(fixture, 'acceptance-refusal');
    const primary = query(fixture, 'studio-triage-action-mark-done') as HTMLButtonElement;
    expect(refusal?.textContent).toContain('The delivery is not in develop yet.');
    expect(primary.disabled).toBe(true);
    expect(refusal!.compareDocumentPosition(primary) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('keeps the refusal available on the phone (AGT-3830)', async () => {
    vi.stubGlobal('matchMedia', (media: string) => ({
      matches: true, media, addEventListener: () => undefined, removeEventListener: () => undefined,
    }));
    try {
      const fixture = await build({
        toolbar: toolbar({ triage: { ...WITH_PRIMARY, blockedByIntegration: true, refusal: {
          reason: 'The delivery is not in develop yet.', action: 'override',
          actionLabel: 'Accept with override…', source: 'hold',
        } } }),
      });
      expect(query(fixture, 'studio-triage-panel')).not.toBeNull();
      expect(query(fixture, 'acceptance-refusal')).not.toBeNull();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('disables and skeletons the primary while git provenance is still loading', async () => {
    const fixture = await build({ toolbar: toolbar({ triage: { ...WITH_PRIMARY, awaitingGit: true } }) });
    const primary = query(fixture, 'studio-triage-action-mark-done') as HTMLButtonElement;
    expect(primary.disabled).toBe(true);
    expect(primary.getAttribute('data-git-loading')).toBe('true');
    expect(primary.textContent).toContain('Checking git status');
  });

  it('keeps link and log actions available while triage is blocked', async () => {
    const blocked = await build({ toolbar: toolbar({ triage: WITH_PRIMARY }), mutationsBlocked: true });
    expect((query(blocked, 'studio-triage-overflow-btn') as HTMLButtonElement).disabled).toBe(false);
    const fixture = await build({ toolbar: toolbar({ triage: WITH_PRIMARY }) });
    const button = query(fixture, 'studio-triage-overflow-btn') as HTMLButtonElement;
    button.click();
    fixture.detectChanges();
    expect(fixture.componentInstance.overflowOpen()).toBe(true);
    expect(button.getAttribute('aria-expanded')).toBe('true');
    const seen: string[] = [];
    fixture.componentInstance.triageMenuItem.subscribe(event => {
      seen.push(event.id);
      expect(fixture.componentInstance.overflowOpen()).toBe(false);
    });
    fixture.componentInstance.onOverflowItemClick({ id: 'delete' } as never);
    expect(seen).toEqual(['delete']);
  });

  it('offers Run or Stop beside the primary and reports the press', async () => {
    const run = await build({ runControl: { kind: 'run', busy: false, disabledReason: null } });
    const ran: string[] = [];
    run.componentInstance.run.subscribe(() => ran.push('run'));
    query(run, 'task-header-run')!.click();
    expect(ran).toEqual(['run']);

    const stop = await build({ runControl: { kind: 'stop', busy: false, disabledReason: null } });
    stop.componentInstance.stop.subscribe(() => ran.push('stop'));
    query(stop, 'task-header-stop')!.click();
    expect(ran).toEqual(['run', 'stop']);

    const held = await build({ runControl: { kind: 'run', busy: false, disabledReason: 'Another task runs.' } });
    expect((query(held, 'task-header-run') as HTMLButtonElement).disabled).toBe(true);
  });
});

describe('TaskHeaderComponent - short rows (AGT-5859)', () => {
  const REFUSED = toolbar({ triage: { ...WITH_PRIMARY, refusal: {
    reason: 'The requirement-fit review returned concerns.', action: 'review-again', actionLabel: 'Review again',
    source: 'server', replacesAccept: true, secondaryAction: { action: 'override', actionLabel: 'Accept with a reason…' },
  } } });

  async function at(width: number, overrides: Overrides) {
    let report: (entries: { contentRect: { width: number } }[]) => void = () => undefined;
    vi.stubGlobal('ResizeObserver', class {
      constructor(callback: typeof report) { report = callback; }
      observe() { /* reported below */ }
      unobserve() { /* unused */ }
      disconnect() { /* unused */ }
    });
    try {
      const fixture = await build(overrides);
      report([{ contentRect: { width } }]);
      fixture.detectChanges();
      return fixture;
    } finally {
      vi.unstubAllGlobals();
    }
  }
  const menuIds = (fixture: Awaited<ReturnType<typeof build>>) =>
    fixture.componentInstance.moreItems().flatMap(item => item.kind === 'row' ? [item.id] : []);

  it('moves the secondary action and Reading mode into More actions when a reason needs the room', async () => {
    const fixture = await at(812, { toolbar: REFUSED });
    expect(query(fixture, 'acceptance-refusal-override')).toBeNull();
    expect(query(fixture, 'task-reading-mode')).toBeNull();
    expect(query(fixture, 'acceptance-refusal-action')?.textContent).toContain('Review again');
    expect(menuIds(fixture).slice(0, 2)).toEqual(['refusal-secondary', 'reading-mode']);
    expect(query(fixture, 'task-state')?.textContent?.trim()).toBe('You decide');
    expect(query(fixture, 'task-state')?.getAttribute('aria-label')).toContain('You decide: accept or send back');

    fixture.componentInstance.onOverflowItemClick({ id: 'refusal-secondary' } as never);
    fixture.detectChanges();
    await fixture.whenStable();
    expect(document.querySelector('[data-testid="acceptance-refusal-form"]')).not.toBeNull();
  });

  it('keeps every action in the row when it is wide or nothing is held', async () => {
    const wide = await at(1068, { toolbar: REFUSED });
    expect(query(wide, 'acceptance-refusal-override')).not.toBeNull();
    expect(menuIds(wide)).not.toContain('refusal-secondary');
    const calm = await at(812, { toolbar: toolbar({ triage: WITH_PRIMARY }) });
    expect(query(calm, 'task-reading-mode')).not.toBeNull();
    expect(menuIds(calm)).not.toContain('reading-mode');
  });
});
