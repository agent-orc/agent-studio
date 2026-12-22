import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { HostRecoveryService } from '../../services/host-recovery.service';
import { formatDuration, formatUtcMinute, symptomsText, type HostRecoveryView } from '../../models/host-recovery.model';

/**
 * Studio outages and the host after a restart (AGT-5350). The outage watch on
 * a second host hands each closed outage over once Studio answers again; this
 * panel lists start, end and duration. After an unclean stop of the API it
 * also names the units and containers of the Studio host that are not running.
 */
@Component({
  selector: 'app-host-recovery-panel',
  standalone: true,
  imports: [EmptyStateComponent, StatusIndicatorComponent],
  templateUrl: './host-recovery-panel.component.html',
  styleUrl: './host-recovery-panel.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HostRecoveryPanelComponent implements OnInit, OnDestroy {
  private readonly recovery = inject(HostRecoveryService);
  readonly view = signal<HostRecoveryView | null>(null);
  readonly error = signal<string | null>(null);
  readonly outages = computed(() => this.view()?.outages ?? []);
  readonly unclean = computed(() => this.view()?.previousRun.unclean ?? false);
  readonly hosts = computed(() => this.view()?.hosts ?? []);
  /** The warning tone stays only while a reported service is still down; once all run, the note turns quiet. */
  readonly stillDown = computed(() => this.hosts().some(host => host.notRunning.length > 0));
  readonly uncleanText = computed(() => {
    const started = this.view()?.previousRun.previousStartedAt;
    return started
      ? `The previous API process (started ${formatUtcMinute(started)}) ended without a clean shutdown.`
      : 'The previous API process ended without a clean shutdown.';
  });
  readonly symptoms = symptomsText;
  readonly duration = formatDuration;
  readonly utc = formatUtcMinute;
  private timer: ReturnType<typeof setInterval> | null = null;

  ngOnInit(): void {
    this.refresh();
    this.timer = setInterval(() => {
      if (!document.hidden) this.refresh();
    }, 60_000);
  }

  ngOnDestroy(): void {
    if (this.timer) clearInterval(this.timer);
  }

  refresh(): void {
    this.recovery.read().subscribe({
      next: value => { this.view.set(value); this.error.set(null); },
      error: () => this.error.set('Outage records are temporarily unavailable.'),
    });
  }
}
