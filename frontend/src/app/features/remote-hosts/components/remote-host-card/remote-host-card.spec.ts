import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { By } from '@angular/platform-browser';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HostTelemetryHistoryComponent } from '../host-telemetry-history/host-telemetry-history';
import { RemoteHostCardComponent } from './remote-host-card';
import type { RemoteHost } from '../../models/remote-host.model';
import { CodexSignInDialogService } from '../../services/codex-sign-in-dialog.service';
import { ClaudeSignInDialogService } from '../../services/claude-sign-in-dialog.service';

const HOST: RemoteHost = {
  id: 'hetzner',
  name: 'agent-runner',
  role: 'remote',
  address: 'ssh://agent@runner.hetzner',
  clientId: 'agent-runner',
  status: 'online',
  os: 'Ubuntu 24.04 LTS',
  lastHeartbeatAt: '2026-07-10T11:59:55Z',
  uptimeLabel: '2d 9h',
  capabilities: ['linux', 'playwright'],
  cliQuotas: [{ cliType: 'claude', plan: 'Max', windowLabel: '5h', usedPct: 63, resetLabel: 'in 1h' }],
  stats: {
    ramTotalMb: 62 * 1024,
    ramFreeMb: 38 * 1024,
    cpuCores: 8,
    cpuModel: 'Xeon',
    cpuLoadPct: 54,
    diskTotalGb: 240,
    diskFreeGb: 96,
  },
  activeTaskCount: 1,
  availableSlots: 19,
  releaseId: 'release-20260811.1',
  telemetry: {
    clientId: 'agent-runner',
    window: '1h',
    findings: [],
    points: [{
      timestamp: '2026-07-10T11:59:55Z',
      cpuPercent: 54,
      load1: 1.2,
      load5: 1,
      load15: 1,
      memoryUsedBytes: 24_000_000_000,
      memoryTotalBytes: 64_000_000_000,
      swapInBytesPerSecond: 0,
      swapOutBytesPerSecond: 0,
      cpuStealPercent: 0,
      ioWaitPercent: 0,
      cpuCores: 8,
      activeSlots: 1,
    }],
  },
};

function mount(host: RemoteHost, expanded = true, expandSections = true) {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    imports: [RemoteHostCardComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient()],
  });
  const fixture = TestBed.createComponent(RemoteHostCardComponent);
  fixture.componentRef.setInput('host', host);
  fixture.componentRef.setInput('roles', [host]);
  fixture.componentRef.setInput('now', Date.parse('2026-07-10T12:00:00Z'));
  fixture.componentRef.setInput('expanded', expanded);
  fixture.detectChanges();
  if (expanded && expandSections) {
    const toggles = fixture.nativeElement.querySelectorAll(
      '[data-testid^="remote-host-detail-toggle-"]',
    ) as NodeListOf<HTMLButtonElement>;
    toggles.forEach(toggle => toggle.click());
    fixture.detectChanges();
  }
  return fixture;
}

describe('RemoteHostCardComponent', () => {
  it('shows each measured file system and the largest product consumer', () => {
    const fixture = mount({ ...HOST, filesystems: [
      { purpose: 'runner work', path: '/work', freeBytes: 8 * 1073741824,
        totalBytes: 100 * 1073741824, ownedBytes: { 'runner worktrees': 60 * 1073741824 } },
      { purpose: 'container storage', path: '/var/lib/docker', freeBytes: 20 * 1073741824,
        totalBytes: 100 * 1073741824 },
    ] });
    const text = (fixture.nativeElement.querySelector('[data-testid="remote-host-filesystems"]') as HTMLElement).textContent ?? '';
    expect(text).toContain('/work');
    expect(text).toContain('8%');
    expect(text).toContain('runner worktrees');
    expect(text).toContain('/var/lib/docker');
  });
  it('shows a closed claim gate beside occupied slots', () => {
    const fixture = mount({ ...HOST, activeTaskCount: 7, roleMaxParallelism: 10,
      claimLoadGate: { state: 'closed', loadPerCore: 5.51, threshold: 4,
        sustainedSeconds: 702, since: '2026-07-10T11:48:00Z', activeSlots: 7 } }, false);
    const slots = fixture.nativeElement.querySelector('[data-testid="remote-host-machine-slots"]');
    expect(slots?.textContent).toContain('Not claiming: load 5.5 per core above 4.0 for 12 min');
    expect(slots?.querySelector('[data-testid="remote-host-claim-load-gate"]')).toBeTruthy();
  });

  it('names the throttled worker in the tooltip of an open claim gate', () => {
    const gate = { state: 'open' as const, loadPerCore: 0.6, threshold: 1.5, sustainedSeconds: 0, since: null, activeSlots: 7 };
    const indicator = (claimLoadGate: RemoteHost['claimLoadGate']) => mount({ ...HOST, claimLoadGate }, false)
      .debugElement.query(By.css('[data-testid="remote-host-claim-load-gate"]'));

    const throttled = indicator({ ...gate, reason: 'worker-throttled', memoryPressureAvg10: 66,
      throttledWorker: 'agent-runner.service/worker-heavy' });
    expect(throttled.nativeElement.textContent.trim())
      .toBe('Claiming: load 0.6 per core below 1.5; one worker is at its memory limit');
    expect(throttled.nativeElement.getAttribute('tabindex')).toBe('0');
    expect(throttled.injector.get(AppTooltipDirective).appTooltip()).toContain('agent-runner.service/worker-heavy');
    expect(indicator(gate).nativeElement.getAttribute('tabindex')).toBeNull();
  });

  it('shows a coding pause with its reason, end and failed cards, and offers the resume action', () => {
    const fixture = mount({ ...HOST, codingPause: { host: 'agent-runner', state: 'paused',
      reason: '3 different cards failed in the environment preparation on agent-runner within 30 minutes; last error: disk full.',
      startedAt: '2026-07-10T11:55:00Z', endsAt: '2026-07-10T12:05:00Z', durationMinutes: 10,
      cards: [{ taskKey: 'AGT-1', failedAt: '2026-07-10T11:50:00Z', reason: 'disk full' },
        { taskKey: 'AGT-2', failedAt: '2026-07-10T11:55:00Z', reason: 'disk full' }] } }, false);
    const pause = fixture.nativeElement.querySelector('[data-testid="remote-host-coding-pause"]') as HTMLElement;
    expect(pause.textContent).toContain('Paused for new coding work for 5 min');
    expect(pause.textContent).toContain('3 different cards failed');
    expect(pause.querySelector('[data-testid="remote-host-coding-pause-end"]')?.getAttribute('datetime')).toBe('2026-07-10T12:05:00Z');
    expect(Array.from(pause.querySelectorAll('a')).map(link => link.getAttribute('href'))).toEqual(['#/tasks/AGT-1', '#/tasks/AGT-2']);
    const actions: unknown[] = [];
    fixture.componentInstance.action.subscribe(event => actions.push(event));
    (pause.querySelector('[data-testid="remote-host-action-resume"]') as HTMLButtonElement).click();
    expect(actions).toEqual([{ kind: 'resume', id: 'hetzner' }]);
    expect(mount(HOST, false).nativeElement.querySelector('[data-testid="remote-host-coding-pause"]')).toBeNull();
  });

  it('reads the slot count from host telemetry so Slots, Capacity and Host work agree', () => {
    const coding: RemoteHost = { ...HOST, id: 'coding', serviceRole: 'coding', roleMaxParallelism: 6,
      telemetry: { ...HOST.telemetry!, points: [{ ...HOST.telemetry!.points[0], activeSlots: 4 }] } };
    const review: RemoteHost = { ...HOST, id: 'review', serviceRole: 'review', roleMaxParallelism: 2,
      telemetry: { ...HOST.telemetry!, points: [{ ...HOST.telemetry!.points[0], activeSlots: 1 }] } };
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ imports: [RemoteHostCardComponent], providers: [provideZonelessChangeDetection(), provideHttpClient()] });
    const fixture = TestBed.createComponent(RemoteHostCardComponent);
    fixture.componentRef.setInput('host', coding);
    fixture.componentRef.setInput('roles', [coding, review]);
    fixture.componentRef.setInput('boardActiveSlots', 0);
    fixture.componentRef.setInput('now', Date.parse('2026-07-10T12:00:00Z'));
    fixture.detectChanges();
    const el: HTMLElement = fixture.nativeElement;
    expect(el.querySelector('[data-testid="remote-host-machine-slots"]')?.textContent).toContain('5 / 8');
    expect(el.querySelector('[data-testid="remote-host-detail-toggle-capacity"]')?.textContent).toContain('5 / 8 role slots active');
    expect(el.querySelector('[data-testid="remote-host-detail-toggle-work"]')?.textContent).toContain('5 active');
    expect(fixture.componentInstance.runSlotsDiverge()).toBe(true);

    fixture.componentRef.setInput('now', Date.parse('2026-07-10T12:30:00Z'));
    fixture.detectChanges();
    expect(el.querySelector('[data-testid="remote-host-machine-slots"]')?.textContent).toContain('5 / 8 · stale');
    expect(el.querySelector('[data-testid="remote-host-detail-toggle-work"]')?.textContent).toContain('5 active · stale');
  });

  it('keeps retired actions in the selected detail and emits delete', () => {
    const host = { ...HOST, status: 'retired' as const };
    const fixture = mount(host, true, false);
    let action: { kind: string; id: string } | undefined;
    fixture.componentInstance.action.subscribe(value => { action = value; });
    const revive = fixture.nativeElement.querySelector('[data-testid="remote-host-action-revive"]');
    const remove = fixture.nativeElement.querySelector('[data-testid="remote-host-action-delete"]') as HTMLButtonElement;
    expect(revive).toBeTruthy();
    expect(remove).toBeTruthy();
    remove.click();
    expect(action).toEqual({ kind: 'delete', id: HOST.id });
  });

  // AGT-3690: a machine row shows its coding role, so a restart of the review
  // role on the same machine used to be invisible in the machine detail.
  it('shows the newest restart of any role on the machine and its history', () => {
    const fixture = mount({ ...HOST, serviceRole: 'coding', restartedAt: null, reviewsLost: 0 }, true, false);
    const review: RemoteHost = { ...HOST, id: 'first-run-review', clientId: 'first-run-review',
      name: 'first-run-review', serviceRole: 'review', restartedAt: '2026-07-10T11:55:00Z', reviewsLost: 1,
      reviewRestarts: [{ restartedAt: '2026-07-10T11:55:00Z', hostId: 'first-run-host', instanceId: 'i-2',
        reviewsLost: 1, lostAttempts: [{ attemptId: 'review_a', taskKey: 'AGT-1', status: 'worker-not-reported' }] }] };
    fixture.componentRef.setInput('roles', [fixture.componentInstance.host(), review]);
    fixture.detectChanges();
    const el: HTMLElement = fixture.nativeElement;
    expect(el.querySelector('[data-testid="remote-host-role-restart"]')?.textContent).toContain('1 review lost');
    expect(el.querySelectorAll('[data-testid="remote-host-restart-row"]')).toHaveLength(1);
  });

  it('shows review restart and quota facts in the selected detail', () => {
    const fixture = mount({ ...HOST, serviceRole: 'review', restartedAt: '2026-07-10T11:55:00Z',
      reviewsLost: 6, roleMaxParallelism: 6, reviewPlane: {
        observedAt: '2026-07-10T11:59:00Z', cpuMax: '400000 100000',
        planeCpuCores: 4, cpuQuotaPercent: 400, hostCores: 12,
        workerEnvelopeCores: 2.4, workerEnvelopeCpuQuotaPercent: 480,
        currentCeiling: 2, rollingReviewDurationSeconds: 2453,
        throttledShare: 0.34, sustainedThrottling: true,
        alarmSuggestion: 'Raise the review role quota.',
      } });
    const el: HTMLElement = fixture.nativeElement;
    expect(el.querySelector('[data-testid="remote-host-role-restart"]')?.textContent).toContain('6 reviews lost');
    expect(el.querySelector('[data-testid="remote-host-review-plane"]')?.textContent)
      .toContain('CPU quota 4 cores · 2 slot ceiling · throttled 34%');
    expect(el.querySelector('[data-testid="remote-host-review-plane-alarm"]')?.textContent)
      .toContain('Raise the review role quota.');
    expect(el.querySelector('[data-testid="remote-host-machine-slots"]')?.textContent).toContain('1 / 2');
  });

  it('shows compact facts before the detail disclosures', () => {
    const el: HTMLElement = mount(HOST, false).nativeElement;
    expect(el.querySelector('[data-testid="remote-host-detail-row"]')).toBeTruthy();
    expect(el.querySelector('[data-testid="remote-host-machine-slots"]')?.textContent).toContain('1 / 20');
    expect(el.querySelector('[data-testid="remote-host-detail-toggle-load"]')?.textContent).toContain('54%');
    expect(el.querySelector('[data-testid="remote-host-release"]')?.textContent)
      .toContain('release-20260811.1');
  });

  it('shows the runner link state with a tone, icon, and readable text', () => {
    const fixture = mount({ ...HOST, runnerLink: {
      runnerId: 'runner-1', kind: 'ssh-reverse', state: 'up',
      since: '2026-07-10T11:59:00Z', lastHeartbeatAt: null, lastProbe: null,
      lastError: null, attempt: 0, nextRetryAt: null, childPid: null,
      notificationRaisedAt: null,
    } });
    const indicator = fixture.nativeElement.querySelector(
      '[data-testid="remote-host-link-state-detail"] [data-testid="status-indicator"]',
    ) as HTMLElement;
    expect(indicator.dataset['tone']).toBe('success');
    expect(indicator.dataset['icon']).toBe('check');
    expect(indicator.textContent).toContain('up');
    expect(indicator.querySelector('[aria-hidden="true"]')).not.toBeNull();
  });

  it('opens to compact one-line section summaries before revealing internals', () => {
    const fixture = mount(HOST, true, false);
    const el: HTMLElement = fixture.nativeElement;
    expect(el.querySelectorAll('[data-testid^="remote-host-detail-toggle-"]').length).toBe(8);
    expect(el.querySelector('[data-testid="remote-host-detail-toggle-credentials"]')?.textContent)
      .toMatch(/Loading credentials|Credential registry unavailable/);
    expect(el.querySelector('[data-testid="remote-host-detail-toggle-capabilities"]')?.textContent)
      .toContain('2 capabilities ok');
    expect(el.querySelector('.meter')).toBeNull();

    (el.querySelector('[data-testid="remote-host-detail-toggle-load"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(el.querySelectorAll('.meter').length).toBe(3);
  });

  it('renders name, status badge, role, and the three vitals meters', () => {
    const el: HTMLElement = mount(HOST).nativeElement;
    expect(el.querySelector('[data-testid="remote-host-name"]')?.textContent).toContain('agent-runner');
    expect(el.querySelector('[data-testid="remote-host-status"]')?.textContent).toContain('Online');
    expect(el.querySelector<HTMLElement>('[data-testid="remote-host-status"]')?.dataset['tone']).toBe('success');
    expect(el.querySelector<HTMLElement>('[data-testid="remote-host-status"]')?.dataset['icon']).toBe('check');
    expect(el.querySelector('.host__role')?.textContent).toContain('Remote');
    expect(el.querySelectorAll('.meter').length).toBe(3);
    // RAM 24/62 GB used => 39%
    expect(el.querySelector('[data-meter="ram"] .meter__pct')?.textContent).toContain('39%');
    expect(el.querySelector('[data-testid="remote-host-run-pool"]')?.textContent).toContain('1 active');
    expect(el.querySelector('[data-testid="remote-host-gate-pool"]')).toBeNull();
  });

  it('shows a neutral live-loading state instead of cached stopped data', () => {
    const el: HTMLElement = mount({
      ...HOST,
      status: 'offline',
      lastHeartbeatAt: '2026-07-10T09:00:00Z',
      liveDataState: 'loading',
      stats: null,
    }).nativeElement;
    expect(el.querySelector('[data-testid="remote-host-status"]')?.textContent).toContain('Loading live status');
    expect(el.querySelector<HTMLElement>('[data-testid="remote-host-status"]')?.dataset['tone']).toBe('running');
    expect(el.querySelector('[data-testid="remote-host-run-pool"]')?.textContent).toContain('Loading daemon telemetry');
    expect(el.textContent).not.toContain('Daemonstopped');
    expect(el.querySelector('[data-testid="remote-host-stale"]')).toBeNull();
  });

  it('reflects an acute status as a data-tone on the host element', () => {
    const el: HTMLElement = mount({ ...HOST, status: 'offline' }).nativeElement;
    // The host binding lands on the component host element itself.
    expect(el.getAttribute('data-tone')).toBe('error');
    expect(el.querySelector('[data-testid="remote-host-status"]')?.textContent).toContain('Offline');
    expect(el.querySelector<HTMLElement>('[data-testid="remote-host-status"]')?.dataset['icon']).toBe('close');
  });

  it('shows the independent read-only badge when the startup push probe fails', () => {
    const fixture = mount({
      ...HOST,
      gitPushStatus: 'read-only',
      gitPushDetail: 'push-dry-run failed (128): permission denied',
    });
    const el: HTMLElement = fixture.nativeElement;
    const badge = el.querySelector('[data-testid="remote-host-git-status"]');
    expect(badge?.textContent).toContain('Fallback repo: blocked');
    const tooltip = fixture.debugElement
      .query(By.css('[data-testid="remote-host-git-status"]'))
      .injector.get(AppTooltipDirective);
    expect(tooltip.appTooltip()).toContain('permission denied');
    expect(badge?.getAttribute('data-tone')).toBe('danger');
    expect(el.querySelector('[data-testid="remote-host-activity"]')?.textContent)
      .toContain('Task inflowopen');
  });

  it('shows per-provider auth state, probe detail, expiry warning, and latest transition', () => {
    const fixture = mount({
      ...HOST,
      capabilityHealth: [{
        key: 'cli-execution:claude', category: 'cli-execution', advertisedStatus: 'ready',
        healthState: 'healthy', advertisedAt: '2026-07-10T11:59:30Z',
        freshUntil: '2026-07-10T12:02:30Z', isFresh: true, consecutiveFailures: 0,
        affectedClaims: [], recoveryHistory: [],
      }, {
        key: 'provider-auth:claude', category: 'provider-auth', advertisedStatus: 'unavailable',
        healthState: 'healthy', advertisedAt: '2026-07-10T11:59:30Z',
        freshUntil: '2026-07-10T12:02:30Z', isFresh: true, consecutiveFailures: 0,
        detail: 'Not logged in', expiresAt: '2026-07-20T12:00:00Z', affectedClaims: [],
        recoveryHistory: [{
          occurredAt: '2026-07-10T11:59:30Z', fromState: 'ready', toState: 'unavailable',
          reason: 'Provider authentication probe changed from ready to unavailable.',
        }],
      }],
    });
    const badge = fixture.nativeElement.querySelector(
      '[data-testid="remote-host-provider-auth-claude"]',
    ) as HTMLElement;

    expect(badge.textContent).toContain('Claude');
    expect(badge.textContent).toContain('unavailable');
    expect(badge.getAttribute('data-state')).toBe('unavailable');
    expect(fixture.debugElement
      .query(By.css('[data-testid="remote-host-provider-auth-claude"]'))
      .injector.get(AppTooltipDirective).appTooltip()).toContain('Not logged in');
    expect(fixture.nativeElement.querySelector('[data-testid="remote-host-provider-auth-expiry-claude"]')?.textContent)
      .toContain('Expires in 10 days');
    expect(fixture.nativeElement.querySelector('[data-testid="remote-host-provider-auth-history-claude"]')?.textContent)
      .toContain('ready → unavailable');
  });

  it('shows expired sandbox checks and keeps the remaining capability keys', () => {
    const fixture = mount({
      ...HOST,
      capabilities: ['platform:linux', 'coding:codex-results-write'],
      capabilityHealth: [{
        key: 'coding:codex-results-write', category: 'coding', advertisedStatus: 'ready',
        healthState: 'healthy', advertisedAt: '2026-07-10T11:55:00Z', freshUntil: '2026-07-10T11:58:00Z',
        isFresh: false, consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [],
      }],
    });
    const details = fixture.nativeElement.querySelector('[data-testid="remote-host-detail-section-capabilities"]');
    expect(details.querySelector('[data-testid="remote-host-detail-toggle-capabilities"]').textContent)
      .toContain('Codex research: Check expired');
    expect(details.querySelector('app-host-sandbox-checks').textContent).toContain('Codex research: Check expired');
    expect(details.textContent).toContain('platform:linux');
    expect(details.querySelector('app-host-sandbox-checks').textContent).not.toContain('coding:codex-results-write');
  });

  it('shows provider incident retry without a sign-in action', () => {
    const fixture = mount({
      ...HOST,
      capabilityHealth: [{
        key: 'provider-auth:codex', category: 'provider-auth', advertisedStatus: 'unavailable',
        healthState: 'draining', advertisedAt: '2026-07-10T11:59:30Z',
        freshUntil: '2026-07-10T12:02:30Z', isFresh: true, consecutiveFailures: 2,
        detail: 'Applicable provider incident; retry scheduled', signal: 'provider_incident',
        healthOutcome: 'provider_incident', credentialHealth: 'unknown', serviceAvailability: 'unavailable',
        affectedClaims: [], recoveryHistory: [],
      }],
    });
    const badge = fixture.nativeElement.querySelector(
      '[data-testid="remote-host-provider-auth-codex"]',
    ) as HTMLElement;
    expect(badge.getAttribute('data-state')).toBe('retrying');
    expect(fixture.nativeElement.querySelector('[data-testid="remote-host-codex-sign-in"]')).toBeNull();
  });

  it('offers Codex sign-in for an expiring host badge and keeps the SSH target host-owned', () => {
    const fixture = mount({
      ...HOST,
      capabilityHealth: [{
        key: 'provider-auth:codex', category: 'provider-auth', advertisedStatus: 'ready',
        healthState: 'healthy', advertisedAt: '2026-07-10T11:59:30Z',
        freshUntil: '2026-07-10T12:02:30Z', isFresh: true, consecutiveFailures: 0,
        detail: 'Credentials expire soon', signal: 'credentials-expiring',
        affectedClaims: [], recoveryHistory: [],
      }],
    });
    const signIn = fixture.nativeElement.querySelector(
      '[data-testid="remote-host-codex-sign-in"]',
    ) as HTMLButtonElement;

    expect(signIn).toBeTruthy();
    signIn.click();
    expect(TestBed.inject(CodexSignInDialogService).request()).toMatchObject({
      hostId: 'hetzner',
      sshTarget: 'agent@runner.hetzner',
    });
  });

  it('offers Claude sign-in for an unavailable host badge and keeps the SSH target host-owned', () => {
    const fixture = mount({
      ...HOST,
      capabilityHealth: [{
        key: 'provider-auth:claude', category: 'provider-auth', advertisedStatus: 'unavailable',
        healthState: 'healthy', advertisedAt: '2026-07-10T11:59:30Z',
        freshUntil: '2026-07-10T12:02:30Z', isFresh: true, consecutiveFailures: 2,
        detail: 'Not logged in', signal: 'signed-out',
        affectedClaims: [], recoveryHistory: [],
      }],
    });
    const signIn = fixture.nativeElement.querySelector(
      '[data-testid="remote-host-claude-sign-in"]',
    ) as HTMLButtonElement;

    expect(signIn).toBeTruthy();
    expect(signIn.textContent).toContain('Sign in Claude');
    signIn.click();
    expect(TestBed.inject(ClaudeSignInDialogService).request()).toMatchObject({
      hostId: 'hetzner',
      sshTarget: 'agent@runner.hetzner',
    });
  });

  it('shows contents ready, workflow missing, and the documentation fix without blocking inflow', () => {
    const el: HTMLElement = mount({
      ...HOST,
      gitPushStatus: 'ready-no-workflow-scope',
      gitPushDetail: 'GitHub rejected .github/workflows/release.yml without workflow scope',
    }).nativeElement;

    expect(el.querySelector('[data-testid="remote-host-git-status"]')?.textContent)
      .toContain('Fallback repo: ok');
    const workflow = el.querySelector('[data-testid="remote-host-workflow-status"]');
    expect(workflow?.textContent).toContain('Fallback workflow: permission missing');
    expect(workflow?.getAttribute('data-tone')).toBe('warning');
    const fix = el.querySelector('[data-testid="remote-host-token-scope-fix"]');
    expect(fix?.textContent).toContain('Grant the token');
    expect(fix?.querySelector('a')?.getAttribute('href'))
      .toBe('https://github.com/agent-orc/agent-studio/blob/main/docs/operations/setup/linux-runner-host.md#token-requirements');
    expect(el.querySelector('[data-testid="remote-host-activity"]')?.textContent)
      .toContain('Task inflowopen');
  });

  it('shows the project and reason when a delivery preflight blocks claims', () => {
    const el: HTMLElement = mount({
      ...HOST,
      projectPreflights: [{
        projectId: 'PROJ-042', projectName: 'Payments', registrationFingerprint: 'a'.repeat(64),
        repositoryUrl: 'https://example.test/payments.git', fetchUrl: 'https://example.test/payments.git',
        pushUrl: 'https://example.test/payments.git', targetBranch: 'release', status: 'failed',
        detail: 'write probe failed: permission denied', checkedAt: '2026-07-10T11:59:00Z',
      }],
    }).nativeElement;
    const failure = el.querySelector('[data-testid="remote-host-project-preflight-failures"]');
    expect(failure?.textContent).toContain('Payments');
    expect(failure?.textContent).toContain('release');
    expect(failure?.textContent).toContain('permission denied');
  });

  it('emits an action event with the host id when a control is clicked', () => {
    const fixture = mount(HOST);
    let received: { kind: string; id: string } | null = null;
    fixture.componentInstance.action.subscribe((e) => (received = e));
    const btn = fixture.nativeElement.querySelector('[data-testid="remote-host-action-drain"]') as HTMLButtonElement;
    btn.click();
    expect(received).toEqual({ kind: 'drain', id: 'hetzner' });
  });

  it('offers setup only for active remote hosts and emits the selected host', () => {
    const remote = mount(HOST);
    let selected: RemoteHost | null = null;
    remote.componentInstance.setup.subscribe(host => { selected = host; });

    const setup = remote.nativeElement.querySelector('[data-testid="remote-host-action-setup"]') as HTMLButtonElement;
    expect(setup).toBeTruthy();
    setup.click();
    expect(selected).toEqual(HOST);

    const local = mount({ ...HOST, id: 'local', role: 'local', address: null });
    expect(local.nativeElement.querySelector('[data-testid="remote-host-action-setup"]')).toBeNull();
  });

  it('renders "no stats" when a host reports none (e.g. retired)', () => {
    const el: HTMLElement = mount({ ...HOST, status: 'retired', stats: null }).nativeElement;
    expect(el.querySelector('[data-testid="remote-host-no-stats"]')).toBeTruthy();
    expect(el.querySelectorAll('.meter').length).toBe(0);
  });

  it('hides stale metrics instead of presenting the last CPU value as live', () => {
    const el: HTMLElement = mount({ ...HOST, lastHeartbeatAt: '2026-07-08T12:00:00Z' }).nativeElement;
    expect(el.querySelector('[data-testid="remote-host-stale"]')?.textContent).toContain('last seen 2d ago');
    expect(el.querySelectorAll('.meter').length).toBe(0);
    expect(el.textContent).not.toContain('54%');
  });

  it('dims stale active-slot telemetry instead of presenting it as live', () => {
    const staleTelemetry = {
      ...HOST.telemetry!,
      points: HOST.telemetry!.points.map(point => ({ ...point, timestamp: '2026-07-10T11:50:00Z', activeSlots: 3 })),
    };
    const el: HTMLElement = mount({ ...HOST, telemetry: staleTelemetry }).nativeElement;
    const pool = el.querySelector('[data-testid="remote-host-run-pool"]');
    expect(pool?.textContent).toContain('3 active · stale');
    expect(pool?.classList).toContain('workload--stale');
    expect(el.querySelector('[data-testid="remote-host-slots-context"]')?.classList)
      .toContain('telemetry__context--stale');
  });

  it('shows a warning icon when fresh telemetry and board leases diverge', () => {
    const fixture = mount(HOST);
    fixture.componentRef.setInput('boardActiveSlots', 0);
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="remote-host-running-divergence"]'))
      .toBeTruthy();
  });

  it('renders telemetry charts, slot context, findings, and switches windows', () => {
    const telemetry = {
      clientId: 'agent-runner', window: '14d',
      points: [
        { timestamp: '2026-07-10T11:00:00Z', cpuPercent: 42, load1: 5.8, load5: 5, load15: 4,
          memoryUsedBytes: 32e9, memoryTotalBytes: 64e9, swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0,
          cpuStealPercent: 6, ioWaitPercent: 2, cpuCores: 12, activeSlots: 5 },
        { timestamp: '2026-07-10T11:59:30Z', cpuPercent: 54, load1: 6.4, load5: 6, load15: 5,
          memoryUsedBytes: 34e9, memoryTotalBytes: 64e9, swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0,
          cpuStealPercent: 7, ioWaitPercent: 3, cpuCores: 12, activeSlots: 6 },
      ],
      findings: [{
        kind: 'vm-throttled' as const,
        label: 'VM throttled',
        since: '2026-07-10T11:58:00Z',
        until: '2026-07-10T11:59:30Z',
        occurrences: 1,
        isActive: true,
      }],
    };
    const fixture = mount({ ...HOST, telemetry });
    const el: HTMLElement = fixture.nativeElement;
    expect(el.querySelectorAll('[data-chart]').length).toBe(4);
    expect(el.querySelector('[data-testid="remote-host-slots-context"]')?.textContent).toContain('6 RUN active · host load 6.4 of 12 cores');
    expect(el.querySelector('[data-testid="remote-host-findings"]')?.textContent).toContain('VM throttled');
    (el.querySelector('[data-testid="remote-host-window-1h"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    const telemetryHistory = fixture.debugElement
      .query(By.directive(HostTelemetryHistoryComponent))
      .componentInstance as HostTelemetryHistoryComponent;
    expect(telemetryHistory.window()).toBe('1h');
  });

  it('aggregates ended phases and bounds the finding row with a more counter', () => {
    const point = {
      timestamp: '2026-07-10T11:59:30Z', cpuPercent: 54, load1: 20, load5: 18, load15: 15,
      memoryUsedBytes: 34e9, memoryTotalBytes: 64e9, swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0,
      cpuStealPercent: 7, ioWaitPercent: 12, cpuCores: 12, activeSlots: 6,
    };
    const findings = [
      { kind: 'oversubscribed' as const, label: 'Oversubscribed', since: '2026-07-10T11:58:00Z', until: point.timestamp, occurrences: 1, isActive: true },
      { kind: 'oversubscribed' as const, label: 'Oversubscribed', since: '2026-07-10T11:58:00Z', until: '2026-07-10T11:59:00Z', occurrences: 1, isActive: true },
      { kind: 'vm-throttled' as const, label: 'VM throttled', since: '2026-07-10T11:57:00Z', until: point.timestamp, occurrences: 1, isActive: true },
      { kind: 'memory-pressure' as const, label: 'Memory pressure', since: '2026-07-10T08:00:00Z', until: '2026-07-10T09:00:00Z', occurrences: 3, isActive: false },
      { kind: 'oversubscribed' as const, label: 'Oversubscribed', since: '2026-07-10T07:00:00Z', until: '2026-07-10T08:00:00Z', occurrences: 2, isActive: false },
      { kind: 'vm-throttled' as const, label: 'VM throttled', since: '2026-07-10T06:00:00Z', until: '2026-07-10T07:00:00Z', occurrences: 4, isActive: false },
    ];

    const el: HTMLElement = mount({
      ...HOST,
      telemetry: { clientId: 'agent-runner', window: '14d', points: [point], findings },
    }).nativeElement;

    expect(el.querySelectorAll('[data-testid="remote-host-finding"]').length).toBe(3);
    expect(el.querySelectorAll('[data-finding-kind="oversubscribed"][data-finding-active="true"]').length).toBe(1);
    expect(el.querySelector('[data-testid="remote-host-findings"]')?.textContent).toContain('3× in window');
    expect(el.querySelector('[data-testid="remote-host-findings-more"]')?.textContent).toContain('+2 more');
  });

  it('shows the exact synchronized telemetry point selected on the shared plot', () => {
    const points = [
      { timestamp: '2026-07-10T11:00:00Z', cpuPercent: 42, load1: 5.8, load5: 5, load15: 4,
        memoryUsedBytes: 32e9, memoryTotalBytes: 64e9, swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0,
        cpuStealPercent: 6, ioWaitPercent: 2, cpuCores: 12, activeSlots: 5 },
      { timestamp: '2026-07-10T11:30:00Z', cpuPercent: 54.25, load1: 6.4, load5: 6, load15: 5,
        memoryUsedBytes: 34.5e9, memoryTotalBytes: 64e9, swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0,
        cpuStealPercent: 7, ioWaitPercent: 3, cpuCores: 12, activeSlots: 6 },
    ];
    const fixture = mount({ ...HOST, telemetry: { clientId: 'agent-runner', window: '14d', points, findings: [] } });
    const plots = fixture.nativeElement.querySelector('[data-testid="remote-host-telemetry-plots"]') as HTMLElement;
    plots.getBoundingClientRect = () => ({ left: 100, width: 200 } as DOMRect);
    const telemetryHistory = fixture.debugElement
      .query(By.directive(HostTelemetryHistoryComponent))
      .componentInstance as HostTelemetryHistoryComponent;

    telemetryHistory.showPoint({ currentTarget: plots, clientX: 290 } as unknown as PointerEvent);
    fixture.detectChanges();

    const tooltip = fixture.nativeElement.querySelector('[data-testid="remote-host-telemetry-tooltip"]') as HTMLElement;
    expect(tooltip.dataset['pointTimestamp']).toBe(points[1].timestamp);
    expect(tooltip.querySelector('[data-metric="cpu"]')?.textContent).toContain('54.25%');
    expect(tooltip.querySelector('[data-metric="memory"]')?.textContent).toContain('34.5 GB');
    expect(tooltip.querySelector('[data-metric="load"]')?.textContent).toContain('6.4 load');
    expect(tooltip.querySelector('[data-metric="slots"]')?.textContent).toContain('6 slots');
    expect(fixture.nativeElement.querySelectorAll('.telemetry__point').length).toBe(4);

    telemetryHistory.hidePoint({ pointerType: 'touch' } as PointerEvent);
    expect(telemetryHistory.hoveredIndex()).toBe(1);
    telemetryHistory.hidePoint({ pointerType: 'mouse' } as PointerEvent);
    expect(telemetryHistory.hoveredIndex()).toBeNull();
  });
});
