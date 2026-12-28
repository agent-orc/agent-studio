import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { decisionError } from '../decision-action.service';
import { DECISION_BATCH_STORAGE_KEY, readStoredDecisionBatch, decisionBatchCandidates, type DecisionQueueRow } from '../decision-queue';
import { DecisionMemberListComponent, type DecisionMemberRow } from '../decision-member-list/decision-member-list';
import {
  APPROVAL_SHEET_LIMIT, OUTCOME_LABEL, batchTotals, decisionBatchGroups, reconcileBatch,
  type DecisionBatchEntry, type DecisionBatchGroup, type DecisionBatchOutcome, type DecisionBatchJob, type DecisionBatchPreview,
} from './decision-batch.model';

const PREVIEW_PATH = '/api/tasks/batch-move/preview';
const MOVE_PATH = '/api/tasks/batch-move';
const POLL_MS = 1000;

interface StoredBatch {
  idempotencyKey: string;
  jobId: string | null;
  group: Pick<DecisionBatchGroup, 'key' | 'project' | 'decisionKind' | 'headline'>;
  entries: DecisionBatchEntry[];
}

const AUTHORITY_LABEL: Record<DecisionBatchGroup['authority'], string> = {
  routine: 'Routine acceptance',
  'approval-sheet': 'Needs the operator approval sheet',
  'human-only': 'A person or deploy must act first',
  refused: 'Cannot be accepted in a batch',
};

const OUTCOME_ORDER: readonly DecisionBatchOutcome[] = ['applied', 'skipped', 'failed', 'not-run', 'deselected', 'pending'];

/**
 * AGT-4309 - previews the desk's Human Review occurrences as same-kind groups,
 * lets the owner edit or deselect members of a routine group, and submits the
 * rest through the ordinary batch move with each member's frozen revision.
 * Elevated exceptions go to the AGT-4018 approval sheet; nothing else is
 * answerable here.
 */
@Component({
  selector: 'app-decision-batch',
  standalone: true,
  imports: [DecisionMemberListComponent],
  templateUrl: './decision-batch.html',
  styleUrl: './decision-batch.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionBatchComponent {
  readonly rows = input.required<readonly DecisionQueueRow[]>();
  /** Emitted after a job ends so the desk refreshes the cleared occurrences. */
  readonly settled = output<void>();
  /** Whether a submitted group is kept for reconnect. */
  readonly kept = output<boolean>();
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);

  readonly candidates = computed(() => decisionBatchCandidates(this.rows()));
  /** A group needs two occurrences; a stored submission stays visible until dismissed. */
  readonly visible = computed(() => this.candidates().length >= 2 || this.stored() !== null);
  readonly preview = signal<DecisionBatchPreview | null>(null);
  readonly groups = computed(() => decisionBatchGroups(this.preview()?.members ?? []));
  readonly activeKey = signal<string | null>(null);
  readonly active = computed(() => this.groups().find(group => group.key === this.activeKey()) ?? null);
  readonly entries = signal<DecisionBatchEntry[]>([]);
  readonly stored = signal<StoredBatch | null>(readStored());
  readonly job = signal<DecisionBatchJob | null>(null);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly stale = signal<readonly string[]>([]);
  readonly results = computed(() => {
    const stored = this.stored();
    return stored?.jobId ? reconcileBatch(stored.entries, this.job()) : [];
  });
  readonly memberRows = computed(() => this.entries().map((entry): DecisionMemberRow => ({
    ...memberRow(entry), stale: this.stale().includes(entry.member.jobId),
    note: [entry.member.headline, entry.member.reservation].filter(Boolean).join(' · '),
  })));
  readonly resultRows = computed(() => this.results().map((row): DecisionMemberRow => ({
    ...memberRow(row), outcome: row.outcome, cause: row.cause,
  })));
  readonly totals = computed(() => batchTotals(this.results()));
  readonly finished = computed(() => ['completed', 'failed'].includes(this.job()?.status ?? ''));
  readonly selectedCount = computed(() => this.entries().filter(entry => entry.selected).length);
  readonly authorityLabel = AUTHORITY_LABEL;
  readonly outcomeLabel = OUTCOME_LABEL;
  readonly outcomeOrder = OUTCOME_ORDER;
  readonly approvalLimit = APPROVAL_SHEET_LIMIT;
  private timer: ReturnType<typeof setTimeout> | null = null;

  constructor() {
    this.destroyRef.onDestroy(() => this.stopPolling());
    const stored = this.stored();
    if (stored?.jobId) this.poll(stored.jobId);
    // The response of the last submission was lost: the same key returns the same job.
    else if (stored) this.send(stored);
  }

  loadPreview(): void {
    const items = this.candidates();
    if (!items.length || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.http.post<DecisionBatchPreview>(PREVIEW_PATH, { items }).subscribe({
      next: preview => {
        this.busy.set(false);
        this.preview.set(preview);
        this.stale.set([]);
        const first = decisionBatchGroups(preview.members)[0];
        this.open(first ?? null);
      },
      error: error => {
        this.busy.set(false);
        this.error.set(decisionError(error, 'The group preview is unavailable.'));
      },
    });
  }

  open(group: DecisionBatchGroup | null): void {
    this.activeKey.set(group?.key ?? null);
    this.entries.set(group?.members.map(member => ({
      member, selected: group.authority === 'routine', reason: member.proposedReason,
    })) ?? []);
  }

  toggle(index: number, selected: boolean): void {
    this.entries.update(entries => entries.map((entry, at) => at === index ? { ...entry, selected } : entry));
  }

  editReason(index: number, reason: string): void {
    this.entries.update(entries => entries.map((entry, at) => at === index ? { ...entry, reason } : entry));
  }

  submit(): void {
    const group = this.active();
    if (!group || group.authority !== 'routine' || !this.selectedCount() || this.busy()) return;
    if (this.entries().some(entry => entry.selected && !entry.reason.trim())) {
      this.error.set('Every selected card needs a reason.');
      return;
    }
    const stored: StoredBatch = {
      idempotencyKey: newKey(),
      jobId: null,
      group: { key: group.key, project: group.project, decisionKind: group.decisionKind, headline: group.headline },
      entries: this.entries().map(entry => ({ ...entry, reason: entry.reason.trim() })),
    };
    this.remember(stored);
    this.send(stored);
  }

  /** Resubmits with the stored key: the server returns the job it queued, or queues it once. */
  retry(): void {
    const stored = this.stored();
    if (stored && !stored.jobId && !this.busy()) this.send(stored);
  }

  dismiss(): void {
    this.stopPolling();
    this.remember(null);
    this.job.set(null);
    this.preview.set(null);
    this.open(null);
  }

  private send(stored: StoredBatch, attempt = 0): void {
    this.busy.set(true);
    this.error.set(null);
    const items = stored.entries.filter(entry => entry.selected).map(entry => ({
      jobId: entry.member.jobId,
      watchPath: entry.member.watchPath,
      targetState: entry.member.targetState,
      reason: entry.reason,
      expectedRevision: entry.member.revision,
      correlation: entry.member.correlation ?? entry.member.jobId,
    }));
    this.http.post<DecisionBatchJob>(MOVE_PATH, { items, idempotencyKey: stored.idempotencyKey }).subscribe({
      next: job => {
        this.busy.set(false);
        this.remember({ ...stored, jobId: job.id });
        this.track(job);
      },
      error: (error: unknown) => {
        // A lost response is retried once with the same key; the server returns the job it queued.
        if (error instanceof HttpErrorResponse && (error.status === 0 || error.status >= 502) && attempt < 1) {
          this.send(stored, attempt + 1);
          return;
        }
        this.busy.set(false);
        if (error instanceof HttpErrorResponse && error.status === 409 && error.error?.error === 'batch-members-stale') {
          // Nothing was queued: drop the record and ask for a fresh preview.
          this.remember(null);
          this.stale.set((error.error.members ?? []).map((member: { jobId: string }) => member.jobId));
          this.error.set('Some cards changed since the preview. Nothing was applied. Preview the group again.');
          return;
        }
        if (error instanceof HttpErrorResponse && error.status >= 400 && error.status < 500) this.remember(null);
        this.error.set(decisionError(error, 'The batch could not be submitted.'));
      },
    });
  }

  private track(job: DecisionBatchJob): void {
    this.job.set(job);
    if (job.status === 'completed' || job.status === 'failed') {
      this.stopPolling();
      this.settled.emit();
      return;
    }
    this.stopPolling();
    this.timer = setTimeout(() => this.poll(job.id), POLL_MS);
  }

  private poll(id: string): void {
    this.http.get<DecisionBatchJob>(`${MOVE_PATH}/${encodeURIComponent(id)}`).subscribe({
      next: job => this.track(job),
      error: error => {
        if (error instanceof HttpErrorResponse && error.status === 404) {
          // The server restarted and dropped its job record: the outcome of each card is on its timeline.
          this.job.set({ id, status: 'failed', total: 0, succeeded: 0, failed: 0, results: [],
            message: 'The server no longer holds this batch. Check each card before submitting again.' });
          return;
        }
        this.error.set(decisionError(error, 'The batch status is unavailable.'));
        this.timer = setTimeout(() => this.poll(id), POLL_MS * 5);
      },
    });
  }

  private stopPolling(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  private remember(value: StoredBatch | null): void {
    this.stored.set(value);
    this.kept.emit(value !== null);
    try {
      if (value) localStorage.setItem(DECISION_BATCH_STORAGE_KEY, JSON.stringify(value));
      else localStorage.removeItem(DECISION_BATCH_STORAGE_KEY);
    } catch { /* storage unavailable: the job still runs, only reconnect is lost */ }
  }
}

function readStored(): StoredBatch | null {
  const value = readStoredDecisionBatch();
  return value as StoredBatch | null;
}

function memberRow({ member, reason, selected }: DecisionBatchEntry): DecisionMemberRow {
  return { id: member.jobId, key: member.key, title: member.title, reason, selected };
}

function newKey(): string {
  return globalThis.crypto?.randomUUID?.() ?? `desk-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}
