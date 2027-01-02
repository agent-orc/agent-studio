import { cardFigures, emptyCardFigures } from './components/card-figures/testing/card-figures-fixtures';
import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { signal } from '@angular/core';
import { Subject, of, throwError } from 'rxjs';
import { vi } from 'vitest';
import { TaskService } from '../../services/task.service';
import { TaskDetailComponent } from './task-detail';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('TaskDetailComponent (smoke)', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('compiles + instantiates without throwing', async () => {
    // jsdom has no IntersectionObserver; the viewport-deferred blocks need one.
    vi.stubGlobal('IntersectionObserver', class { observe = vi.fn(); unobserve = vi.fn(); disconnect = vi.fn(); });
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    fixture.componentRef.setInput('detail', {
      info: { id: 'task-1', taskKey: 'demo::task-1', title: 'Demo task', state: '2-ready', watchPath: '/workspace', projectName: 'demo' },
      promptMarkdown: 'Build the demo.', promptHistory: [], titleHistory: [], statusMarkdown: null,
      contextUsage: null, log: [], summaryState: null, reviewEvidence: [],
    });
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();

    // AGT-5859: the model is set on Cost, and Delivery owns the release gate.
    const shown = (testId: string) => fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLElement | null;
    fixture.componentInstance.changeModel();
    await fixture.whenStable();
    expect(fixture.componentInstance.activePane()).toBe('cost');
    expect(shown('overview-agent')).not.toBeNull();
    expect(shown('chat-compose-model')?.getAttribute('aria-expanded')).toBe('true');

    const dependents = vi.spyOn(TestBed.inject(TaskService), 'getTaskDependents').mockReturnValue(of([
      { sourceJobId: 'task-2', sourceKey: 'DEMO-2', sourceTitle: 'Waits', sourceState: '2-ready', sourceWatchPath: '/workspace', kind: 'dependsOn', releaseGate: true },
    ]));
    const detail = fixture.componentInstance.detail();
    fixture.componentRef.setInput('detail', { ...detail, info: { ...detail.info, key: 'DEMO-1', state: '6-completed' } });
    fixture.componentInstance.selectPane('delivery');
    await fixture.whenStable();
    expect(dependents).toHaveBeenCalledWith('task-1', 'dependsOn', '/workspace');
    expect(shown('release-gate-toggle')?.textContent).toContain('Release for dependents');
    fixture.componentInstance.selectPane('related');
    await fixture.whenStable();
    expect(shown('overview-agent')).toBeNull();
    expect(shown('release-gate-section')).toBeNull();
  });
});

describe('TaskDetailComponent tests of the card', () => {
  async function open(commits: { sha: string }[]) {
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    fixture.componentRef.setInput('detail', {
      info: { id: 'DEMO-7', taskKey: 'demo::DEMO-7', projectName: 'demo', watchPath: '/demo', state: '5-human-review', commits },
    });
    TestBed.tick();
    const http = TestBed.inject(HttpTestingController);
    const reads = (part: string) => http.match(request => request.url.split('?')[0].endsWith(`/tasks/DEMO-7/${part}`));
    return { fixture, reads, badge: (id: string) => fixture.componentInstance.paneTabs().find(tab => tab.id === id)?.badge };
  }

  it('counts files and tests from the one read of the figures (AGT-5867)', async () => {
    const { reads, badge } = await open([{ sha: 'abcdef12' }]);
    const [figures, ...more] = reads('figures');
    expect(more).toEqual([]);
    figures.flush(cardFigures());
    expect([badge('code'), badge('tests')]).toEqual([85, 118]);
    expect(reads('tests')).toEqual([]);
  });

  it('shows no count for a card without a delivery', async () => {
    const { reads, badge } = await open([]);
    reads('figures')[0].flush(emptyCardFigures());
    expect([badge('code'), badge('tests')]).toEqual([null, null]);
  });

  it('reads the tests when their tab opens', async () => {
    const { fixture, reads } = await open([{ sha: 'abcdef12' }]);
    fixture.componentInstance.selectPane('tests');
    TestBed.tick();
    expect(reads('tests')).toHaveLength(1);
  });
});

describe('TaskDetailComponent pending follow-up line', () => {
  // AGT-2747: a saved follow-up that no run has consumed yet must be visible as
  // one quiet line, so an operator can tell "the steer is waiting" from "the
  // steer is gone" without opening the job folder.
  async function build(pendingIntent: unknown, running: boolean, state = '2-ready') {
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    const component = fixture.componentInstance;
    fixture.componentRef.setInput('detail', {
      info: { id: 'AGT-2747', taskKey: 'ws::AGT-2747', watchPath: '/workspace', state, pendingIntent },
    });
    (component.isRunning as unknown as { set(value: boolean): void }).set(running);
    return fixture;
  }

  it('honours the chosen tab across refresh and resolves an unsupported concept route', async () => {
    const fixture = await build(null, false, '5-human-review');
    const card = fixture.componentInstance;
    expect(card.activePane()).toBe('overview');
    card.selectPane('activity');
    expect(card.activePane()).toBe('activity');
    fixture.componentRef.setInput('detail', { info: { ...card.detail().info, title: 'Updated title' } });
    expect(card.activePane()).toBe('activity');
    fixture.componentRef.setInput('routePane', 'concept');
    expect(card.activePane()).toBe('overview');
  });

  it('shows no Tests count while nobody knows the number (AGT-5859)', async () => {
    const card = (await build(null, false)).componentInstance;
    const commit = { sha: 'a1', filesChanged: 0, files: [] };
    const info = { ...card.detail().info, commit, commits: [commit] };
    expect(card.paneTabs().find(tab => tab.id === 'tests')?.badge).toBeNull();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    fixture.componentRef.setInput('detail', { info });
    expect(fixture.componentInstance.paneTabs().find(tab => tab.id === 'code')?.badge).toBe(0);
    expect(fixture.componentInstance.paneTabs().find(tab => tab.id === 'tests')?.badge).toBeNull();
  });

  it('shows the line while an unconsumed intent sits on the card', async () => {
    const component = (await build({ mode: 'steer', prompt: 'Do not squash.' }, false)).componentInstance;
    expect(component.showPendingFollowUp()).toBe(true);
  });

  it('stays quiet while the task is running', async () => {
    const component = (await build({ mode: 'steer', prompt: 'Do not squash.' }, true)).componentInstance;
    expect(component.showPendingFollowUp()).toBe(false);
  });

  it('stays quiet when no intent is saved', async () => {
    const component = (await build(undefined, false)).componentInstance;
    expect(component.showPendingFollowUp()).toBe(false);
  });

  it.each(['6-completed', '7-archive'])('stays quiet in terminal lane %s', async (state) => {
    const component = (await build({ mode: 'steer', prompt: 'Stale prompt.' }, false, state)).componentInstance;
    expect(component.showPendingFollowUp()).toBe(false);
    expect(component.showQueuedFollowUp()).toBe(false);
  });
});

describe('TaskDetailComponent remote stop path', () => {
  it('treats a connected remote owner as running when no local CLI is active', async () => {
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    fixture.componentRef.setInput('detail', {
      info: {
        id: 'remote-card-slug', taskKey: 'AGT-3160', watchPath: '/workspace',
        state: '3-progress',
        executionLocation: { state: 'remote-running', connectionState: 'connected' },
        runActivity: { kind: 'no-active-run' },
      },
    });
    const component = fixture.componentInstance;
    (component.isRunning as unknown as { set(value: boolean): void }).set(false);
    expect(component.effectiveRunActive()).toBe(true);
    expect(component.canStartJob()).toBe(false);
    expect(component.runControl()).toEqual({ kind: 'stop', busy: false, disabledReason: null });
  });
});

describe('TaskDetailComponent Activity send flow', () => {
  function continueHarness(response = of({ status: 'queued' as const })) {
    const continueJob = vi.fn(() => response);
    const stub = {
      sendSequence: 0,
      mutationsBlocked: signal(false),
      isRunning: signal(false),
      followupPrompt: signal('  Keep the regression focused.  '),
      errorMsg: signal<string | null>(null),
      chatError: signal<string | null>(null),
      continuing: signal(false),
      queuedFollowUp: signal(false),
      savedFollowUp: signal(false),
      detail: () => ({ info: { id: 'AGT-2188', watchPath: '/workspace' } }),
      jobService: { continueJob },
      cliPoll: { appendOptimisticUserMessage: vi.fn(), beginContinuation: vi.fn() },
      sessionEventsPoll: { refresh: vi.fn() },
      showError: vi.fn(() => 'The message could not be sent.'),
    };
    Object.setPrototypeOf(stub, TaskDetailComponent.prototype);
    return { stub, component: stub as unknown as TaskDetailComponent, continueJob };
  }

  it('sends canonical Continue without overriding task or project configuration', () => {
    const { component, stub, continueJob } = continueHarness();

    component.sendChatMessage();

    expect(continueJob).toHaveBeenCalledWith(
      'AGT-2188',
      'Keep the regression focused.',
      '/workspace',
      undefined,
      undefined,
      undefined,
      'continue',
    );
    expect(stub.cliPoll.appendOptimisticUserMessage)
      .toHaveBeenCalledWith('Keep the regression focused.');
    expect(component.followupPrompt()).toBe('');
    expect(component.queuedFollowUp()).toBe(true);
  });

  it('pauses a running task before sending through the same Continue flow', () => {
    const stopped = new Subject<void>();
    const continueJob = vi.fn();
    const stopJob = vi.fn(() => stopped.asObservable());
    const isRunning = signal(true);
    const component = Object.assign(Object.create(TaskDetailComponent.prototype), {
      sendSequence: 0,
      mutationsBlocked: signal(false),
      cliPoll: { stop: () => isRunning.set(false) },
      followupPrompt: signal('Send after pause'),
      continuing: signal(false),
      isRunning,
      errorMsg: signal<string | null>(null),
      chatError: signal<string | null>(null),
      detail: () => ({ info: { id: 'AGT-2188', watchPath: '/workspace' } }),
      jobService: { stopJob },
      continueJob,
      showError: vi.fn(() => 'The message could not be sent.'),
    });

    component.sendChatMessage();

    expect(stopJob).toHaveBeenCalledWith('AGT-2188', '/workspace', 'followup');
    expect(continueJob).not.toHaveBeenCalled();
    expect(component.continuing()).toBe(true);

    stopped.next();
    stopped.complete();

    expect(component.isRunning()).toBe(false);
    expect(continueJob).toHaveBeenCalledOnce();
  });

  it('keeps the draft retryable when the Continue request fails', () => {
    const failure = { status: 503, statusText: 'Unavailable' };
    const { component, stub } = continueHarness(throwError(() => failure));

    component.sendChatMessage();

    expect(component.continuing()).toBe(false);
    expect(component.followupPrompt()).toBe('  Keep the regression focused.  ');
    expect(stub.showError).toHaveBeenCalledWith(failure);
    expect(stub.cliPoll.appendOptimisticUserMessage).not.toHaveBeenCalled();
    expect(component.chatError()).toBe('The message could not be sent.');
  });
});

describe('TaskDetailComponent action in flight (AGT-5867)', () => {
  it('belongs to its card: the next card starts idle and a late answer does not release its action', async () => {
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    const show = (id: string, title = id) => fixture.componentRef.setInput('detail', { info: { id, taskKey: `/workspace::${id}`, title, watchPath: '/workspace', state: '5-human-review' } });
    const card = fixture.componentInstance;
    const accept = { id: 'mark-done', label: 'Accept', intent: { kind: 'move', targetState: '6-completed' } } as const;
    show('AGT-1');
    card.onTriageAction(accept);
    show('AGT-1', 'A refresh of the same card');
    expect(card.triageActingId()).toBe('mark-done');
    show('AGT-2');
    expect(card.triageActingId()).toBeNull();
    card.onTriageAction(accept);
    card.clearTriageActing('/workspace::AGT-1');
    expect(card.triageActingId()).toBe('mark-done');
    card.clearTriageActing('/workspace::AGT-2');
    expect(card.triageActingId()).toBeNull();
    fixture.destroy();
  });
});

describe('TaskDetailComponent Enter shortcut (AGT-3828)', () => {
  // AGT-3796 F1: a document-level Enter ran the card's primary action from any
  // focused button or link in Studio and swallowed that control's own action.
  async function harness() {
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    fixture.componentRef.setInput('detail', {
      info: { id: 'AGT-3828', watchPath: '/workspace', state: '5-human-review' },
    });
    const triggerPrimary = vi.fn();
    fixture.componentInstance.triagePrimaryShortcut.subscribe(triggerPrimary);
    const host = fixture.nativeElement as HTMLElement;
    document.body.appendChild(host);
    const surface = document.createElement('div');
    surface.tabIndex = 0;
    surface.setAttribute('data-detail-keyboard-surface', '');
    host.appendChild(surface);
    const enter = (target: HTMLElement) => {
      const event = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });
      target.dispatchEvent(event);
      return event;
    };
    return { fixture, host, surface, triggerPrimary, enter };
  }

  it('keeps Enter on a Studio shell button for that button', async () => {
    const { fixture, triggerPrimary, enter } = await harness();
    const needsYou = document.createElement('button');
    needsYou.textContent = 'Needs you';
    document.body.appendChild(needsYou);
    try {
      const event = enter(needsYou);
      expect(triggerPrimary).not.toHaveBeenCalled();
      expect(event.defaultPrevented).toBe(false);
    } finally { needsYou.remove(); fixture.destroy(); }
  });

  it('keeps Enter on a button inside the card for that button', async () => {
    const { fixture, surface, triggerPrimary, enter } = await harness();
    const previous = document.createElement('button');
    previous.textContent = 'Previous results';
    surface.appendChild(previous);
    const event = enter(previous);
    expect(triggerPrimary).not.toHaveBeenCalled();
    expect(event.defaultPrevented).toBe(false);
    fixture.destroy();
  });

  it('runs the primary action from the card surface only while no dialog is open', async () => {
    const { fixture, surface, triggerPrimary, enter } = await harness();
    const dialog = document.createElement('section');
    dialog.setAttribute('role', 'dialog');
    document.body.appendChild(dialog);
    try {
      expect(enter(surface).defaultPrevented).toBe(false);
      expect(triggerPrimary).not.toHaveBeenCalled();
      dialog.remove();
      expect(enter(surface).defaultPrevented).toBe(true);
      expect(triggerPrimary).toHaveBeenCalledTimes(1);
    } finally { dialog.remove(); fixture.destroy(); }
  });

  it('runs the primary action after a retained usage dialog closes', async () => {
    const { fixture, surface, triggerPrimary, enter } = await harness();
    const usage = document.createElement('dialog');
    usage.setAttribute('role', 'dialog');
    usage.id = 'studio-usage-detail';
    document.body.appendChild(usage);
    try {
      usage.setAttribute('open', '');
      expect(enter(surface).defaultPrevented).toBe(false);
      expect(triggerPrimary).not.toHaveBeenCalled();
      usage.removeAttribute('open');
      expect(enter(surface).defaultPrevented).toBe(true);
      expect(triggerPrimary).toHaveBeenCalledTimes(1);
    } finally { usage.remove(); fixture.destroy(); }
  });
});

describe('TaskDetailComponent project change (AGT-5439)', () => {
  it('shows the server message of a refused change', () => {
    const errorMsg = signal<string | null>(null);
    const projectChanged = { emit: vi.fn() };
    const message = 'AGT-1 has a running agent (run-7).';
    const component = Object.assign(Object.create(TaskDetailComponent.prototype), {
      detail: () => ({ info: { id: 'AGT-1', watchPath: '/workspace' } }),
      jobService: { changeProject: () => throwError(() => ({ status: 409, error: { error: 'live-run', message } })) },
      errorDialog: { show: vi.fn() },
      errorMsg,
      projectChanged,
    });

    component.onProjectChange('/other');

    expect(errorMsg()).toBe(message);
    expect(projectChanged.emit).not.toHaveBeenCalled();
  });
});
