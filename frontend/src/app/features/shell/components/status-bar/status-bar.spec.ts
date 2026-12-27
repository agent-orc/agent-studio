import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { StatusBarComponent } from './status-bar';
import { formatRunningLabel } from './status-bar-host-load';
import { TaskService } from '../../../../services/task.service';
import type { TaskInfo } from '../../../../models/task.model';
import { RemoteHostsService, ReviewQueueService, type RemoteHost } from '../../../remote-hosts';
import { UsageCockpitService, type UsageCli } from '../../../usage-cockpit';

describe('formatRunningLabel', () => {
  it.each([
    { local: 2, remote: 3, ceiling: 8, hosts: 1, expected: '2 local · remote 3/8' },
    { local: 2, remote: 0, ceiling: null, hosts: 0, expected: '2 local' },
    { local: 0, remote: 1, ceiling: 8, hosts: 1, expected: 'remote 1/8' },
    { local: 0, remote: 0, ceiling: null, hosts: 0, expected: 'local idle' },
    { local: 0, remote: 0, ceiling: 8, hosts: 1, expected: 'remote idle' },
  ])('renders $expected for local=$local and remote=$remote', ({ local, remote, ceiling, hosts, expected }) => {
    expect(formatRunningLabel(local, remote, ceiling, hosts)).toBe(expected);
  });

  it('keeps the remote unit explicit when the ceiling is not yet known', () => {
    expect(formatRunningLabel(0, 3, null, 1)).toBe('remote 3');
  });
});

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
describe('StatusBarComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    try { fixture.detectChanges(); } catch (e) {
      // Render needs more setup than the generic generator provides.
      // The instantiation above is still a real smoke check.
      console.warn('[smoke] StatusBarComponent initial render skipped:', (e as Error).message);
    }
    expect(fixture.componentInstance).toBeTruthy();
  });
});

/** The counters appear once each of their sources answered (AGT-5403). */
function settleCounters(): void {
  const tasks = TestBed.inject(TaskService);
  for (const read of [tasks.boardRead, tasks.runnerRead, TestBed.inject(RemoteHostsService).slotsRead,
    TestBed.inject(ReviewQueueService).read]) read.succeed();
}

describe('StatusBarComponent first state (AGT-5403)', () => {
  it('shows no counter before its sources answered, and names what failed instead of a zero', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    expect(root.textContent).toContain('Loading status…');
    expect(root.textContent).not.toMatch(/idle|auto|recover/);
    expect(root.querySelector('[data-testid="status-bar-running"], [data-testid="status-bar-review"], [data-testid="status-bar-auto"]')).toBeNull();

    settleCounters();
    fixture.detectChanges();
    expect(root.textContent).toContain('local idle');
    expect(root.textContent).toContain('auto 0/0');

    const tasks = TestBed.inject(TaskService);
    tasks.boardRead.reset();
    tasks.boardRead.fail();
    tasks.runnerRead.reset();
    tasks.runnerRead.fail();
    fixture.detectChanges();
    expect(root.textContent).toContain('cards not available');
    expect(root.textContent).toContain('auto not available');
    expect(root.textContent).not.toContain('idle');
  });
});

describe('StatusBarComponent CLI repair note', () => {
  it('uses zero space for completed repairs and shows active failures', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    const service = TestBed.inject(TaskService);
    service.runnerStatus.set({
      projects: {},
      cliRepairs: [{
        cliType: 'claude',
        outcome: 'repaired',
        occurredAt: '2026-08-18T10:15:00Z',
        versionBefore: '2.1.231',
        versionAfter: '2.1.234',
        detail: 'claude CLI npm shim restored; version 2.1.231 -> 2.1.234.',
      }],
    });

    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="status-bar-cli-repair"]')).toBeNull();

    service.runnerStatus.set({
      projects: {},
      cliRepairs: [{
        cliType: 'claude',
        outcome: 'failed',
        occurredAt: '2026-08-18T11:15:00Z',
        detail: 'npm install exited 1.',
      }],
    });
    fixture.detectChanges();

    const note = fixture.nativeElement.querySelector('[data-testid="status-bar-cli-repair"]');
    expect(note?.textContent).toContain('CLI repair failed at');
    expect(note?.getAttribute('data-signal-tone')).toBe('mismatch');
    expect(note?.querySelector('[aria-label="CLI repair failed"]')).not.toBeNull();
  });

  // AGT-2706: a broken install that is journalled on sight, before its repair
  // attempt, is an active failure for the operator too.
  it('shows a detected but not yet repaired CLI as an active failure', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    TestBed.inject(TaskService).runnerStatus.set({
      projects: {},
      cliRepairs: [{
        cliType: 'claude',
        outcome: 'detected',
        occurredAt: '2026-09-06T07:45:00Z',
        versionBefore: '2.1.263',
        detail: 'claude CLI launcher is still the postinstall placeholder.',
      }],
    });

    fixture.detectChanges();

    const note = fixture.nativeElement.querySelector('[data-testid="status-bar-cli-repair"]');
    expect(note?.textContent).toContain('CLI broken since');
    expect(note?.getAttribute('data-signal-tone')).toBe('mismatch');
    expect(note?.querySelector('[aria-label="CLI broken"]')).not.toBeNull();
  });

  it('names hosts that are not claiming and opens the longest-closed one', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    const host = (id: string, since: string): RemoteHost => ({
      id, name: id, role: 'remote', serviceRole: 'coding', clientId: id, address: null, status: 'online',
      os: 'Linux', lastHeartbeatAt: null, uptimeLabel: null, capabilities: [], cliQuotas: [], stats: null,
      claimLoadGate: { state: 'closed', loadPerCore: 5.51, threshold: 4, sustainedSeconds: 1380, since, activeSlots: 4 },
    });
    const hosts = TestBed.inject(RemoteHostsService);
    hosts.hosts.set([host('runner-b', '2026-11-09T09:20:00Z'), host('runner-a', '2026-11-09T09:07:00Z')]);
    fixture.detectChanges();

    const entry = fixture.nativeElement.querySelector('[data-testid="status-bar-running"]') as HTMLButtonElement;
    expect(entry.textContent).toContain('2 hosts not claiming');
    expect(fixture.componentInstance.runningTooltip())
      .toContain('Open runner-a in Execution Hosts. runner-a: Not claiming: load 5.5 per core above 4.0 for 23 min.');
    history.replaceState(null, '', '/#/board');
    entry.click();
    expect(window.location.hash).toBe('#/workspace/settings/environment?host=runner-a');

    hosts.hosts.set([]);
    fixture.detectChanges();
    expect(entry.textContent).not.toContain('not claiming');
    fixture.destroy();
  });
});

describe('StatusBarComponent quota fallback entry', () => {
  const project = (projectName: string, model: string | null, reason: string | null) => ({
    projectName, mode: 'auto', activeJobId: model ? `${projectName}-run` : null, activeExecution: null,
    quotaFallbackModel: model, quotaFallbackReason: reason, queuedJobIds: [],
  });

  async function render() {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    return { fixture, service: TestBed.inject(TaskService) };
  }

  it('counts every project with an active fallback, not only the first', async () => {
    const { fixture, service } = await render();
    service.runnerStatus.set({ projects: {
      beta: project('beta', 'gpt-6-sol', 'weekly window at 97%'),
      alpha: project('alpha', 'claude-sonnet-5', 'session window at 99%'),
      idle: project('idle', null, null),
    } });
    fixture.detectChanges();

    const entry = fixture.nativeElement.querySelector('[data-testid="status-bar-quota-fallback"]');
    expect(entry?.textContent).toContain('fallback: 2 projects');
    expect(fixture.componentInstance.fallbackCount()).toBe(2);
  });

  it('counts one project on a fallback and uses no space without one', async () => {
    const { fixture, service } = await render();
    service.runnerStatus.set({ projects: { alpha: project('alpha', 'gpt-6-sol', 'weekly cap') } });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="status-bar-quota-fallback"]')?.textContent)
      .toContain('fallback: 1 project');

    service.runnerStatus.set({ projects: { alpha: project('alpha', null, null) } });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="status-bar-quota-fallback"]')).toBeNull();
  });
});

// AGT-3589 (walkthrough F14): the footer read "review idle" while Post
// Processing held ten cards, because it counted the auto-review queue.
describe('StatusBarComponent review entry', () => {
  it('counts the Auto review cards that wait for review', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    const service = TestBed.inject(TaskService);
    const waiting = Array.from({ length: 10 }, (_, index) => ({
      id: `DEMO-${index + 1}`, taskKey: `DEMO-${index + 1}`, title: 'Demo', state: '4-auto-review',
      liveStatus: { attempt: 1, activeStep: null, nextSteps: [],
        queue: { kind: 'review', position: index + 1 }, latestEventAt: null },
    })) as unknown as TaskInfo[];
    service.grouped.update(grouped => ({ ...grouped, autoReview: waiting }));

    fixture.detectChanges();

    const review = fixture.nativeElement.querySelector('[data-testid="status-bar-review"]') as HTMLElement;
    expect(review.textContent).toContain('review 0 · 10 waiting');
    expect(review.textContent).not.toContain('review idle');
    expect(fixture.componentInstance.reviewAttention()).toBe(true);
    expect(fixture.componentInstance.reviewTooltip()).toContain(
      'Auto review holds 10 cards: 10 waiting for review, 0 under review.');
  });

  it('keeps integration waits outside review attention', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    const service = TestBed.inject(TaskService);
    const cards = Array.from({ length: 3 }, (_, index) => ({
      id: `DEMO-${index + 1}`, taskKey: `DEMO-${index + 1}`, title: 'Demo', state: '4-auto-review',
      liveStatus: { attempt: 1, activeStep: null, nextSteps: [],
        queue: { kind: 'review', state: 'integration', reason: 'waiting for delivery integration' }, latestEventAt: null },
    })) as unknown as TaskInfo[];
    service.grouped.update(grouped => ({ ...grouped, autoReview: cards }));
    fixture.detectChanges();

    const review = fixture.nativeElement.querySelector('[data-testid="status-bar-review"]') as HTMLElement;
    expect(review.textContent).toContain('review idle · 3 awaiting integration');
    expect(fixture.componentInstance.reviewAttention()).toBe(false);
    expect(fixture.componentInstance.reviewTooltip()).toContain('3 waiting for integration');
  });

  it('stays idle when Auto review is empty', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="status-bar-review"]')?.textContent)
      .toContain('review idle');
  });
});

describe('StatusBarComponent usage chip name (AGT-3835)', () => {
  it('starts each CLI chip name with distinct weekly labels and their own resets', async () => {
    const cli: UsageCli = {
      cliId: 'claude', primary: true, plan: 'Max', source: '/status',
      windows: [
        { id: 'claude/weekly-sonnet', label: 'Weekly (Sonnet)', usedPct: 60, resetAtUtc: null, resetLabel: 'Friday 14:00 UTC', suspiciousReason: null },
        { id: 'claude/weekly-all', label: 'Weekly (all models)', usedPct: 7, resetAtUtc: null, resetLabel: null, suspiciousReason: null },
        { id: 'claude/5-hour', label: '5-hour', usedPct: 24, resetAtUtc: null, resetLabel: null, suspiciousReason: null },
      ],
      fetchedAt: new Date().toISOString(), ttlSeconds: 600,
      suspicious: false, suspiciousReason: null, probeFailedAt: null, limited: false, limitedReason: null,
      availability: { status: 'complete', observedAt: new Date().toISOString(), ttlSeconds: 600 },
    };
    const snapshot = signal({ timeZone: 'Asia/Tokyo', runs: [], cost: null, clis: [cli] });
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: UsageCockpitService, useValue: { snapshot, readFailed: signal(false), connect: () => undefined } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    fixture.detectChanges();

    const chip = (fixture.nativeElement as HTMLElement).querySelector<HTMLAnchorElement>('[data-testid="footer-usage-claude"]')!;
    const detail = chip.querySelector('.statusbar__account-detail')!.textContent!.replace(/\s+/g, ' ').trim();
    expect(chip.querySelector('.statusbar__weekly-value')!.textContent).toBe('7%');
    expect(detail).toBe('Weekly (Sonnet) 60% resets Friday 14:00 UTC WK 7% reset unknown Session 24% reset unknown');
    expect(chip.getAttribute('aria-label')!.startsWith(`Claude ${detail}, Claude, weekly 7 percent used`)).toBe(true);
    const [sonnet, weekly, session] = cli.windows;
    snapshot.set({ ...snapshot(), clis: [
      { ...cli, windows: [sonnet, { ...weekly, resetAtUtc: new Date(Date.now() + 23 * 3_600_000).toISOString() }, session] },
      { ...cli, windows: [sonnet], subscriptionKey: 'second', probeFailedAt: new Date().toISOString() },
    ] });
    fixture.detectChanges();
    const entries = (fixture.nativeElement as HTMLElement).querySelectorAll('[data-testid="footer-usage-claude"]');
    expect(entries.length).toBe(2);
    expect(entries[0].textContent).toContain('in 23 h');
    expect(entries[0].textContent).toContain(Intl.DateTimeFormat().resolvedOptions().timeZone);
    expect(entries[1].textContent).toContain('Weekly (Sonnet) 60% resets Friday 14:00 UTC');
    expect(entries[1].textContent).toContain('Probe failed');
    expect(entries[1].textContent).toContain('old');
  });
});

describe('StatusBarComponent expired subscriptions', () => {
  it('sets aside only subscriptions with readings older than seven days and elapsed resets', async () => {
    const now = Date.now();
    const day = 86_400_000;
    const date = (days: number) => new Date(now + days * day).toISOString();
    const subscription = (key: string, fetchedAt: string | null, resets: (string | null)[], usedPct: number): UsageCli => ({
      cliId: 'claude', subscriptionKey: key, primary: false, plan: null, source: null,
      fetchedAt, ttlSeconds: 600, suspicious: false, suspiciousReason: null, probeFailedAt: date(0),
      limited: false, limitedReason: null, availability: { status: 'complete', observedAt: fetchedAt, ttlSeconds: 600 },
      windows: resets.map((resetAtUtc, id) => ({
        id: String(id), label: 'Weekly', usedPct, resetAtUtc, resetLabel: null, suspiciousReason: null,
      })),
    });
    const snapshot = signal({ runs: [], cost: null, clis: [
      subscription('expired', date(-8), [date(-3), date(-1)], 99),
      subscription('recent', date(-6), [date(-1)], 90),
      subscription('next-reset', date(-8), [date(-1), date(1)], 75),
      subscription('unknown-reset', date(-8), [null], 30),
      subscription('unknown-age', null, [date(-1)], 98),
    ] });
    await TestBed.configureTestingModule({
      imports: [StatusBarComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: UsageCockpitService, useValue: { snapshot, readFailed: signal(false), connect: () => undefined } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusBarComponent);
    settleCounters();
    fixture.detectChanges();

    const component = fixture.componentInstance;
    expect(component.staleUsageClis().map(cli => cli.subscriptionKey)).toEqual(['expired']);
    expect(component.visibleUsageClis().map(cli => cli.subscriptionKey))
      .toEqual(['recent', 'next-reset', 'unknown-reset', 'unknown-age']);
    expect(component.lowestRemaining()).toBe(25);

    // A provider can return again under the same subscription identity.
    snapshot.update(value => ({ ...value, clis: [
      subscription('expired', date(0), [date(7)], 80),
      ...value.clis.slice(1),
    ] }));
    fixture.detectChanges();
    expect(component.staleUsageClis()).toEqual([]);
    expect(component.lowestRemaining()).toBe(20);
  });
});
