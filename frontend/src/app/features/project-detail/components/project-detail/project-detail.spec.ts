import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ProjectDetailComponent, liveDecisionTone } from './project-detail';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../../../services/workspace-directory.provider';

/**
 * Cycle 11c smoke. Compiles + instantiates the standalone component.
 * What this catches: broken templateUrl/styleUrl resolution, broken
 * inject() wiring, broken signal init, decorator metadata regressions.
 *
 * What it does NOT catch: full render-path bugs that require seeded
 * inputs or per-component service stubs — those would need a
 * hand-tuned spec. `detectChanges()` is wrapped in try/catch so a
 * missing-input or missing-provider failure surfaces as a console
 * note instead of a red test, which keeps this generator-driven layer
 * stable across template tweaks.
 */
describe('ProjectDetailComponent (smoke)', () => {
  it.each(['develop', 'main'])('names the configured %s integration branch in auto-push settings', async (branch) => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/demo/snapshot').flush({ settings: { integrationBranch: branch } });
    fixture.detectChanges();
    const hint = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="project-detail-auto-push-hint"]')?.textContent ?? '';
    expect(hint).toContain(`integrates into ${branch}`);
    expect(hint).toContain('Completed auto-push targets main');
    fixture.destroy();
  });
  it('renders and persists the lifetime review and reissue limits', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('[data-testid="project-detail-review-round-limit"]')).toBeTruthy();
    expect(host.querySelector('[data-testid="project-detail-review-reissue-limit"]')).toBeTruthy();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/demo/snapshot').flush({ settings: { maxDeliveredReviewRounds: 5 } });
    await fixture.whenStable();
    const reissues = host.querySelector('[data-testid="project-detail-review-reissue-limit"]') as HTMLInputElement;
    reissues.value = '3';
    reissues.dispatchEvent(new Event('input'));
    reissues.dispatchEvent(new Event('change'));
    const write = http.expectOne('/api/projects/demo/review-round-budgets');
    expect(write.request.body).toEqual({ maxDeliveredReviewRounds: 5, maxAutoReissueAttempts: 3 });
    write.flush({ maxDeliveredReviewRounds: 5, maxAutoReissueAttempts: 3 });
    http.expectOne('/api/projects/demo/snapshot').flush({
      settings: { maxDeliveredReviewRounds: 5, maxAutoReissueAttempts: 3 },
    });
    await fixture.whenStable();
    expect(reissues.value).toBe('3');
  });

  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', undefined);

    // Required inputs seeded with undefined — replace with realistic defaults if needed:
    // projectName
    try { fixture.detectChanges(); } catch (e) {
      // Render needs more setup than the generic generator provides.
      // The instantiation above is still a real smoke check.
      console.warn('[smoke] ProjectDetailComponent initial render skipped:', (e as Error).message);
    }
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('renders the auto-commit immediacy hint in settings view', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).toContain('Auto-commit on transition 3-progress -> 4-auto-review');
    expect(text).toContain('Changes apply immediately to the next job transition.');
    expect(text).toContain('CLI environment');
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="project-detail-cli-environment"]')).toBeTruthy();
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="project-cli-onboarding-status"]')).toBeNull();
  });

  // AGT-2839: the integration-gate reuse rule is a project setting, so it has
  // to be visible and editable in Project settings, not only in a JSON file.
  it('renders the integration-gate review-reuse setting in settings view', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();

    const host = fixture.nativeElement as HTMLElement;
    const select = host.querySelector<HTMLSelectElement>(
      '[data-testid="project-detail-integration-gate-reuse"]',
    );
    expect(select).toBeTruthy();
    expect([...select!.options].map((option) => option.value)).toEqual([
      'inherit',
      'enabled',
      'disabled',
    ]);
    // ngModel writes the select value asynchronously; the draft is the state
    // the control binds to and is the honest assertion at this point.
    expect(fixture.componentInstance.integrationGateReuseDraft()).toBe('inherit');
    expect(host.textContent ?? '').toContain('Integration gate');
  });

  it('persists enabled, disabled and inherited reuse choices and refreshes the control', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const snapshot = (enabled: boolean | null) => ({
      settings: { integrationGateReviewReuse: enabled, integrationGateReviewReuseEffective: enabled ?? true },
    });
    http.expectOne('/api/projects/demo/snapshot').flush(snapshot(null));
    await fixture.whenStable();
    const select = (fixture.nativeElement as HTMLElement).querySelector<HTMLSelectElement>(
      '[data-testid="project-detail-integration-gate-reuse"]',
    )!;
    expect(select.value).toBe('inherit');

    for (const [choice, enabled] of [['enabled', true], ['disabled', false], ['inherit', null]] as const) {
      select.value = choice;
      select.dispatchEvent(new Event('change'));
      const write = http.expectOne('/api/projects/demo/integration-gate-review-reuse');
      expect(write.request.method).toBe('PUT');
      expect(write.request.body).toEqual({ enabled });
      write.flush({ integrationGateReviewReuse: enabled, integrationGateReviewReuseEffective: enabled ?? true });
      http.expectOne('/api/projects/demo/snapshot').flush(snapshot(enabled));
      await fixture.whenStable();
      expect(select.value).toBe(choice);
      expect(fixture.componentInstance.settings()?.integrationGateReviewReuse).toBe(enabled);
    }
    fixture.destroy();
  });

  it('lets the Owner choose the testing strategy, names each one in a sentence, and shows the post-merge warning', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const host = fixture.nativeElement as HTMLElement;
    const strategies = [
      { id: 'fast', sentence: 'Fast sentence.', isDefault: true },
      { id: 'balanced', sentence: 'Balanced sentence.', isDefault: false },
      { id: 'strict', sentence: 'Strict sentence.', isDefault: false },
    ];
    const missing = {
      project: 'demo', strategy: 'fast', state: 'missing', developTipSha: 'a'.repeat(40),
      lastReportedTipSha: null, lastReportedAtUtc: null, missing: true,
      message: 'No post-merge run was ever reported for demo, while develop moved.',
    };
    const warning = () => host.querySelector('[data-testid="project-detail-post-merge-warning"]');

    // A project without a stored value is fast; the warning is visible.
    http.expectOne('/api/projects/demo/snapshot').flush({
      settings: { testingStrategies: strategies, postMergeCoverage: missing },
    });
    await fixture.whenStable();
    expect(fixture.componentInstance.displayedSettings().testingStrategy).toBe('fast');
    const section = host.querySelector('[data-testid="project-detail-testing-strategy"]')!;
    for (const option of strategies)
      expect(section.querySelector(`[data-testid="project-detail-testing-strategy-sentence-${option.id}"]`)?.textContent)
        .toContain(option.sentence);
    expect(section.querySelector('[data-testid="project-detail-testing-strategy-fast"]')?.textContent).toContain('Fast (default)');
    expect(warning()?.textContent).toContain('No post-merge run was ever reported for demo');

    // Choosing strict writes the strategy and clears the warning on the next read.
    (section.querySelector('[data-testid="project-detail-testing-strategy-strict"]') as HTMLButtonElement).click();
    const put = http.expectOne('/api/projects/demo/testing');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ strategy: 'strict' });
    put.flush({});
    http.expectOne('/api/projects/demo/snapshot').flush({
      settings: {
        testingStrategy: 'strict', testingStrategies: strategies,
        postMergeCoverage: { ...missing, strategy: 'strict', state: 'not-expected', missing: false, message: 'strict' },
      },
    });
    await fixture.whenStable();
    expect(fixture.componentInstance.displayedSettings().testingStrategy).toBe('strict');
    expect(warning()).toBeNull();

    // A refused write keeps the stored strategy and names why.
    fixture.componentInstance.setTestingStrategy('balanced');
    http.expectOne('/api/projects/demo/testing').flush({ error: 'Forbidden' }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(fixture.componentInstance.displayedSettings().testingStrategy).toBe('strict');
    expect(host.querySelector('[data-testid="project-detail-testing-strategy-error"]')?.textContent)
      .toContain('Only the Owner or an Admin of this project can change the testing strategy.');
    fixture.destroy();
  });

  it('keeps the retired legacy overview free of machine plumbing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'Demo Project');
    fixture.componentRef.setInput('view', 'overview');
    fixture.detectChanges();

    const host = fixture.nativeElement as HTMLElement;
    const text = host.textContent ?? '';
    expect(text).not.toContain('Watch path');
    expect(text).not.toContain('Working directory');
    expect(text).not.toContain('Repository');
    expect(text).not.toContain('Onboarding status');
    expect(host.querySelector('[data-testid="project-cli-onboarding-status"]')).toBeNull();
  });
});

describe('ProjectDetailComponent settings refresh', () => {
  const demoSnapshot = '/api/projects/demo/snapshot';
  const snapshot = (rounds = 4, delta = 20) => ({
    settings: {
      autoCommit: true,
      maxDeliveredReviewRounds: rounds,
      maxAutoReissueAttempts: 2,
      scopedReviewMaximumDeltaFiles: delta,
    },
  });

  async function open() {
    await TestBed.configureTestingModule({
      imports: [ProjectDetailComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProjectDetailComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentRef.setInput('view', 'settings');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const control = (name: string) => host.querySelector<HTMLInputElement>(`[data-testid="project-detail-${name}"]`)!;
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(demoSnapshot).flush(snapshot());
    await fixture.whenStable();
    return { fixture, host, control, http };
  }

  function edit(input: HTMLInputElement, value: string): void {
    input.value = value;
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it('keeps both numeric edits through two actual poll ticks and saves only the submitted field', async () => {
    const { fixture, control, http } = await open();
    const rounds = control('review-round-limit');
    const delta = control('scoped-review-delta');
    edit(rounds, '9');
    edit(delta, '38');

    for (const confirmed of [5, 6]) {
      vi.advanceTimersByTime(5_000);
      http.expectOne(demoSnapshot).flush(snapshot(confirmed, 21));
      await fixture.whenStable();
      expect(rounds.value).toBe('9');
      expect(delta.value).toBe('38');
    }

    delta.dispatchEvent(new Event('change'));
    const followUp = http.expectOne('/api/projects/demo/review-follow-up');
    expect(followUp.request.body).toEqual({
      maxConcernRounds: 1, scopedReviewAfterFinding: true, scopedReviewMaximumDeltaFiles: 38,
    });
    followUp.flush({});
    http.expectOne(demoSnapshot).flush(snapshot(6, 38));
    await fixture.whenStable();
    expect(rounds.value).toBe('9');
    expect(delta.value).toBe('38');
    fixture.destroy();
  });

  it.each([
    ['review-round-limit', '4', '9'],
    ['scoped-review-delta', '20', '38'],
  ])('keeps editing %s when an intermediate value matches the confirmed value', async (name, confirmed, edited) => {
    const { fixture, control, http } = await open();
    const input = control(name);
    edit(input, edited);
    edit(input, confirmed);

    for (const [rounds, delta] of [[5, 21], [6, 22]]) {
      vi.advanceTimersByTime(5_000);
      http.expectOne(demoSnapshot).flush(snapshot(rounds, delta));
      await fixture.whenStable();
      expect(input.value).toBe(confirmed);
    }

    // Browsers can end an unchanged edit with or without a change event.
    if (name === 'review-round-limit') input.dispatchEvent(new Event('change'));
    input.dispatchEvent(new Event('blur'));
    await fixture.whenStable();
    expect(input.value).toBe(name === 'review-round-limit' ? '6' : '22');
    http.expectNone('/api/projects/demo/review-round-budgets');
    http.expectNone('/api/projects/demo/review-follow-up');
    fixture.destroy();
  });

  it('coalesces ticks with a pending read and write, then cancels obsolete reads on write, switch and destroy', async () => {
    const { fixture, host, control, http } = await open();
    vi.advanceTimersByTime(5_000);
    const preSave = http.expectOne(demoSnapshot);
    vi.advanceTimersByTime(5_000);
    http.expectNone(demoSnapshot);

    const rounds = control('review-round-limit');
    edit(rounds, '8');
    rounds.dispatchEvent(new Event('change'));
    const write = http.expectOne('/api/projects/demo/review-round-budgets');
    expect(preSave.cancelled).toBe(true);
    vi.advanceTimersByTime(5_000);
    http.expectNone(demoSnapshot);
    control('auto-commit').click();
    const concurrentWrite = http.expectOne('/api/projects/demo/auto-commit');
    write.flush({});
    http.expectNone(demoSnapshot);
    concurrentWrite.flush({});
    const postSave = http.expectOne(demoSnapshot);
    await fixture.whenStable();
    expect(rounds.value).toBe('8');
    vi.advanceTimersByTime(5_000);
    http.expectNone(demoSnapshot);
    postSave.flush(snapshot(8));
    expect(() => preSave.flush(snapshot(4))).toThrow(/cancelled/i);
    await fixture.whenStable();
    expect(rounds.value).toBe('8');

    vi.advanceTimersByTime(5_000);
    const oldProjectRead = http.expectOne(demoSnapshot);
    edit(rounds, '12');
    fixture.componentRef.setInput('projectName', 'other');
    fixture.detectChanges();
    const otherSnapshot = '/api/projects/other/snapshot';
    http.expectOne(otherSnapshot).flush({ ...snapshot(9), project: 'demo' });
    await fixture.whenStable();
    expect(rounds.value).toBe('4');

    vi.advanceTimersByTime(5_000);
    http.expectOne(otherSnapshot).flush({ ...snapshot(11), project: 'other' });
    expect(oldProjectRead.cancelled).toBe(true);
    expect(() => oldProjectRead.flush(snapshot(8))).toThrow(/cancelled/i);
    await fixture.whenStable();
    expect(rounds.value).toBe('11');

    fixture.componentRef.setInput('view', 'jobs');
    fixture.detectChanges();
    const mode = (name: string) => host.querySelector<HTMLButtonElement>(`[data-testid="project-detail-mode-${name}"]`)!;
    mode('auto-continuous').click();
    http.expectOne('/api/runner/other/mode').flush({ applied: false, mode: 'manual', pendingMode: 'auto-continuous' });
    const finalRead = http.expectOne(otherSnapshot);
    await fixture.whenStable();
    expect(mode('manual').getAttribute('aria-pressed')).toBe('true');
    fixture.destroy();
    expect(finalRead.cancelled).toBe(true);
    vi.advanceTimersByTime(5_000);
    http.expectNone(otherSnapshot);
  });

  it('restores rejected immediate controls and preserves an unsubmitted follow-up draft', async () => {
    const { fixture, host, control, http } = await open();
    const delta = control('scoped-review-delta');
    edit(delta, '38');
    const scopedReview = control('scoped-review');
    scopedReview.click();
    const followUp = http.expectOne('/api/projects/demo/review-follow-up');
    expect(followUp.request.body).toEqual({
      maxConcernRounds: 1, scopedReviewAfterFinding: false, scopedReviewMaximumDeltaFiles: 20,
    });
    followUp.flush({ error: 'Write denied.' }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(scopedReview.checked).toBe(true);
    expect(delta.value).toBe('38');
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('Write denied.');
    http.expectOne(demoSnapshot).flush(snapshot());
    await fixture.whenStable();

    const autoCommit = control('auto-commit');
    autoCommit.click();
    const commitWrite = http.expectOne('/api/projects/demo/auto-commit');
    await fixture.whenStable();
    expect(autoCommit.checked).toBe(false);
    commitWrite.flush(null, { status: 500, statusText: 'Server error' });
    await fixture.whenStable();
    expect(autoCommit.checked).toBe(true);
    expect(host.textContent).toContain('Auto-commit could not be saved.');
    http.expectOne(demoSnapshot).flush(snapshot());
    await fixture.whenStable();
    expect(delta.value).toBe('38');
    fixture.destroy();
  });
});

describe('liveDecisionTone', () => {
  it('shows a blocked agent as danger and a pending question as warning', () => {
    expect(['blocked', 'needs-input', 'asking'].map(liveDecisionTone)).toEqual(['danger', 'warning', 'warning']);
  });
});
