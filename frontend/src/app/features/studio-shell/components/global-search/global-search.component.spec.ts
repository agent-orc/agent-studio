import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { laneName } from '../../../../models/lane-presentation';
import type { TaskInfo } from '../../../../models/task.model';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { GlobalSearchComponent } from './global-search.component';
import { GlobalSearchFrame, GlobalSearchItem, GlobalSearchService } from './global-search.service';
import {
  DOSSIER_FIXTURE_KEY,
  dossierChipsIn,
  provideDossierCatalogueStub,
} from '../../../../../testing/dossier-references';

/** Every frame the stub emits is separated by this much fake time. */
const FRAME_MS = 10;
const DEBOUNCE_MS = 250;

function file(name: string, project = 'Studio'): GlobalSearchItem {
  return { domain: 'files', projectName: project, projectColor: '#fff', title: name, subtitle: name, path: name };
}

function repository(projectName: string, completed: number, total: number, files: GlobalSearchItem[]) {
  return { projectName, completed, total, commits: [], files, durationMs: 12, fromCache: true, failedDomains: [] };
}

const TASKS_FRAME: GlobalSearchFrame = { event: 'tasks', data: { items: [], durationMs: 8, error: null } };

/**
 * Stands in for the SSE transport: emits scripted frames one fake-timer tick
 * apart so a spec can observe the palette between them, and records how often
 * the caller aborted.
 */
class StubSearchService {
  frames: GlobalSearchFrame[] = [];
  queries: string[] = [];
  aborts = 0;
  /** Models a repository that has not answered yet: the stream stays open. */
  stallsAfterFrames = false;

  async *stream(query: string, signal: AbortSignal): AsyncGenerator<GlobalSearchFrame> {
    this.queries.push(query);
    signal.addEventListener('abort', () => { this.aborts++; });
    for (const frame of this.frames) {
      await new Promise<void>(resolve => setTimeout(resolve, FRAME_MS));
      if (signal.aborted) return;
      yield frame;
    }
    if (this.stallsAfterFrames) await new Promise<void>(resolve => setTimeout(resolve, 60_000));
  }
}

describe('GlobalSearchComponent', () => {
  let fixture: ComponentFixture<GlobalSearchComponent>;
  let component: GlobalSearchComponent;
  let api: StubSearchService;

  beforeEach(async () => {
    api = new StubSearchService();
    await TestBed.configureTestingModule({
      imports: [GlobalSearchComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: GlobalSearchService, useValue: api },
        provideDossierCatalogueStub(),
      ],
    }).compileComponents();
    fixture = TestBed.createComponent(GlobalSearchComponent);
    component = fixture.componentInstance;
  });

  afterEach(() => {
    component.cancel();
    vi.useRealTimers();
  });

  // AGT-2812: a Dossier result is recognisable in the palette through the same
  // chip and the same resolver prose uses, not a raw key badge.
  it('renders a Dossier result as the shared Dossier chip', async () => {
    vi.useFakeTimers();
    api.frames = [{
      event: 'dossiers',
      data: {
        items: [{
          domain: 'dossiers', projectName: 'Demo', projectColor: '#fff',
          title: 'Decision cards', subtitle: 'decision-pending',
          dossierKey: DOSSIER_FIXTURE_KEY, workbenchId: 'decision-cards',
        }],
        durationMs: 3, error: null,
      },
    }];
    component.open.set(true);
    component.onQuery('decision');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS);
    fixture.detectChanges();

    const chips = dossierChipsIn(fixture.nativeElement as HTMLElement);
    expect(chips).toHaveLength(1);
    expect(chips[0].textContent).toContain(DOSSIER_FIXTURE_KEY);
    expect(chips[0].textContent).toContain('Decision pending');
    // Presentation only: the row itself is the button that opens the Dossier.
    expect(chips[0].querySelector('a')).toBeNull();
  });

  // AGT-3591: a task result names its lane through lane-presentation, not as
  // the raw `5-human-review` slug, and carries the lane's own tone.
  it('renders a task lane badge with the lane name and tone', async () => {
    vi.useFakeTimers();
    fixture.componentRef.setInput('tasks', [
      { taskKey: 'r', key: 'AGT-77', title: 'Review me', projectName: 'P', state: '5-human-review', id: 'r' },
    ] as TaskInfo[]);
    component.open.set(true);
    component.onQuery('AGT-77');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS);
    fixture.detectChanges();

    const badge = (fixture.nativeElement as HTMLElement)
      .querySelector<HTMLElement>('[data-testid="global-search-lane-badge"]');
    expect(badge?.textContent?.trim()).toBe(laneName('5-human-review'));
    expect(badge?.textContent).not.toContain('5-human-review');
    expect(badge?.dataset['laneTone']).toBe('human-review');
  });

  // AGT-3833: the shell owns Ctrl+K, because this palette loads on first use.
  it('closes with Escape and leaves Ctrl+K to the shell', async () => {
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true }));
    expect(component.open()).toBe(false);
    component.open.set(true);
    fixture.detectChanges();
    await fixture.whenStable();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(component.open()).toBe(false);
  });

  it('clears the query when the shell closes the palette from outside', async () => {
    component.open.set(true);
    fixture.detectChanges();
    await fixture.whenStable();
    component.query.set('AGT-77');
    component.open.set(false);
    fixture.detectChanges();
    await fixture.whenStable();
    expect(component.query()).toBe('');
  });

  it('ranks an exact task key before a title match from in-memory board state', () => {
    fixture.componentRef.setInput('tasks', [
      { taskKey: 'a', key: 'AGT-20', title: 'AGT-2034 follow-up', projectName: 'P', state: '2-ready', id: 'a' },
      { taskKey: 'b', key: 'AGT-2034', title: 'Global search', projectName: 'P', state: '3-progress', id: 'b' },
    ] as TaskInfo[]);
    component.query.set('AGT-2034');

    expect(component.taskResults().map(x => x.taskKey)).toEqual(['b', 'a']);
  });

  it('reports each domain separately and appends repository results as they arrive', async () => {
    vi.useFakeTimers();
    api.frames = [
      TASKS_FRAME,
      { event: 'progress', data: { completed: 0, total: 2 } },
      { event: 'repository', data: repository('Studio', 1, 2, [file('a.md')]) },
      { event: 'repository', data: repository('Runner', 2, 2, [file('b.md', 'Runner')]) },
      { event: 'done', data: { durationMs: 40, tasksMs: 8, repositoriesMs: 32, repositories: 2 } },
    ];

    component.onQuery('README');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS);
    // Tasks land first and are reported done while the git domains are still
    // waiting on repositories: that is the whole point of the split.
    expect(component.domains().tasks.status).toBe('done');
    expect(component.domains().files.status).toBe('searching');

    await vi.advanceTimersByTimeAsync(FRAME_MS);
    expect(component.domains().files.total).toBe(2);

    await vi.advanceTimersByTimeAsync(FRAME_MS);
    expect(component.domains().files.completed).toBe(1);
    expect(component.remote().files.map(x => x.path)).toEqual(['a.md']);

    await vi.advanceTimersByTimeAsync(FRAME_MS);
    // Appended after what was already visible, never reordered around it.
    expect(component.remote().files.map(x => x.path)).toEqual(['a.md', 'b.md']);

    await vi.advanceTimersByTimeAsync(FRAME_MS);
    expect(component.domains().files.status).toBe('done');
    expect(component.domains().commits.status).toBe('done');
    expect(component.searching()).toBe(false);
  });

  it('debounces keystrokes and aborts the request in flight', async () => {
    vi.useFakeTimers();
    api.frames = [TASKS_FRAME];

    component.onQuery('RE');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS - 1);
    expect(api.queries).toEqual([]);

    await vi.advanceTimersByTimeAsync(1);
    expect(api.queries).toEqual(['RE']);

    component.onQuery('REA');
    expect(api.aborts).toBe(1);
    expect(component.domains().files.status).toBe('idle');

    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS);
    expect(api.queries).toEqual(['RE', 'REA']);
  });

  it('never asks the backend for a query shorter than two characters', async () => {
    vi.useFakeTimers();

    component.onQuery('R');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS);

    expect(api.queries).toEqual([]);
    expect(component.domains().tasks.status).toBe('idle');
  });

  it('surfaces a calm note once repository search has run for two seconds', async () => {
    vi.useFakeTimers();
    api.frames = [TASKS_FRAME, { event: 'progress', data: { completed: 0, total: 1 } }];
    api.stallsAfterFrames = true;

    component.onQuery('README');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS * 2);
    expect(component.showSlowNotice()).toBe(false);

    await vi.advanceTimersByTimeAsync(2_000);
    expect(component.showSlowNotice()).toBe(true);
    expect(component.elapsedLabel()).toBe('2.0s');
    expect(component.domains().files.status).toBe('searching');
  });

  it('reports a failed repository against the domains it broke', async () => {
    vi.useFakeTimers();
    api.frames = [
      TASKS_FRAME,
      { event: 'progress', data: { completed: 0, total: 1 } },
      { event: 'repository', data: { ...repository('Runner', 1, 1, []), failedDomains: ['commits' as const] } },
      { event: 'done', data: { durationMs: 30, tasksMs: 8, repositoriesMs: 22, repositories: 1 } },
    ];

    component.onQuery('README');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS * 4);

    expect(component.domains().commits.error).toBe('Runner could not be searched.');
    expect(component.domains().files.error).toBeNull();
  });

  it('reports Dossier matches in their own group alongside tasks', async () => {
    vi.useFakeTimers();
    const dossier: GlobalSearchItem = {
      domain: 'dossiers', projectName: 'P', projectColor: '#fff', title: 'Global Orchestrator Watcher',
      subtitle: 'Triggers, recovery authority, and observe-first slices.', dossierKey: 'AGT-W15',
      workbenchId: 'orchestrator-waechter', lane: 'active', phase: 'shaping',
    };
    api.frames = [
      TASKS_FRAME,
      { event: 'dossiers', data: { items: [dossier], durationMs: 6, error: null } },
      { event: 'progress', data: { completed: 0, total: 0 } },
      { event: 'done', data: { durationMs: 10, tasksMs: 8, repositoriesMs: 0, repositories: 0 } },
    ];

    component.onQuery('AGT-W15');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS * 2);

    expect(component.domains().dossiers.status).toBe('done');
    expect(component.remote().dossiers).toEqual([dossier]);
    const group = component.groups().find(g => g.domain === 'dossiers')!;
    expect(group.items).toEqual([dossier]);
  });

  it('opens the Dossier viewer tab when a Dossier result is chosen', () => {
    const tabs = TestBed.inject(StudioTabStateService);
    const open = vi.spyOn(tabs, 'open');
    const dossier: GlobalSearchItem = {
      domain: 'dossiers', projectName: 'P', projectColor: '#fff', title: 'Global Orchestrator Watcher',
      subtitle: 'Summary.', dossierKey: 'AGT-W15', workbenchId: 'orchestrator-waechter',
    };

    component.choose(dossier);

    expect(open).toHaveBeenCalledWith({
      kind: 'workbench', projectName: 'P', workbenchId: 'orchestrator-waechter',
      title: 'Global Orchestrator Watcher', key: 'AGT-W15',
    }, 'new');
  });

  it('puts an exact Dossier key group before task title matches', () => {
    fixture.componentRef.setInput('tasks', [
      { taskKey: 'task', key: 'AGT-1', title: 'Follow-up for AGT-W48', projectName: 'P', state: '2-ready', id: 'task' },
    ] as TaskInfo[]);
    component.query.set('agtw48');
    component.remote.set({
      tasks: [], commits: [], files: [], wiki: [],
      dossiers: [{
        domain: 'dossiers', projectName: 'P', projectColor: '#fff', title: 'Usage panel',
        subtitle: 'Summary', dossierKey: 'AGT-W48', referenceKey: 'AGT-W48', workbenchId: 'usage-panel',
      }],
    });

    expect(component.groups()[0].domain).toBe('dossiers');
    expect(component.flatResults()[0].dossierKey).toBe('AGT-W48');
  });

  it('opens a Wiki result in the Project Hub page reader', () => {
    const tabs = TestBed.inject(StudioTabStateService);
    const open = vi.spyOn(tabs, 'open');

    component.choose({
      domain: 'wiki', projectName: 'P', projectColor: '#fff', title: 'Routing',
      subtitle: 'Recovery', path: 'concepts/routing.md', isWiki: true,
    });

    expect(open).toHaveBeenCalledWith({
      kind: 'hub', projectName: 'P', section: 'wiki',
      wikiTarget: { kind: 'page', relPath: 'concepts/routing.md' },
    }, 'new');
  });

  it('merges indexed task matches the board snapshot does not carry', async () => {
    vi.useFakeTimers();
    fixture.componentRef.setInput('tasks', [
      { taskKey: 'live', key: 'AGT-1', title: 'README rewrite', projectName: 'P', state: '2-ready', id: 'live' },
    ] as TaskInfo[]);
    api.frames = [{ event: 'tasks', data: {
      items: [
        { domain: 'tasks', projectName: 'P', projectColor: '#fff', title: 'README rewrite', subtitle: 'AGT-1', taskKey: 'live' },
        { domain: 'tasks', projectName: 'P', projectColor: '#fff', title: 'Archived work', subtitle: 'mentions README', taskKey: 'archived' },
      ],
      durationMs: 8, error: null,
    } }];

    component.onQuery('README');
    await vi.advanceTimersByTimeAsync(DEBOUNCE_MS + FRAME_MS);

    // The board match stays first and is not duplicated by the indexed copy.
    expect(component.taskResults().map(x => x.taskKey)).toEqual(['live', 'archived']);
  });

  it('keeps an exact indexed task key ahead of local title matches', () => {
    fixture.componentRef.setInput('tasks', [
      { taskKey: 'live', key: 'AGT-1', title: 'Follow-up for AGT2034', projectName: 'P', state: '2-ready', id: 'live' },
    ] as TaskInfo[]);
    component.query.set('AGT2034');
    component.remote.set({
      dossiers: [], wiki: [], commits: [], files: [],
      tasks: [{
        domain: 'tasks', projectName: 'P', projectColor: '#fff', title: 'Archived exact task',
        subtitle: 'archive', taskKey: 'archived', referenceKey: 'AGT-2034',
      }],
    });

    expect(component.taskResults().map(item => item.taskKey)).toEqual(['archived', 'live']);
  });
});
