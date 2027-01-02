import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, linkedSignal, signal, type WritableSignal } from '@angular/core';
import { Subject, takeUntil } from 'rxjs';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/pending-button.directive';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { formatUtc, formatUtcTime } from '../../models/run-figures';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import { combineReads, firstLoad, staleSince, type FirstLoadValue } from '../../../../utils/first-load';
import {
  DISTRIBUTION_MODES, activeStepMoves, describeRoute, formatHours, formatPct, formatPoints, isDistributionMode, modeDescription, modeLabel,
  moveTarget, roundRows, roundStatusLabel, roundStatusTone, stepLabel, windowRows, windowStateLabel, windowStateTone,
  type CardMove, type DistributionMode, type DistributionModeState, type DistributionRound, type QuotaOutlookWindow,
  type StepMove,
} from '../../models/run-distribution';

const REFRESH_MS = 60_000;
const ROUND_LIMIT = 20;
const MODE_PATH = '/api/model-selection/policy/quota-distribution';

/**
 * Operations Distribution view (AGT-5248, QD-D6 option B): each provider
 * window with its distribution state, the active card and review step moves
 * with undo, the last rounds with undo per round, and the mode switch for a session that
 * holds `workspace.settings.write`. Reads `GET /api/cli/quota/outlook`,
 * `GET /api/quota-distribution/active`, `GET /api/quota-distribution/step-moves`,
 * `GET /api/quota-distribution/rounds`
 * and the mode; refreshes every minute and after each undo.
 * A failed refresh keeps the last values and names their time (AGT-5440).
 */
@Component({
  selector: 'app-run-distribution',
  imports: [FirstLoadComponent, PendingButtonDirective, SegmentedControlComponent, StatusIndicatorComponent],
  templateUrl: './run-distribution.html',
  styleUrl: './run-distribution.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunDistributionComponent {
  private readonly http = inject(HttpClient);

  protected readonly outlookRead = this.read<QuotaOutlookWindow[]>('/api/cli/quota/outlook');
  protected readonly activeRead = this.read<CardMove[]>('/api/quota-distribution/active');
  protected readonly stepsRead = this.read<StepMove[]>('/api/quota-distribution/step-moves');
  protected readonly roundsRead = this.read<DistributionRound[]>(`/api/quota-distribution/rounds?limit=${ROUND_LIMIT}`);
  private readonly modeSaved = new Subject<void>();
  protected readonly modeRead = firstLoad(this.http.get<DistributionModeState>(MODE_PATH).pipe(takeUntil(this.modeSaved)), REFRESH_MS);
  /** The count of active moves adds both groups, so it needs both answers. */
  protected readonly movesRead = combineReads(this.activeRead, this.stepsRead);
  /** The time of the oldest values shown while a refresh fails. */
  protected readonly stale = computed(() =>
    staleSince([this.outlookRead, this.activeRead, this.stepsRead, this.roundsRead, this.modeRead]));

  /** Moves undone in this view; hidden at once, before the next read confirms it. */
  private readonly undone = signal<ReadonlySet<string>>(new Set());
  protected readonly pendingMoves = signal<ReadonlySet<string>>(new Set());
  protected readonly pendingRounds = signal<ReadonlySet<string>>(new Set());
  protected readonly modePending = signal(false);
  protected readonly error = signal<string | null>(null);

  private readonly rounds = computed(() => this.roundsRead.value() ?? []);
  protected readonly windows = computed(() => windowRows(this.outlookRead.value() ?? [], this.rounds()));
  protected readonly moves = computed(() => {
    const undone = this.undone();
    return (this.activeRead.value() ?? [])
      .filter(move => !undone.has(move.id))
      .sort((a, b) => a.until.localeCompare(b.until) || a.cardKey.localeCompare(b.cardKey, undefined, { numeric: true }));
  });
  protected readonly stepMoves = computed(() => {
    const undone = this.undone();
    return activeStepMoves(this.stepsRead.value() ?? []).filter(move => !undone.has(move.id));
  });
  protected readonly roundList = computed(() => roundRows(this.rounds()));
  /** The server's mode; a successful switch sets it until the next successful read; a failed one keeps it. */
  protected readonly mode = linkedSignal(() => this.modeRead.value()?.mode ?? null);
  protected readonly canChangeMode = computed(() => this.modeRead.value()?.canChange === true);
  protected readonly modeOptions: readonly SegmentedOption<DistributionMode>[] = DISTRIBUTION_MODES.map(mode => ({
    value: mode, label: modeLabel(mode), testid: `distribution-mode-${mode}`, tooltip: modeDescription(mode),
  }));
  protected readonly selectedMode = computed<DistributionMode>(() => {
    const mode = this.mode();
    return mode && isDistributionMode(mode) ? mode : 'off';
  });

  protected readonly utc = formatUtc;
  protected readonly utcTime = formatUtcTime;
  protected readonly hours = formatHours;
  protected readonly pct = formatPct;
  protected readonly points = formatPoints;
  protected readonly route = describeRoute;
  protected readonly target = moveTarget;
  protected readonly stepLabel = stepLabel;
  protected readonly stateLabel = windowStateLabel;
  protected readonly stateTone = windowStateTone;
  protected readonly roundTone = roundStatusTone;
  protected readonly roundLabel = roundStatusLabel;
  protected readonly modeLabel = modeLabel;
  protected readonly modeDescription = modeDescription;

  protected decisionHref(id: string): string {
    return `#/decisions/${encodeURIComponent(id)}`;
  }

  protected undoMove(move: CardMove): void {
    this.undo('moves', move.id, move.cardKey);
  }

  protected undoStep(move: StepMove): void {
    this.undo('step-moves', move.id, `${stepLabel(move)} in ${move.project}`);
  }

  private undo(kind: 'moves' | 'step-moves', id: string, name: string): void {
    if (this.pendingMoves().has(id)) return;
    this.error.set(null);
    this.pendingMoves.update(ids => new Set(ids).add(id));
    this.http.post(`/api/quota-distribution/${kind}/${encodeURIComponent(id)}/undo`, {}).subscribe({
      next: () => {
        this.undone.update(ids => new Set(ids).add(id));
        this.settle(this.pendingMoves, id);
        this.reload();
      },
      error: (failure: unknown) => {
        this.settle(this.pendingMoves, id);
        this.error.set(`Could not undo the move of ${name}: ${reasonOf(failure)}.`);
      },
    });
  }

  protected undoRound(id: string): void {
    if (this.pendingRounds().has(id)) return;
    this.error.set(null);
    this.pendingRounds.update(ids => new Set(ids).add(id));
    this.http.post<DistributionRound>(`/api/quota-distribution/rounds/${encodeURIComponent(id)}/undo`, {}).subscribe({
      next: () => {
        this.settle(this.pendingRounds, id);
        this.reload();
      },
      error: (failure: unknown) => {
        this.settle(this.pendingRounds, id);
        this.error.set(`Could not undo round ${id}: ${reasonOf(failure)}.`);
        this.reload();
      },
    });
  }

  protected setMode(mode: DistributionMode): void {
    if (this.modePending() || mode === this.mode()) return;
    this.error.set(null);
    this.modePending.set(true);
    this.http.put<{ mode: string }>(MODE_PATH, { mode }).subscribe({
      next: saved => {
        // Discard any poll started before the save. The next minute starts a fresh read.
        this.modeSaved.next();
        this.mode.set(saved.mode);
        this.modePending.set(false);
      },
      error: (failure: unknown) => {
        this.modePending.set(false);
        this.error.set(`Could not switch the mode to ${modeLabel(mode)}: ${reasonOf(failure)}.`);
      },
    });
  }

  private settle(pending: WritableSignal<ReadonlySet<string>>, id: string): void {
    pending.update(ids => {
      const next = new Set(ids);
      next.delete(id);
      return next;
    });
  }

  /** After an undo the figures are read at once, not at the next minute. */
  private reload(): void {
    for (const read of [this.outlookRead, this.activeRead, this.stepsRead, this.roundsRead, this.modeRead]) read.retry();
  }

  /** Read on open and every minute; keeps the last value while a refresh runs or fails. */
  private read<T>(url: string): FirstLoadValue<T> {
    return firstLoad(this.http.get<T>(url), REFRESH_MS);
  }
}

/** The refusal code a distribution route returns, else the HTTP status. */
function reasonOf(failure: unknown): string {
  if (failure instanceof HttpErrorResponse) {
    const body: unknown = failure.error;
    if (body && typeof body === 'object' && typeof (body as { error?: unknown }).error === 'string')
      return (body as { error: string }).error;
    if (failure.status === 404) return 'not found';
    if (failure.status === 403) return 'not allowed';
    return failure.status ? `HTTP ${failure.status}` : 'no answer';
  }
  return 'unknown error';
}
