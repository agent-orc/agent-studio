import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { isTerminalTaskState, type TaskInfo } from '../../../../models/task.model';
import { formatCompactDateTime } from '../../../../services/format.util';
import { clearVisibleInterval, setVisibleInterval } from '../../../../utils/visible-interval';
import { formatDuration } from '../prompt-pane/overview-pane/overview-pane-formatters';

type QuickChangeState = 'waiting' | 'prepared' | 'refused' | 'checking' | 'check-green' | 'check-red' | 'live' | 'tested' | 'taken-back';

/** One quick change with its short check and its switch in Beta or Master. Mirrors backend `QuickChangeRecord`. */
export interface QuickChange {
  state: QuickChangeState;
  target?: 'beta' | 'master';
  reason?: string | null;
  states: { state: QuickChangeState; atUtc: string }[];
  check?: {
    failedStep?: string | null;
    pictures: { name: string; width: number }[];
  } | null;
  /** The Master of Studio itself has no address (AGT-5570). */
  live?: { atUtc: string; address?: string | null } | null;
  /** Only for Master: when a Beta version that contains the change went live. */
  inBeta?: { atUtc: string } | null;
}

const VIEWS: Readonly<Record<QuickChangeState, { tone: StatusTone; text: string }>> = {
  waiting: { tone: 'neutral', text: 'Quick change is waiting' },
  prepared: { tone: 'running', text: 'Quick change prepared' },
  refused: { tone: 'warning', text: 'No quick change. The card continues as a normal card.' },
  checking: { tone: 'running', text: 'Short check is running' },
  'check-green': { tone: 'success', text: 'Short check passed' },
  'check-red': { tone: 'danger', text: 'Short check failed. The card continues as a normal card.' },
  live: { tone: 'running', text: 'Live, tests are still running' },
  tested: { tone: 'success', text: 'Live, all tests passed' },
  'taken-back': { tone: 'warning', text: 'Taken back' },
};

const targetOf = (change: QuickChange): 'Beta' | 'Master' => change.target === 'master' ? 'Master' : 'Beta';

/** The state in one sentence; the time and the reason belong to it. */
function textOf(change: QuickChange): string {
  if (change.state === 'taken-back' && change.reason) return `Taken back: ${change.reason}`;
  if (change.state === 'tested') return `Live in ${targetOf(change)}, all tests passed`;
  if (change.state !== 'live') return VIEWS[change.state].text;
  const since = change.live ? ` since ${formatCompactDateTime(change.live.atUtc)}` : '';
  return `Live in ${targetOf(change)}${since}, tests are still running`;
}

const REFRESH_MS = 5_000;

/**
 * AGT-5566, AGT-5567, AGT-5570, AGT-5571: how far the quick change of a card came, the pictures of
 * its short check and the link to the Beta or Master. Reads only cards with the quick
 * mark and stops asking once nothing changes by itself any more.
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
    // The time before a free place is no time of the quick change itself.
    const started = change.states.find(entry => entry.state !== 'waiting');
    const seconds = started ? Math.floor((this.now() - Date.parse(started.atUtc)) / 1000) : NaN;
    return {
      ...view,
      text: textOf(change),
      link: change.live?.address ? { address: change.live.address, text: `Open ${targetOf(change)}` } : null,
      inBeta: change.inBeta ? `In Beta since ${formatCompactDateTime(change.inBeta.atUtc)}` : null,
      started: Number.isFinite(seconds) ? `Started ${formatDuration(Math.max(0, seconds))} ago` : null,
      failedStep: change.check?.failedStep ?? null,
      reason: change.state === 'taken-back' ? null : change.reason ?? null,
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
    const change = this.change();
    if (!change) return !isTerminalTaskState(this.lane());
    // A passed check goes live by itself, and a change of the Master reaches the Beta later.
    // Studio itself has no Beta; its changes have no address.
    return change.state === 'waiting' || change.state === 'prepared' || change.state === 'checking' || change.state === 'live'
      || change.state === 'check-green'
      || change.state === 'tested' && change.target === 'master' && !change.inBeta && !!change.live?.address;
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
