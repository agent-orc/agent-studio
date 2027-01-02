import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { CardMove, DistributionRound, QuotaOutlookWindow, StepMove } from '../../models/run-distribution';
import { RunDistributionComponent } from './run-distribution';

const OUTLOOK: QuotaOutlookWindow[] = [
  { cliType: 'claude', subscriptionKey: 'acct-1', windowLabel: 'Weekly', usedPct: 95, resetAt: '2026-12-15T12:00:00Z',
    hoursToReset: 2, capPct: 100, codingCapPct: 90, unusedAtResetPoints: 4.6, evidence: 'fresh' },
  { cliType: 'codex', subscriptionKey: null, windowLabel: 'Weekly', usedPct: 12, resetAt: '2026-12-21T00:00:00Z',
    hoursToReset: 134, capPct: 100, codingCapPct: 90, unusedAtResetPoints: null, evidence: 'fresh' },
];

function move(id: string, cardKey: string, until: string): CardMove {
  return { id, cardKey, project: 'PROJ-001', targetCli: 'claude', model: 'claude-opus-5', thinkingLevel: 'high', until,
    endsAtUsedPct: null, roundId: 'r-1', decisionRecordId: 'DEC-INST-12', reason: 'use-before-reset', setBy: 'system',
    setAt: '2026-12-15T10:00:00Z', from: { cliType: 'codex', model: 'gpt-6.2-sol', thinkingLevel: 'high' } };
}

function stepMove(id: string, status = 'active'): StepMove {
  return { id, project: 'PROJ-001', pipelineType: 'task', stepId: 'aspect-code-quality', stepName: 'Code quality', status,
    from: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'high' }, targetCli: 'codex', model: 'gpt-6-sol',
    thinkingLevel: 'medium', until: '2026-12-15T12:00:00Z' };
}

function round(id: string, status: string, applied = true): DistributionRound {
  return { id, at: '2026-12-15T10:00:00Z', trigger: 'quota.reset-headroom', mode: 'rules', status, chooser: 'rules',
    windows: [{ cliType: 'claude', subscriptionKey: 'acct-1', windowLabel: 'weekly', state: 'use-before-reset' }],
    refusedCandidates: [{}, {}], chosenMoves: [
      { action: { kind: 'card-move', subject: 'AGT-1' }, project: 'PROJ-001', moveId: 'm-1', result: 'applied', undo: null },
      { action: { kind: 'card-move', subject: 'AGT-2' }, project: 'PROJ-001', moveId: null, result: 'claimed', undo: null },
    ], skipReason: null, repeats: 0, decisionRecordId: 'DEC-INST-12', applied };
}

function text(root: HTMLElement, testid: string): string {
  return root.querySelector(`[data-testid="${testid}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
}

describe('RunDistributionComponent (AGT-5248)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  async function render(mode = { mode: 'rules', canChange: true }, moves = [move('m-2', 'AGT-2', '2026-12-15T12:00:00Z'), move('m-1', 'AGT-1', '2026-12-15T11:00:00Z')],
    rounds = [round('r-1', 'applied')], steps: StepMove[] = []): Promise<{ fixture: ComponentFixture<RunDistributionComponent>; root: HTMLElement; http: HttpTestingController }> {
    await TestBed.configureTestingModule({
      imports: [RunDistributionComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(RunDistributionComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/cli/quota/outlook').flush(OUTLOOK);
    http.expectOne('/api/quota-distribution/active').flush(moves);
    http.expectOne('/api/quota-distribution/step-moves').flush(steps);
    http.expectOne('/api/quota-distribution/rounds?limit=20').flush(rounds);
    http.expectOne('/api/model-selection/policy/quota-distribution').flush(mode);
    fixture.detectChanges();
    await fixture.whenStable();
    return { fixture, root: fixture.nativeElement as HTMLElement, http };
  }

  function flushRefresh(http: HttpTestingController, moves: CardMove[], rounds: DistributionRound[], steps: StepMove[] = []): void {
    http.expectOne('/api/cli/quota/outlook').flush(OUTLOOK);
    http.expectOne('/api/quota-distribution/active').flush(moves);
    http.expectOne('/api/quota-distribution/step-moves').flush(steps);
    http.expectOne('/api/quota-distribution/rounds?limit=20').flush(rounds);
    http.expectOne('/api/model-selection/policy/quota-distribution').flush({ mode: 'rules', canChange: true });
  }

  it('shows each window with the state the latest round gave it, and the moves soonest expiry first', async () => {
    const { root } = await render();
    const windows = [...root.querySelectorAll('[data-testid="distribution-window-row"]')].map(row => row.textContent!.replace(/\s+/g, ' '));
    expect(windows[0]).toContain('Claude Weekly');
    expect(windows[0]).toContain('95 %');
    expect(windows[0]).toContain('2.0 h');
    expect(windows[0]).toContain('Use before reset');
    expect(windows[0]).toContain('5 pts');
    expect(windows[1]).toContain('Not evaluated');
    expect(windows[1]).toContain('134 h');
    const moves = [...root.querySelectorAll<HTMLElement>('[data-testid="distribution-move-row"]')];
    expect(moves.map(row => row.dataset['moveId'])).toEqual(['m-1', 'm-2']);
    expect(moves[0].textContent).toContain('codex/gpt-6.2-sol/high');
    expect(moves[0].textContent).toContain('claude/claude-opus-5/high');
    expect(moves[0].querySelector('a.run-link')?.getAttribute('href')).toBe('#/decisions/DEC-INST-12');
    expect(text(root, 'distribution-round-row')).toContain('1 / 2');
  });

  it('undoes one move, hides it at once and reads the moves again', async () => {
    const { fixture, root, http } = await render();
    root.querySelector<HTMLButtonElement>('[data-move-id="m-1"] [data-testid="distribution-move-undo"]')!.click();
    fixture.detectChanges();
    expect(root.querySelector<HTMLButtonElement>('[data-move-id="m-1"] [data-testid="distribution-move-undo"]')!.disabled).toBe(true);
    const undo = http.expectOne('/api/quota-distribution/moves/m-1/undo');
    expect(undo.request.method).toBe('POST');
    undo.flush({ ...move('m-1', 'AGT-1', '2026-12-15T11:00:00Z'), endReason: 'undone' });
    fixture.detectChanges();
    expect([...root.querySelectorAll<HTMLElement>('[data-testid="distribution-move-row"]')].map(row => row.dataset['moveId'])).toEqual(['m-2']);
    flushRefresh(http, [move('m-2', 'AGT-2', '2026-12-15T12:00:00Z')], [round('r-1', 'applied')]);
    fixture.detectChanges();
    expect(text(root, 'distribution-moves-count')).toBe('1');
  });

  it('keeps a move whose undo failed and names the reason', async () => {
    const { fixture, root, http } = await render();
    root.querySelector<HTMLButtonElement>('[data-move-id="m-2"] [data-testid="distribution-move-undo"]')!.click();
    http.expectOne('/api/quota-distribution/moves/m-2/undo').flush(null, { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    expect(root.querySelectorAll('[data-testid="distribution-move-row"]')).toHaveLength(2);
    expect(text(root, 'distribution-error')).toContain('Could not undo the move of AGT-2: not found');
  });

  it('undoes an applied round and offers no undo for a shadow or undone round', async () => {
    const { fixture, root, http } = await render(undefined, [], [round('r-2', 'recorded', false), round('r-1', 'applied'), round('r-0', 'undone')]);
    const buttons = root.querySelectorAll<HTMLButtonElement>('[data-testid="distribution-round-undo"]');
    expect(buttons).toHaveLength(1);
    buttons[0].click();
    http.expectOne('/api/quota-distribution/rounds/r-1/undo').flush({ error: 'round-undo-incomplete', round: null }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();
    expect(text(root, 'distribution-error')).toContain('round-undo-incomplete');
    flushRefresh(http, [], [round('r-1', 'applied')]);
  });

  it('switches the mode for a settings writer', async () => {
    const { fixture, root, http } = await render({ mode: 'shadow', canChange: true });
    root.querySelector<HTMLButtonElement>('[data-testid="distribution-mode-rules"]')!.click();
    const put = http.expectOne('/api/model-selection/policy/quota-distribution');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ mode: 'rules' });
    put.flush({ mode: 'rules' });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="distribution-mode-rules"]')?.getAttribute('aria-pressed')).toBe('true');
    expect(text(root, 'distribution-mode-description')).toContain('rule plan');

    // A later read wins over the local switch, for example after another Owner switched again.
    root.querySelector<HTMLButtonElement>('[data-move-id="m-1"] [data-testid="distribution-move-undo"]')!.click();
    http.expectOne('/api/quota-distribution/moves/m-1/undo').flush(move('m-1', 'AGT-1', '2026-12-15T11:00:00Z'));
    http.expectOne('/api/cli/quota/outlook').flush(OUTLOOK);
    http.expectOne('/api/quota-distribution/active').flush([]);
    http.expectOne('/api/quota-distribution/step-moves').flush([]);
    http.expectOne('/api/quota-distribution/rounds?limit=20').flush([]);
    http.expectOne('/api/model-selection/policy/quota-distribution').flush({ mode: 'team', canChange: true });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="distribution-mode-team"]')?.getAttribute('aria-pressed')).toBe('true');
  });

  it('shows the mode read-only to a session without settings write', async () => {
    const { root } = await render({ mode: 'team', canChange: false });
    expect(root.querySelector('[data-testid="distribution-mode-rules"]')).toBeNull();
    expect(text(root, 'distribution-mode-value')).toBe('Team');
  });

  it('states counts and empty lists only from an answer, and reads again after a failure (AGT-5403)', async () => {
    TestBed.configureTestingModule({
      imports: [RunDistributionComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(RunDistributionComponent);
    const root = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    const paths = ['/api/cli/quota/outlook', '/api/quota-distribution/active', '/api/quota-distribution/step-moves',
      '/api/quota-distribution/rounds?limit=20', '/api/model-selection/policy/quota-distribution'];
    const nothingClaimed = () => {
      expect(root.querySelectorAll('.run-count')).toHaveLength(0);
      expect(root.textContent).not.toMatch(/No card is moved|No review step is moved|No round recorded|No provider reports/);
    };
    fixture.detectChanges();
    expect(root.querySelectorAll('[data-testid="first-load-skeleton"]')).toHaveLength(5);
    nothingClaimed();

    paths.forEach(path => http.expectOne(path).flush('down', { status: 500, statusText: 'Error' }));
    fixture.detectChanges();
    expect(root.querySelectorAll('[data-testid="first-load-failed"]')).toHaveLength(5);
    nothingClaimed();
    // Without earlier values there is no time to name.
    expect(root.querySelector('[data-testid="distribution-stale"]')).toBeNull();

    root.querySelectorAll<HTMLButtonElement>('[data-testid="first-load-retry"]').forEach(button => button.click());
    paths.slice(0, 4).forEach(path => http.expectOne(path).flush([]));
    http.expectOne(paths[4]).flush({ mode: 'rules', canChange: false });
    fixture.detectChanges();
    expect(text(root, 'distribution-moves-count')).toBe('0');
    expect(text(root, 'distribution-moves-empty')).toBe('No card is moved.');
    expect(text(root, 'distribution-steps-empty')).toBe('No review step is moved.');
  });

  it('shows card and step moves in their groups and undoes a step move (AGT-5440)', async () => {
    const { fixture, root, http } = await render(undefined, [move('m-1', 'AGT-1', '2026-12-15T11:00:00Z')], undefined,
      [stepMove('s-0', 'restored'), stepMove('s-1')]);
    expect(root.querySelectorAll('[data-testid="distribution-move-row"]')).toHaveLength(1);
    expect(root.querySelectorAll('[data-testid="distribution-step-row"]')).toHaveLength(1);
    expect(text(root, 'distribution-moves-count')).toBe('2');
    const row = text(root, 'distribution-step-row');
    expect(row).toContain('Code quality PROJ-001');
    expect(row).toContain('claude/claude-opus-5-5/high → codex/gpt-6-sol/medium');
    expect(row).toContain('15 Dec, 12:00 UTC');

    const button = (): HTMLButtonElement => root.querySelector<HTMLButtonElement>('[data-testid="distribution-step-undo"]')!;
    button().click();
    fixture.detectChanges();
    expect(button().disabled).toBe(true);
    expect(button().dataset['pendingLabel']).toBe('Undoing…');
    http.expectOne('/api/quota-distribution/step-moves/s-1/undo').flush(null, { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    expect(button().disabled).toBe(false);
    expect(text(root, 'distribution-error')).toContain('Could not undo the move of Code quality in PROJ-001: not found');

    button().click();
    const undo = http.expectOne('/api/quota-distribution/step-moves/s-1/undo');
    expect(undo.request.method).toBe('POST');
    undo.flush(stepMove('s-1', 'restored'));
    fixture.detectChanges();
    expect(text(root, 'distribution-steps-empty')).toBe('No review step is moved.');
    expect(root.querySelector('[data-testid="distribution-error"]')).toBeNull();
    flushRefresh(http, [move('m-1', 'AGT-1', '2026-12-15T11:00:00Z')], [], [stepMove('s-1', 'restored')]);
    fixture.detectChanges();
    expect(text(root, 'distribution-steps-empty')).toBe('No review step is moved.');
    expect(text(root, 'distribution-moves-count')).toBe('1');
  });

  describe('during minute refreshes (AGT-5440)', () => {
    const URLS = ['/api/cli/quota/outlook', '/api/quota-distribution/active', '/api/quota-distribution/step-moves',
      '/api/quota-distribution/rounds?limit=20', '/api/model-selection/policy/quota-distribution'];

    function failAll(http: HttpTestingController): void {
      for (const url of URLS) http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
    }

    afterEach(() => vi.useRealTimers());

    it('keeps the saved mode when a poll started before the save answers late', async () => {
      vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
      const { fixture, root, http } = await render({ mode: 'shadow', canChange: true });
      vi.advanceTimersByTime(60_000);
      for (const url of URLS.slice(0, 4)) http.expectOne(url).flush([]);
      const poll = http.expectOne(URLS[4]);

      root.querySelector<HTMLButtonElement>('[data-testid="distribution-mode-rules"]')!.click();
      http.expectOne(URLS[4]).flush({ mode: 'rules' });
      if (!poll.cancelled) poll.flush({ mode: 'shadow', canChange: true });
      fixture.detectChanges();
      expect(root.querySelector('[data-testid="distribution-mode-rules"]')?.getAttribute('aria-pressed')).toBe('true');

      vi.advanceTimersByTime(60_000);
      for (const url of URLS.slice(0, 4)) http.expectOne(url).flush([]);
      http.expectOne(URLS[4]).flush({ mode: 'team', canChange: true });
      fixture.detectChanges();
      expect(root.querySelector('[data-testid="distribution-mode-team"]')?.getAttribute('aria-pressed')).toBe('true');
    });

    it('keeps the last values with their time until a read succeeds', async () => {
      vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'], now: new Date('2026-12-15T05:41:20Z') });
      const { fixture, root, http } = await render({ mode: 'shadow', canChange: true }, undefined, undefined, [stepMove('s-1')]);
      expect(root.querySelector('[data-testid="distribution-stale"]')).toBeNull();
      root.querySelector<HTMLButtonElement>('[data-testid="distribution-mode-rules"]')!.click();
      http.expectOne(URLS[4]).flush({ mode: 'rules' });

      for (let failures = 0; failures < 2; failures++) {
        vi.advanceTimersByTime(60_000);
        failAll(http);
        fixture.detectChanges();
        expect(text(root, 'distribution-stale')).toBe('Not refreshed since 05:41 UTC. The last values are shown.');
        expect(root.querySelectorAll('[data-testid="distribution-window-row"]')).toHaveLength(2);
        expect(root.querySelectorAll('[data-testid="distribution-move-row"]')).toHaveLength(2);
        expect(root.querySelectorAll('[data-testid="distribution-step-row"]')).toHaveLength(1);
        // The mode read before the switch does not come back.
        expect(root.querySelector('[data-testid="distribution-mode-rules"]')?.getAttribute('aria-pressed')).toBe('true');
      }

      vi.advanceTimersByTime(60_000);
      flushRefresh(http, [], [], [stepMove('s-1')]);
      fixture.detectChanges();
      expect(root.querySelector('[data-testid="distribution-stale"]')).toBeNull();
      expect(root.querySelectorAll('[data-testid="distribution-step-row"]')).toHaveLength(1);
    });
  });
});
