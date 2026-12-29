import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { clearVisibleInterval, setVisibleInterval } from '../../../utils/visible-interval';
import { endpoint, type WishView } from '../quick-wish/quick-wish.model';

const status: Record<string, { label: string; tone: StatusTone }> = {
  waiting: { label: 'Waiting', tone: 'neutral' },
  coding: { label: 'Coding', tone: 'running' },
  prepared: { label: 'Short check', tone: 'running' },
  checking: { label: 'Short check', tone: 'running' },
  'check-green': { label: 'Short check passed', tone: 'success' },
  live: { label: 'Live', tone: 'success' },
  tested: { label: 'All tests passed', tone: 'success' },
  'taken-back': { label: 'Taken back', tone: 'neutral' },
  refused: { label: 'This became a normal card', tone: 'warning' },
  'check-red': { label: 'This became a normal card', tone: 'danger' },
};

@Component({
  selector: 'app-running-change',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './running-change.html',
  styleUrl: './running-change.scss',
})
export class RunningChangeComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly project = input.required<string>();
  readonly item = input.required<WishView>();
  readonly phone = input(false);
  readonly refresh = output<void>();
  readonly now = signal(Date.now());
  readonly busy = signal(false);
  readonly error = signal('');
  readonly record = computed(() => this.item().record);
  readonly key = computed(() => this.record()?.cardKey ?? this.item().card!.key);
  readonly target = computed(() => (this.record()?.target ?? this.item().card?.quick.target) === 'master' ? 'Master' : 'Beta');
  readonly url = computed(() => `${endpoint(this.project())}/${encodeURIComponent(this.key())}`);
  readonly state = computed(() => this.record()?.state ?? (this.item().card?.state === '3-progress' ? 'coding' : 'waiting'));
  private readonly serverPhase = computed(() => {
    const job = this.record()?.job;
    return job?.state === 'switching' ? job.step : null;
  });
  readonly steps = computed(() => this.record()?.server && this.state() !== 'waiting'
    ? ['Coding', 'Short check', 'Switch', 'Live', 'All tests']
    : ['Waiting', 'Coding', 'Short check', 'Live', 'All tests']);
  readonly stepIndex = computed(() => {
    const steps = this.steps();
    if (this.serverPhase()) return steps.indexOf('Switch');
    switch (this.state()) {
      case 'waiting': return steps.indexOf('Waiting');
      case 'coding': return steps.indexOf('Coding');
      case 'live': return steps.indexOf('Live');
      case 'tested': return steps.indexOf('All tests');
      default: return steps.indexOf('Short check');
    }
  });
  readonly normal = computed(() => ['refused', 'check-red'].includes(this.state()));
  readonly live = computed(() => ['live', 'tested'].includes(this.state()));
  readonly pending = computed(() => this.live() && !!this.record()?.reason);
  readonly current = computed(() => {
    switch (this.serverPhase()) {
      case 'trial': return { label: 'Trial start', tone: 'running' as const };
      case 'waiting': return { label: 'Waiting for a quiet moment', tone: 'running' as const };
      case 'restart': return { label: 'Restart', tone: 'warning' as const };
    }
    return this.pending() ? { label: 'Undo in progress', tone: 'running' as const }
      : status[this.state()] ?? status['waiting'];
  });
  readonly address = computed(() => {
    const address = this.record()?.live?.address;
    if (!address) return this.target() === 'Master' ? '/' : null;
    return /^https?:\/\//i.test(address) ? address : null;
  });
  readonly elapsed = computed(() => {
    const record = this.record();
    const start = this.item().card?.quick.at ?? record?.states[0].atUtc;
    const end = record?.live?.atUtc ?? (this.normal() ? record?.states.at(-1)?.atUtc : null);
    const seconds = Math.max(0, Math.floor(((end ? Date.parse(end) : this.now()) - Date.parse(start!)) / 1000));
    return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
  });

  constructor() {
    effect(cleanup => {
      if (this.record()?.live || this.normal()) return;
      const timer = setVisibleInterval(() => this.now.set(Date.now()), 1000);
      cleanup(() => clearVisibleInterval(timer));
    });
  }

  undo(): void {
    if (this.busy() || this.pending() || !this.live()) return;
    const above = this.item().above;
    const others = above.length ? ` This also takes back ${above.join(', ')}.` : '';
    const restart = this.item().restartsOnUndo ? ' Studio restarts once more for about one minute.' : '';
    if (!window.confirm(`Restore the version before ${this.key()} on ${this.target()}?${others}${restart} The cards stay in review and integration.`)) return;
    this.busy.set(true);
    this.error.set('');
    this.http.post(`${this.url()}/undo`, { above }).pipe(takeUntilDestroyed(this.destroy)).subscribe({
      next: () => { this.refresh.emit(); this.busy.set(false); },
      error: error => {
        this.error.set(error.error?.message ?? 'Could not confirm Undo. Check the live version and retry.');
        this.busy.set(false);
        this.refresh.emit();
      },
    });
  }
}
