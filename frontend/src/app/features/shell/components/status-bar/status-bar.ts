import {
  ChangeDetectionStrategy,
  Component,
  OnDestroy,
  OnInit,
  ViewEncapsulation,
  computed,
  DestroyRef,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { TaskService } from '../../../../services/task.service';
import { ShellAccessService } from '../../../../services/shell-access.service';
import {
  clearVisibleInterval,
  setVisibleInterval,
  type VisibleIntervalHandle,
} from '../../../../utils/visible-interval';
import { UsageCockpitService, UsageAlarmStatusComponent, buildCliChipView, buildCostChipView, findWindow, formatUsedPct, costAmount, expiredSubscription, orderByAccount, usageFooterNote, type UsageCli } from '../../../usage-cockpit';
import { usageCliKey, usageCliName, usageShortNames } from '../../../usage-cockpit/usage-detail.util';
import { ProviderAuthStatusService } from '../../../remote-hosts/services/provider-auth-status.service';
import {
  claimLoadGateLabel,
  deriveBoardRunningTruth,
  hostsNotClaiming,
  notClaimingLabel,
  RemoteHostsService,
  ReviewQueueService,
} from '../../../remote-hosts';

import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { StatusbarItemComponent } from '../statusbar-item/statusbar-item.component';
import { CrashRecoveryPromptComponent } from '../crash-recovery-prompt/crash-recovery-prompt.component';
import { formatRunningLabel, summarizeStatusBarHostLoad, summarizeStatusBarSlotsByRole } from './status-bar-host-load';
import { describeStatusBarReviewLane, summarizeStatusBarReviewLane } from './status-bar-review-lane';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { browserTimeZone, formatZonedTime } from '../../../../services/usage-time.util';
import { injectUsageClock } from '../../../usage-cockpit/usage-clock';
import { nameWithVisibleText } from '@studio/ui/utils/accessible-name';

const HOST_LOAD_REFRESH_MS = 30_000;

@Component({
  selector: 'app-status-bar',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
  imports: [UsageAlarmStatusComponent, StatusbarItemComponent, CrashRecoveryPromptComponent, AppTooltipDirective, StudioIconComponent],
  templateUrl: './status-bar.html',
  styleUrl: './status-bar.scss',
})
export class StatusBarComponent implements OnInit, OnDestroy {
  readonly shellAccess = inject(ShellAccessService);
  private readonly jobService = inject(TaskService);
  private readonly remoteHosts = inject(RemoteHostsService);
  private readonly reviewQueue = inject(ReviewQueueService);
  readonly usage = inject(UsageCockpitService);
  private readonly providerAuth = inject(ProviderAuthStatusService);
  private hostLoadRefreshHandle: VisibleIntervalHandle | null = null;
  constructor() { this.usage.connect(inject(DestroyRef)); }

  private readonly usageClock = injectUsageClock();
  readonly detailsOpen = signal(false);
  private readonly recovery = viewChild<CrashRecoveryPromptComponent>('recovery');
  readonly recoveryCount = computed(() => this.recovery()?.reviewPending().length ?? 0);

  private readonly footerClis = computed(() => {
    const snapshot = this.usage.snapshot();
    return (snapshot?.clis ?? []).filter(cli =>
      cli.subscriptionKey || cli.probeFailedAt || cli.windows.some(window => window.usedPct !== null)
      || snapshot?.runs?.some(run => run.effectiveCli === cli.cliId));
  });
  readonly staleUsageClis = computed(() => this.footerClis().filter(cli => expiredSubscription(cli, this.usageClock())));
  readonly visibleUsageClis = computed(() => {
    const stale = new Set(this.staleUsageClis());
    return orderByAccount(this.footerClis().filter(cli => !stale.has(cli)));
  });
  private readonly shortNames = computed(() => usageShortNames(this.visibleUsageClis()));
  /** One sentence behind the single note icon; `null` when every value is complete and current. */
  readonly usageNote = computed(() => usageFooterNote(
    this.usage.snapshot()?.cost ?? null, this.costView().state, this.staleUsageClis().length));
  readonly weeklyQuotaAvailable = computed(() => this.visibleUsageClis()
    .some(cli => findWindow(cli.windows, 'weekly')?.usedPct != null));
  readonly lowestRemaining = computed(() => {
    const now = this.usageClock();
    let lowest = Infinity;
    for (const cli of this.visibleUsageClis()) {
      for (const window of cli.windows) {
        const reset = Date.parse(window.resetAtUtc ?? '');
        if (window.usedPct === null || reset <= now) continue;
        lowest = Math.min(lowest, Math.max(0, 100 - window.usedPct));
      }
    }
    return Number.isFinite(lowest) ? Math.round(lowest) : null;
  });

  closeDetails(summary: HTMLButtonElement, stale: HTMLButtonElement | undefined): void {
    this.detailsOpen.set(false);
    (summary.offsetWidth > 0 ? summary : stale)?.focus();
  }

  readonly usageKey = usageCliKey;
  usageView(cli: UsageCli) {
    const timeZone = browserTimeZone();
    const now = this.usageClock();
    const view = buildCliChipView(cli.cliId, cli, timeZone, now, [], [], this.usage.readFailed());
    const account = usageCliName(cli, this.usage.snapshot()?.clis ?? []);
    const name = this.shortNames().get(usageCliKey(cli)) ?? account;
    const windows = this.footerWindows(cli, timeZone, now, view.weekly.tag, view.fable.tag);
    const age = view.state === 'stale' || cli.probeFailedAt ? this.age(cli.fetchedAt) : '';
    const ariaLabel = nameWithVisibleText([
      name, windows.length ? '' : 'Usage unavailable',
      ...windows.map(window => `${window.text} ${window.reset}`),
      cli.probeFailedAt ? 'Probe failed' : '', age,
    ].join(' '), view.ariaLabel);
    const tooltip = [
      account, view.detail, ...windows.map(window => `${window.text}: ${window.reset}`),
      view.state === 'stale' ? 'Refresh the usage source or check the provider connection in Execution Hosts.' : 'Open provider settings.',
    ].join('\n');
    const weekly = formatUsedPct(findWindow(cli.windows, 'weekly')?.usedPct);
    return { name, account, state: view.state, windows, weekly, age, ariaLabel, tooltip };
  }

  private footerWindows(cli: UsageCli, timeZone: string, now: number, weeklyTag: string, fableTag: string) {
    const weekly = findWindow(cli.windows, 'weekly');
    const session = findWindow(cli.windows, 'session');
    const fable = findWindow(cli.windows, 'fable');
    return cli.windows.filter(window => window.usedPct !== null).map(window => {
      const label = window.label.trim().toLowerCase();
      // The selector can promote a lone model window to the weekly role. Keep its provider label.
      let tag = window.label;
      if (window === weekly && (label === 'weekly' || label === 'weekly (all models)')) tag = weeklyTag;
      if (window === session && ['5h', '5-hour', 'current session (5h)'].includes(label)) tag = 'Session';
      if (window === fable) tag = fableTag;

      const reset = formatZonedTime(window.resetAtUtc, timeZone);
      const left = Date.parse(window.resetAtUtc ?? '') - now;
      const remaining = left <= 0 ? 'reset due' : left < 3_600_000
        ? `in ${Math.ceil(left / 60_000)} min` : `in ${Math.round(left / 3_600_000)} h`;
      const resetText = reset ? `${reset} (${remaining})` : window.resetLabel?.trim();
      return { id: window.id, text: `${tag} ${formatUsedPct(window.usedPct)}`, reset: resetText ? `resets ${resetText}` : 'reset unknown' };
    });
  }
  readonly costView = computed(() => buildCostChipView(this.usage.snapshot()?.cost ?? null, this.usageClock(), [], this.usage.readFailed()));
  readonly costText = costAmount;
  age(iso: string | null | undefined): string {
    const elapsed = this.usageClock() - Date.parse(iso ?? '');
    if (!Number.isFinite(elapsed) || elapsed < 0) return 'age unknown';
    if (elapsed < 60_000) return 'less than 1 min old';
    if (elapsed < 3_600_000) return `${Math.floor(elapsed / 60_000)} min old`;
    if (elapsed < 86_400_000) return `${Math.floor(elapsed / 3_600_000)} h old`;
    return `${Math.floor(elapsed / 86_400_000)} d old`;
  }
  readonly hostProblems = computed(() => {
    const problems = new Map<string, string[]>();
    for (const badge of this.providerAuth.statuses()) {
      if (!badge.reachable || badge.state !== 'unavailable' || badge.healthOutcome !== 'credential_invalid') continue;
      const names = problems.get(badge.provider) ?? [];
      if (!names.includes(badge.hostName)) names.push(badge.hostName);
      problems.set(badge.provider, names);
    }
    return problems;
  });
  hostProblem(cliId: string): string | null {
    const names = this.hostProblems().get(cliId);
    return names?.length ? `sign-in needed on ${names.join(', ')}` : null;
  }

  readonly projectNames = input<string[]>([]);

  /** AGT-5403: the counters appear together, once each of their sources answered or failed. */
  protected readonly boardKnown = computed(() => this.jobService.boardRead.loadedAt() !== null);
  protected readonly runnerKnown = computed(() => this.jobService.runnerRead.loadedAt() !== null);
  protected readonly planesSettled = computed(() =>
    [this.jobService.boardRead, this.jobService.runnerRead, this.remoteHosts.slotsRead, this.reviewQueue.read]
      .every(read => read.state() !== 'not-loaded'));

  readonly openUsageDetail = output<{ section: 'cli' | 'cost'; cliId: string | null }>();

  readonly runningTruth = computed(() =>
    deriveBoardRunningTruth(this.jobService.grouped().progress));

  /**
   * Active execution slots and configured ceilings split by executor plane
   * (coding vs review, AGT-2645). Coding and review daemons register as
   * separate RunnerIds, so this is a read of the existing execution-host
   * registry, not a new data source.
   */
  readonly slotsByRole = computed(() => summarizeStatusBarSlotsByRole(this.remoteHosts.hosts()));

  readonly remoteActiveSlots = computed(() => {
    const coding = this.slotsByRole().coding;
    return coding.hasUtilization ? coding.active : this.runningTruth().remote;
  });

  readonly runningCount = computed(() => this.runningTruth().local + this.remoteActiveSlots());

  /** Hosts whose claim gate is closed: free slots there take no new work. */
  readonly notClaiming = computed(() => hostsNotClaiming(this.remoteHosts.hosts()));

  readonly runningLabel = computed(() => {
    const truth = this.runningTruth();
    const running = formatRunningLabel(
      truth.local,
      this.remoteActiveSlots(),
      this.slotsByRole().coding.ceiling,
      this.slotsByRole().coding.hostCount,
    );
    const notClaiming = this.notClaiming().length;
    return notClaiming ? `${running} · ${notClaimingLabel(notClaiming)}` : running;
  });
  readonly runningSourcesDiverge = computed(() => {
    const coding = this.slotsByRole().coding;
    if (!coding.hasUtilization) return false;
    const telemetry = coding.active;
    const boardRemote = this.runningTruth().remote;
    // Only flag when board shows MORE coding runs than telemetry reports active
    // slots (a runner is working but not advertising). Telemetry > board is
    // tolerated while the board projection catches up with runner telemetry.
    return telemetry < boardRemote;
  });

  readonly hostLoad = computed(() =>
    summarizeStatusBarHostLoad(this.remoteHosts.hosts(), this.runningCount()));

  readonly reviewSnapshot = computed(() => this.reviewQueue.snapshot());

  /** Active post-processing jobs (LLM orchestration workers running). */
  readonly reviewActiveJobs = computed(() => this.reviewSnapshot()?.activeJobs ?? 0);

  /** Live review runner occupancy, with the queue snapshot as a compatibility fallback. */
  readonly reviewActiveSlots = computed(() => {
    const review = this.slotsByRole().review;
    return review.hasUtilization ? review.active : this.reviewActiveJobs();
  });

  /**
   * AGT-3589: Post Processing cards as the board draws them. The auto-review
   * queue snapshot only counts cards already in the local slot queue and read
   * "review idle" while the lane held ten waiting cards.
   */
  readonly reviewLane = computed(() =>
    summarizeStatusBarReviewLane(this.jobService.grouped().autoReview ?? []));

  /** Cards needing a review attempt or an operator decision. */
  readonly reviewWaiting = computed(() => {
    const lane = this.reviewLane();
    return lane.waiting + lane.stalled;
  });

  /**
   * ATTENTION: cards are queued but nothing is draining. The operator sees an
   * amber signal so a silent stuck queue is never read as "idle and fine".
   */
  readonly reviewAttention = computed(() =>
    this.reviewWaiting() > 0 && this.reviewActiveSlots() === 0);

  /**
   * One-line label for the review plane status-bar item. Appends "/ceiling"
   * (AGT-2645, e.g. "review 2/6") once the review plane's own configured slot
   * ceiling is known, so utilization reads at a glance next to the coding
   * plane's figure; falls back to a bare active count when no review host has
   * reported a ceiling yet.
   */
  readonly reviewLabel = computed(() => {
    const active = this.reviewActiveSlots();
    const waiting = this.reviewWaiting();
    const integration = this.reviewLane().integration;
    const integrationLabel = integration > 0 ? ` · ${integration} awaiting integration` : '';
    if (active === 0 && waiting === 0) return `review idle${integrationLabel}`;
    const ceiling = this.slotsByRole().review.ceiling;
    const activeLabel = ceiling !== null ? `${active}/${ceiling}` : `${active}`;
    if (waiting > 0) return `review ${activeLabel} · ${waiting} waiting${integrationLabel}`;
    return `review ${activeLabel}${integrationLabel}`;
  });

  readonly reviewSummary = computed(() => {
    const waiting = this.reviewWaiting();
    if (waiting > 0) return `Review: ${waiting} waiting`;
    const active = this.reviewActiveSlots();
    if (active > 0) return `Review: ${active} active`;
    const integration = this.reviewLane().integration;
    return integration > 0 ? `Review: ${integration} integrating` : 'Review idle';
  });

  /** Tooltip for the review plane item. */
  readonly reviewTooltip = computed(() => {
    const snap = this.reviewSnapshot();
    const base = `${describeStatusBarReviewLane(this.reviewLane())} `
      + this.planeHostDetail('Review', this.slotsByRole().review);
    if (snap?.isStagnant) {
      return `${base} Warning: the review queue has not drained for >${snap.stagnantThresholdMinutes} minutes.`;
    }
    return base;
  });

  readonly autoCount = computed(() => {
    const status = this.jobService.runnerStatus();
    return Object.values(status.projects).filter(
      p => p.mode === 'auto-continuous' || p.mode === 'auto-single'
    ).length;
  });

  readonly latestCliRepair = computed(() => {
    const repairs = (this.jobService.runnerStatus().cliRepairs ?? [])
      .filter(item => item.outcome === 'failed'
        || item.outcome === 'attempting'
        || item.outcome === 'detected');
    return repairs.reduce<(typeof repairs)[number] | null>((latest, item) =>
      latest === null || Date.parse(item.occurredAt) > Date.parse(latest.occurredAt) ? item : latest,
    null);
  });

  readonly cliRepairLabel = computed(() => {
    const repair = this.latestCliRepair();
    if (!repair) return '';
    const parsed = Date.parse(repair.occurredAt);
    const time = Number.isFinite(parsed)
      ? new Intl.DateTimeFormat('en-US', { hour: '2-digit', minute: '2-digit' })
        .format(new Date(parsed))
      : 'unknown time';
    if (repair.outcome === 'attempting') return `CLI repair started at ${time}`;
    return repair.outcome === 'detected'
      ? `CLI broken since ${time}`
      : `CLI repair failed at ${time}`;
  });

  /** Screen-reader label for the same two acute outcomes the tone encodes. */
  readonly cliRepairWarningLabel = computed(() =>
    this.latestCliRepair()?.outcome === 'detected'
      ? 'CLI broken'
      : 'CLI repair failed');

  readonly projectCount = computed(() => this.projectNames().length || Object.keys(this.jobService.runnerStatus().projects).length);

  /** Count every project whose active run is on a quota fallback. */
  readonly fallbackCount = computed(() => Object.values(this.jobService.runnerStatus().projects)
    .filter(project => project.activeJobId && project.quotaFallbackModel).length);

  ngOnInit(): void {
    if (!this.shellAccess.operator()) return;
    this.remoteHosts.refresh();
    this.reviewQueue.refresh();
    this.hostLoadRefreshHandle = setVisibleInterval(
      () => { this.remoteHosts.refresh(); this.reviewQueue.refresh(); },
      HOST_LOAD_REFRESH_MS,
    );
  }

  ngOnDestroy(): void {
    clearVisibleInterval(this.hostLoadRefreshHandle);
  }

  runningTooltip(): string {
    const notClaiming = this.notClaiming();
    if (!notClaiming.length) return `Open execution hosts. ${this.runningDetail()}`;
    const reasons = notClaiming.map(host => `${host.name}: ${claimLoadGateLabel(host.claimLoadGate!)}.`).join(' ');
    return `Open ${notClaiming[0].name} in Execution Hosts. ${reasons} Running work continues. ${this.runningDetail()}`;
  }

  private runningDetail(): string {
    const truth = this.runningTruth();
    const coding = this.slotsByRole().coding;
    const execution = `Running ${truth.local + this.remoteActiveSlots()} - ${truth.local} local / ${this.remoteActiveSlots()} remote coding slots.`;
    const comparison = !coding.hasUtilization
      ? ' Fresh remote slot telemetry is unavailable.'
      : this.runningSourcesDiverge()
        ? ` Warning: Board leases report ${truth.remote} remote but host telemetry only reports ${coding.active} active slots; a runner may not be advertising.`
        : coding.active === truth.remote
          ? ` Board leases and host telemetry agree on ${truth.remote} remote ${truth.remote === 1 ? 'run' : 'runs'}.`
          : ` Host telemetry reports ${coding.active} active remote coding slots while the board reports ${truth.remote} remote runs.`;
    const hostDetail = this.planeHostDetail('Remote coding', coding);
    const load = this.hostLoad();
    if (!load) return `${execution}${comparison} ${hostDetail} Execution host load is unavailable.`;

    const loadDetail = `Execution host load ${load.load1.toFixed(1)} / ${load.cpuCores} cores `
      + `(${Math.round(load.ratio * 100)}%); ${load.activeSlots} active execution `
      + `${load.activeSlots === 1 ? 'slot' : 'slots'}.`;
    if (load.correlation === 'load-without-runs') {
      return `${execution}${comparison} ${hostDetail} ${loadDetail} Quiet consistency hint: host load is elevated without reported runs.`;
    }
    if (load.correlation === 'runs-without-load') {
      return `${execution}${comparison} ${hostDetail} ${loadDetail} Quiet consistency hint: reported runs and host load may not correspond.`;
    }
    return `${execution}${comparison} ${hostDetail} ${loadDetail}`;
  }

  autoTooltip(): string {
    return `${this.autoCount()} of ${this.projectCount()} project(s) have auto-pickup enabled.`;
  }

  private planeHostDetail(
    label: string,
    plane: ReturnType<typeof summarizeStatusBarSlotsByRole>['coding'],
  ): string {
    if (plane.hostCount === 0) return `${label} host detail is unavailable.`;
    const count = `${plane.hostCount} ${plane.hostCount === 1 ? 'host' : 'hosts'} connected`;
    const hosts = plane.hosts.map(host => {
      const utilization = host.active === null
        ? 'slot usage unavailable'
        : host.ceiling === null
          ? `${host.active} busy`
          : `${host.active}/${host.ceiling} slots busy`;
      return `${host.name}: ${utilization}`;
    }).join('; ');
    return `${label}: ${count}. ${hosts}.`;
  }

  navigateToExecutionHosts(): void {
    window.location.hash = withRouteSegment(
      window.location.hash,
      '/workspace/settings/environment',
    );
  }

  /** The runner entry opens the longest-closed host that is not claiming, else the host list. */
  openRunnerEntry(): void {
    const host = this.notClaiming()[0];
    if (!host) {
      this.navigateToExecutionHosts();
      return;
    }
    window.location.hash = withRouteSegment(
      window.location.hash,
      `/workspace/settings/environment?host=${encodeURIComponent(host.id)}`,
    );
  }

}
