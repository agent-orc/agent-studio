import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, computed, inject, input, signal } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { NotificationComponent, type NotificationKind } from '@studio/ui/components/notification/notification.component';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { NO_REASON, groupQueueWaits, type QueueWaitItem } from './queue-wait-reasons';

interface RemoteQueueStarvationSnapshot {
  active: boolean;
  waitingTaskCount: number;
  availableSlots: number;
  thresholdMinutes: number;
  claimProgressStalled: boolean;
  lastSuccessfulClaimAt: string | null;
  hasRejections: boolean;
  buildProfileGateBlockedTaskCount: number;
  oldestEnteredLaneAt: string | null;
  observedAt: string;
  items: QueueWaitItem[];
  signal?: 'limited' | 'paused' | 'stalled' | null;
  providerLimits?: ProviderLimitStatus[];
  pickupPauses?: RunnerPickupPause[];
}

interface ProviderLimitStatus {
  cliType: string;
  observedAt: string;
  limitedUntil: string;
  reason: string;
  resetTimeReported: boolean;
}

interface RunnerPickupPause {
  projectName: string;
  reason: string;
  pausedAt: string | null;
  autoResumeAt: string | null;
}

@Component({
  selector: 'app-remote-queue-starvation-banner',
  standalone: true,
  imports: [NgTemplateOutlet, NotificationComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './remote-queue-starvation-banner.html',
  styleUrl: './remote-queue-starvation-banner.scss',
})
export class RemoteQueueStarvationBannerComponent implements OnInit, OnDestroy {
  private readonly http = inject(HttpClient);
  private pollTimer: ReturnType<typeof setInterval> | null = null;

  readonly projects = input<readonly string[]>([]);
  readonly snapshot = signal<RemoteQueueStarvationSnapshot | null>(null);
  readonly visibleItems = computed(() => {
    const snapshot = this.snapshot();
    if (!snapshot?.active) return [];
    const projects = this.projects();
    if (projects.length === 0) return snapshot.items;
    const visible = new Set(projects.map(project => project.toLowerCase()));
    return snapshot.items.filter(item => visible.has(item.projectName.toLowerCase()));
  });
  readonly availableSlots = computed(() => this.snapshot()?.availableSlots ?? 0);
  readonly thresholdMinutes = computed(() => this.snapshot()?.thresholdMinutes ?? 0);
  readonly buildProfileGateBlockedCount = computed(() =>
    this.visibleItems().filter(item => item.blockReasonCode === 'build-profile-gate').length);
  readonly providerLimits = computed(() => this.snapshot()?.providerLimits ?? []);
  readonly pickupPauses = computed(() => {
    const pauses = this.snapshot()?.pickupPauses ?? [];
    const projects = this.projects();
    if (projects.length === 0) return pauses;
    const visible = new Set(projects.map(project => project.toLowerCase()));
    return pauses.filter(pause => visible.has(pause.projectName.toLowerCase()));
  });
  /** AGT-5684: the visible tasks by reason; the first group is the headline. */
  readonly waitGroups = computed(() => groupQueueWaits(this.visibleItems()));
  readonly noReason = NO_REASON;
  /** Only the reason groups can be calm; a limit, a pause and the build profile gate stay warnings. */
  readonly kind = computed<NotificationKind>(() =>
    this.providerLimits().length === 0 && this.pickupPauses().length === 0
      && this.buildProfileGateBlockedCount() === 0 && !this.waitGroups().some(group => group.needsPerson)
      ? 'info' : 'warning');
  readonly claimProgressStalled = computed(() => this.snapshot()?.claimProgressStalled ?? false);
  readonly showBanner = computed(() =>
    this.providerLimits().length > 0
    || this.pickupPauses().length > 0
    || this.visibleItems().length > 0);

  formatLimitTime(value: string): string {
    const parsed = new Date(value);
    return Number.isNaN(parsed.getTime()) ? value : parsed.toLocaleString('en-US');
  }

  cliLabel(cliType: string): string {
    return cliType.length === 0 ? 'Provider' : cliType[0].toUpperCase() + cliType.slice(1);
  }

  /** Keeps the board filters in the address; a modified click opens the plain link in a new tab. */
  openRoute(event: MouseEvent, route: string): void {
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    window.location.hash = withRouteSegment(window.location.hash, route);
  }

  ngOnInit(): void {
    this.refresh();
    this.pollTimer = setInterval(() => this.refresh(), 15_000);
  }

  ngOnDestroy(): void {
    if (this.pollTimer) clearInterval(this.pollTimer);
  }

  private refresh(): void {
    this.http.get<RemoteQueueStarvationSnapshot>('/api/runner/queue-starvation').subscribe({
      next: snapshot => this.snapshot.set(snapshot),
      error: () => this.snapshot.set(null),
    });
  }
}
