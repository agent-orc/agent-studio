import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { isTerminalTaskState, type TaskInfo } from '../../../../models/task.model';
import { clearVisibleInterval, setVisibleInterval } from '../../../../utils/visible-interval';
import { formatDuration } from '../prompt-pane/overview-pane/overview-pane-formatters';

type QuickChangeState = 'prepared' | 'refused' | 'checking' | 'check-green' | 'check-red';

/** One quick change with its short check. Mirrors backend `QuickChangeRecord`. */
export interface QuickChange {
  state: QuickChangeState;
  reason?: string | null;
  states: { state: QuickChangeState; atUtc: string }[];
  check?: {
    failedStep?: string | null;
    pictures: { name: string; width: number }[];
  } | null;
}

const VIEWS: Readonly<Record<QuickChangeState, { tone: StatusTone; text: string }>> = {
  prepared: { tone: 'running', text: 'Quick change prepared' },
  refused: { tone: 'warning', text: 'No quick change. The card continues as a normal card.' },
  checking: { tone: 'running', text: 'Short check is running' },
  'check-green': { tone: 'success', text: 'Short check passed' },
  'check-red': { tone: 'danger', text: 'Short check failed. The card continues as a normal card.' },
};

const REFRESH_MS = 5_000;

/**
 * AGT-5566: how far the quick change of a card came, and the pictures of its
 * short check. Reads only cards with the quick mark and stops asking once the
 * check has a result.
 */
@Component({
  selector: 'app-quick-change-panel',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './quick-change-panel.component.html',
  styleUrl: './quick-change-panel.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QuickChangePanelComponent {
  private readonly http = inject(HttpClient);
  readonly task = input.required<TaskInfo>();
  private readonly change = signal<QuickChange | null>(null);
  private readonly now = signal(Date.now());

  /** The record of this card; null for a card without the quick mark. */
  private readonly url = computed(() => {
    const task = this.task();
    return task.quick
      ? `/api/projects/${encodeURIComponent(task.projectName)}/deploy/quick-changes/${encodeURIComponent(task.key || task.id)}`
      : null;
  });
  private readonly lane = computed(() => this.task().state);

  readonly view = computed(() => {
    const change = this.change();
    const view = change ? VIEWS[change.state] : null;
    if (!change || !view) return null;
    const seconds = Math.floor((this.now() - Date.parse(change.states[0]?.atUtc)) / 1000);
    return {
      ...view,
      started: Number.isFinite(seconds) ? `Started ${formatDuration(Math.max(0, seconds))} ago` : null,
      failedStep: change.check?.failedStep ?? null,
      reason: change.reason ?? null,
      pictures: (change.check?.pictures ?? []).map(picture => ({
        ...picture,
        label: picture.name.replace(/(-\d+)?\.png$/, ''),
        url: `${this.url()}/pictures/${encodeURIComponent(picture.name)}`,
      })),
    };
  });

  constructor() {
    effect(() => {
      this.url();
      untracked(() => this.change.set(null));
    });
    effect(() => {
      this.lane();
      if (this.url()) untracked(() => this.load());
    });
    const timer = setVisibleInterval(() => {
      if (!this.url()) return;
      this.now.set(Date.now());
      if (this.isOpen()) this.load();
    }, REFRESH_MS);
    inject(DestroyRef).onDestroy(() => clearVisibleInterval(timer));
  }

  private isOpen(): boolean {
    const state = this.change()?.state;
    return state ? state === 'prepared' || state === 'checking' : !isTerminalTaskState(this.lane());
  }

  private load(): void {
    const url = this.url();
    if (!url) return;
    this.http.get<QuickChange | null>(url).subscribe({
      next: change => {
        if (url !== this.url()) return;
        this.now.set(Date.now());
        this.change.set(change);
      },
      // The last known state stays visible; the next round asks again.
      error: () => undefined,
    });
  }
}
