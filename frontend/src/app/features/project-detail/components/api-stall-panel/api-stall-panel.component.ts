import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { ApiLatencySnapshot } from '../../../../models/api-latency.model';
import type { ApiMemoryBoundedCache, ApiMemorySnapshot } from '../../../../models/api-memory.model';
import type { ApiStallSnapshot } from '../../../../models/api-stall.model';
import { ApiLatencyService } from '../../../../services/api-latency.service';
import { ApiMemoryService } from '../../../../services/api-memory.service';
import { ApiStallService } from '../../../../services/api-stall.service';

const POLL_MS = 60_000;
const SHOWN_STALLS = 5;
const SHOWN_ROUTES = 5;
const LATENCY_MS = new Intl.NumberFormat('en-GB', { maximumFractionDigits: 1 });
const SHOWN_CACHES = 8;
const GIB = 1024 ** 3;
const MIB = 1024 ** 2;
const CACHE_LABELS: Record<string, string> = {
  'git-sha-range': 'Git SHA-range answers',
  'git-head-keyed': 'Git answers by HEAD',
  'board-bodies': 'Board bodies',
  'search-task-text': 'Search card text',
};

/**
 * Operations: responsiveness of the Studio API itself (AGT-3369). The API's
 * stall detector records every timer tick that ran late; a tick five seconds
 * late or more inside the last hour is an alarm. The panel stays quiet while
 * no stall is recorded and hides itself when the route is not readable.
 * AGT-4744: it also shows the API's memory against its limit and, once the
 * API passed its warning share, when that was and the largest owners.
 * AGT-4797: and the allocation churn (allocation rate, gen2 collections per
 * minute, GC pause share) with its own warning.
 * AGT-4798: it lists the byte-budgeted caches with their entries, estimated
 * size and budget.
 */
@Component({
  selector: 'app-api-stall-panel',
  standalone: true,
  imports: [AppTooltipDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './api-stall-panel.component.html',
  styleUrl: './api-stall-panel.component.scss',
})
export class ApiStallPanelComponent {
  private readonly stalls = inject(ApiStallService);
  private readonly latencyReads = inject(ApiLatencyService);
  private readonly memoryReads = inject(ApiMemoryService);
  readonly snapshot = signal<ApiStallSnapshot | null>(null);
  readonly latency = signal<ApiLatencySnapshot | null>(null);
  readonly slowestRoutes = computed(() => [...(this.latency()?.lastHour ?? [])]
    .sort((a, b) => b.p95Ms - a.p95Ms)
    .slice(0, SHOWN_ROUTES));
  readonly memory = signal<ApiMemorySnapshot | null>(null);
  readonly memoryLabel = computed(() => {
    switch (this.memory()?.status) {
      case 'critical': return 'Memory critical';
      case 'warning': return 'Memory high';
      default: return 'Memory normal';
    }
  });
  /** Null until the API has two readings to average, and on hosts without churn fields. */
  readonly allocationRate = computed(() => {
    const rate = this.memory()?.allocationBytesPerSecond;
    return typeof rate === 'number' ? rate : null;
  });
  readonly churnLabel = computed(() => this.memory()?.churnStatus === 'warning' ? 'Churn high' : 'Churn normal');
  readonly caches = computed(() => {
    const caches = this.memory()?.caches;
    return caches && Array.isArray(caches.items) && caches.items.length > 0 ? caches : null;
  });
  readonly shown = computed(() => this.snapshot()?.recent.slice(0, SHOWN_STALLS) ?? []);
  /** AGT-4799: the largest bounded caches by estimated bytes. */
  readonly boundedCaches = computed(() => [...(this.memory()?.boundedCaches ?? [])]
    .sort((a, b) => b.estimatedBytes - a.estimatedBytes)
    .slice(0, SHOWN_CACHES));
  readonly statusLabel = computed(() => {
    switch (this.snapshot()?.status) {
      case 'alarm': return 'Stalled';
      case 'warning': return 'Slow';
      default: return 'Responsive';
    }
  });

  constructor() {
    this.refresh();
    const timer = setInterval(() => this.refresh(), POLL_MS);
    inject(DestroyRef).onDestroy(() => clearInterval(timer));
  }

  refresh(): void {
    this.stalls.getSnapshot().subscribe({
      next: value => this.snapshot.set(value),
      error: () => this.snapshot.set(null),
    });
    this.latencyReads.getSnapshot().subscribe({
      next: value => this.latency.set(Array.isArray(value?.lastHour) && Array.isArray(value?.warnings) ? value : null),
      error: () => this.latency.set(null),
    });
    this.memoryReads.getSnapshot().subscribe({
      // A host without the route may answer with another shape; show nothing then.
      next: value => this.memory.set(typeof value?.usedBytes === 'number' && value.limitBytes > 0 ? value : null),
      error: () => this.memory.set(null),
    });
  }

  milliseconds(ms: number): string {
    return LATENCY_MS.format(ms);
  }

  gib(bytes: number): string {
    return (bytes / GIB).toFixed(1);
  }

  mib(bytes: number): string {
    return Math.round(bytes / MIB).toString();
  }

  minutes(seconds: number): string {
    return (seconds / 60).toFixed(1);
  }

  /** One decimal, so a small cache does not read as empty. */
  mibExact(bytes: number): string {
    return (bytes / MIB).toFixed(1);
  }

  cacheLabel(name: string): string {
    return CACHE_LABELS[name] ?? name;
  }

  size(bytes: number): string {
    return (bytes / MIB).toFixed(1);
  }

  count(value: number): string {
    return value.toLocaleString('en-GB');
  }

  limit(cache: ApiMemoryBoundedCache): string {
    if (cache.limitBytes !== null) return `${this.size(cache.limitBytes)} MiB`;
    if (cache.limitEntries !== null) return `${this.count(cache.limitEntries)} entries`;
    return 'none';
  }

  seconds(ms: number): string {
    return `${(ms / 1000).toFixed(1)} s`;
  }

  time(iso: string): string {
    const at = new Date(iso);
    return Number.isNaN(at.getTime()) ? iso : at.toLocaleString('en-GB');
  }
}
