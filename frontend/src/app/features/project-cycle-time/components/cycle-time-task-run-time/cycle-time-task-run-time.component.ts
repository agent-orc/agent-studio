import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import type { HttpErrorResponse } from '@angular/common/http';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { ProjectCycleTimeService } from '../../services/project-cycle-time.service';
import { RUN_TIME_CATEGORIES, RUN_TIME_CATEGORY_LABELS, type RunTimeBreakdown } from '../../models/project-run-time.model';
import { formatHours, formatMinutes, formatShare } from '../cycle-time-run-time/run-time-format';

interface AttemptRow {
  attempt: RunTimeBreakdown;
  kind: string;
  started: string;
  executor: string;
  wall: string;
  segments: { category: string; label: string; percent: number }[];
  split: string;
  checks: string;
}

/**
 * One card's stored run-time breakdowns: every coding run, review and
 * integration check with its wall time, category split and checks. Used in
 * the card detail (collapsed behind a disclosure) and in the cycle-time
 * drill-down (open).
 */
@Component({
  selector: 'app-cycle-time-task-run-time',
  standalone: true,
  imports: [DisclosureMarkerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './cycle-time-task-run-time.component.html',
  styleUrl: './cycle-time-task-run-time.component.scss',
})
export class CycleTimeTaskRunTimeComponent {
  private readonly api = inject(ProjectCycleTimeService);

  readonly projectName = input.required<string>();
  readonly taskKey = input.required<string>();
  /** Card detail: start collapsed and load on first open. */
  readonly collapsible = input(false);

  readonly open = signal(false);
  readonly attempts = signal<RunTimeBreakdown[] | null>(null);
  readonly error = signal<string | null>(null);

  readonly rows = computed<AttemptRow[]>(() => (this.attempts() ?? []).map(attempt => {
    const total = Object.values(attempt.categories).reduce((sum: number, s) => sum + (s ?? 0), 0);
    const model = attempt.categories.model ?? 0;
    return {
      attempt,
      kind: attempt.kind === 'coding' ? 'Coding run' : attempt.kind === 'review' ? 'Review' : 'Integration check',
      started: new Date(attempt.startedAt).toLocaleString('en-GB', { dateStyle: 'medium', timeStyle: 'short', timeZone: 'UTC' }) + ' UTC',
      executor: [attempt.host, attempt.cli, attempt.model, attempt.thinkingLevel].filter(Boolean).join(' · ') || '–',
      wall: formatMinutes(attempt.wallSeconds) + (attempt.finished ? '' : ' (did not finish)'),
      segments: RUN_TIME_CATEGORIES.filter(c => (attempt.categories[c] ?? 0) > 0).map(c => ({
        category: c,
        label: `${RUN_TIME_CATEGORY_LABELS[c]} ${formatHours(attempt.categories[c] ?? 0)}`,
        percent: total > 0 ? ((attempt.categories[c] ?? 0) / total) * 100 : 0,
      })),
      split: attempt.kind === 'integration' ? attempt.outcome ?? '–'
        : !attempt.hasCommandEvents ? 'no command events recorded'
        : `model ${formatShare(total > 0 ? model / total : null)}`,
      checks: attempt.checks.length === 0 ? '–'
        : `${attempt.checks.length} (${attempt.checks.filter(c => c.timedOut).length} timed out, ${attempt.checks.filter(c => c.failed).length} failed)`,
    };
  }));

  constructor() {
    effect(() => {
      const project = this.projectName();
      const key = this.taskKey();
      const collapsible = this.collapsible();
      untracked(() => {
        this.attempts.set(null);
        if (!collapsible || this.open()) this.load(project, key);
      });
    });
  }

  toggle(): void {
    this.open.update(value => !value);
    if (this.open() && this.attempts() === null) this.load(this.projectName(), this.taskKey());
  }

  private requestSeq = 0;

  private load(project: string, key: string): void {
    if (!project || !key) return;
    const seq = ++this.requestSeq;
    this.error.set(null);
    this.api.loadRunTimeTask(project, key).subscribe({
      next: response => {
        if (seq === this.requestSeq) this.attempts.set(Array.isArray(response?.attempts) ? response.attempts : []);
      },
      error: (err: HttpErrorResponse) => {
        if (seq !== this.requestSeq) return;
        this.attempts.set([]);
        this.error.set(err?.error?.error ?? err?.message ?? 'Could not load the run-time breakdown.');
      },
    });
  }
}
