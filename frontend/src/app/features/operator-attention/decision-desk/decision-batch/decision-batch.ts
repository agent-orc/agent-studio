import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, output, signal } from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { firstValueFrom } from 'rxjs';
import { decisionError } from '../decision-action.service';
import { evidenceHref, type DecisionLink } from '../decision-detail';

const PATH = '/api/operator/attention/batches';
type MemberState = 'applied' | 'skipped' | 'deselected' | 'waiting';
type AuthorityPath = 'routine' | 'card-lease' | 'owner-approval' | 'individual';

interface BatchMember {
  occurrenceId: string;
  key: string;
  title: string;
  revision: string;
  cardRevision: string;
  reservation: string | null;
  proposedReason: string;
  evidence: DecisionLink[];
}

interface BatchPreview {
  id: string | null;
  group: { project: string; kind: string; action: string; refusalSubtype: string; authorityPath: AuthorityPath };
  members: BatchMember[];
}

interface BatchOutcome {
  occurrenceId: string;
  state: MemberState;
  reason: string | null;
  cause: string | null;
}

interface BatchResult {
  preview: BatchPreview;
  state: string;
  outcomes: BatchOutcome[];
  approvalLink: string | null;
  approvedBy: string | null;
}

const STATES: Record<MemberState, { label: string; tone: StatusTone }> = {
  applied: { label: 'Applied', tone: 'success' },
  skipped: { label: 'Skipped', tone: 'neutral' },
  deselected: { label: 'Deselected', tone: 'neutral' },
  waiting: { label: 'Waiting', tone: 'running' },
};

const REFUSALS: Readonly<Record<string, string>> = {
  'review-concerns': 'Review concerns',
  'integrated-unverified': 'Missing verification',
  'not-integrated': 'Delivery outside integration',
  'verdict-stale': 'Stale verdict',
  'no-content-verdict': 'Missing content verdict',
  'waiting-deploy': 'Waiting for deployment',
  'owner-decision': 'Owner decision',
  'batch-isolation': 'Batch isolation',
  'parked': 'Parked decision',
  'batch-gate': 'Missing batch proof',
  'missing-report': 'Missing required report',
  ready: 'Ready for individual review',
};

@Component({
  selector: 'app-decision-batch',
  imports: [DialogComponent, StatusIndicatorComponent],
  templateUrl: './decision-batch.html',
  styleUrl: './decision-batch.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionBatchComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly occurrences = input.required<readonly string[]>();
  readonly showPreview = input(true);
  readonly applied = output<readonly string[]>();

  readonly open = signal(false);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly previews = signal<BatchPreview[]>([]);
  readonly active = signal<BatchPreview | null>(null);
  readonly result = signal<BatchResult | null>(null);
  readonly lastBatch = signal<string | null>(null);
  readonly selected = signal<ReadonlySet<string>>(new Set());
  readonly reasons = signal<ReadonlyMap<string, string>>(new Map());
  readonly outcomes = computed(() => new Map(this.result()?.outcomes.map(outcome => [outcome.occurrenceId, outcome])));
  readonly totals = computed(() => {
    const totals = { applied: 0, skipped: 0, deselected: 0, waiting: 0 };
    for (const outcome of this.outcomes().values()) totals[outcome.state]++;
    return totals;
  });
  readonly settled = computed(() => Boolean(this.result() && this.result()?.state !== 'preview'));
  readonly summary = computed(() => {
    if (!this.settled()) return null;
    const { applied, skipped, deselected, waiting } = this.totals();
    return `${applied} applied · ${skipped} skipped · ${deselected} deselected · ${waiting} waiting`;
  });
  readonly limit = computed(() => this.active()?.group.authorityPath === 'owner-approval' ? 25 : this.active()?.members.length ?? 0);
  readonly canSubmit = computed(() => {
    const chosen = this.selected();
    const reasons = [...chosen].map(id => this.reasons().get(id)?.trim() ?? '');
    const elevated = this.active()?.group.authorityPath === 'owner-approval';
    return chosen.size > 0 && chosen.size <= this.limit()
      && reasons.every(reason => reason.length >= (elevated ? 8 : 1))
      && (!elevated || new Set(reasons).size === 1);
  });

  readonly href = evidenceHref;
  readonly states = STATES;

  constructor() {
    const id = new URLSearchParams(location.search).get('decisionBatch');
    if (id) void this.reopen(id);
    effect(onCleanup => {
      const current = this.result();
      if (!current?.preview.id || !this.open()
        || !['queued', 'running', 'pending', 'executing'].includes(current.state)) return;
      const timer = setTimeout(() => void this.refresh(), current.approvalLink ? 5000 : 800);
      onCleanup(() => clearTimeout(timer));
    });
  }

  label(preview: BatchPreview): string {
    if (preview.group.authorityPath !== 'individual') {
      return preview.group.action === 'accept' ? 'Ready to accept' : 'Accept with an exception';
    }
    return REFUSALS[preview.group.refusalSubtype] ?? 'Completion refused';
  }

  authority(preview: BatchPreview): string {
    switch (preview.group.authorityPath) {
      case 'routine': return 'Routine acceptance';
      case 'card-lease': return 'Per-card attention leases';
      case 'owner-approval': return 'Owner approval';
      case 'individual': return 'Individual decision';
    }
  }

  url(id: string): string {
    return '?decisionBatch=' + encodeURIComponent(id) + '#/decision-desk';
  }

  async preview(): Promise<void> {
    this.open.set(true);
    this.previews.set([]);
    this.active.set(null);
    this.result.set(null);
    this.error.set(null);
    this.busy.set(true);
    try {
      const groups = await firstValueFrom(this.http.post<BatchPreview[]>(PATH + '/preview', {
        occurrenceIds: this.occurrences().slice(0, 500),
      }));
      if (this.destroy.destroyed) return;
      this.previews.set(groups);
      const group = groups.find(candidate => candidate.id) ?? groups[0];
      if (group) this.choose(group);
    } catch (error) {
      this.error.set(decisionError(error, 'Could not load acceptance groups.'));
    } finally { this.busy.set(false); }
  }

  choose(preview: BatchPreview): void {
    this.active.set(preview);
    this.result.set(null);
    this.error.set(null);
    const members = preview.group.authorityPath === 'owner-approval' ? preview.members.slice(0, 25) : preview.members;
    this.selected.set(new Set(preview.id ? members.map(member => member.occurrenceId) : []));
    this.reasons.set(new Map(preview.members.map(member => [member.occurrenceId, member.proposedReason])));
    this.remember(preview.id);
  }

  select(id: string, checked: boolean): void {
    const selected = new Set(this.selected());
    if (checked) selected.add(id); else selected.delete(id);
    this.selected.set(selected);
  }

  edit(id: string, reason: string): void {
    this.reasons.update(reasons => new Map(reasons).set(id, reason));
  }

  async submit(resume = false): Promise<void> {
    const preview = this.active();
    if (!preview?.id || this.busy() || (!resume && (!this.canSubmit() || this.settled()))) return;
    this.error.set(null);
    this.busy.set(true);
    const members = preview.members.filter(member => this.selected().has(member.occurrenceId))
      .map(({ occurrenceId, key, revision, cardRevision }) => ({
        occurrenceId, key, revision, cardRevision, reason: this.reasons().get(occurrenceId),
      }));
    try {
      this.acceptResult(await firstValueFrom(this.http.post<BatchResult>(PATH + '/' + preview.id, resume ? {} : { members })));
    } catch (error) {
      this.error.set(decisionError(error, 'The batch response was lost. Check the saved result before retrying.'));
      await this.refresh(true);
    } finally { this.busy.set(false); }
  }

  async reopen(id: string): Promise<void> {
    this.open.set(true);
    this.active.set(null);
    this.previews.set([]);
    this.result.set(null);
    this.error.set(null);
    this.busy.set(true);
    try {
      const result = await firstValueFrom(this.http.get<BatchResult>(PATH + '/' + encodeURIComponent(id)));
      if (this.destroy.destroyed) return;
      this.choose(result.preview);
      this.acceptResult(result);
    } catch (error) {
      this.error.set(decisionError(error, 'The saved batch is unavailable or you do not have access.'));
    } finally { this.busy.set(false); }
  }

  async refresh(recovering = false): Promise<void> {
    const id = this.active()?.id;
    if (!id) return;
    try {
      const result = await firstValueFrom(this.http.get<BatchResult>(PATH + '/' + id));
      if (this.active()?.id !== id || !this.open()) return;
      if (!recovering || (result.state !== 'preview' && result.state !== 'submitting')) {
        this.error.set(null);
        this.acceptResult(result);
      }
    } catch (error) {
      if (!recovering && this.active()?.id === id)
        this.error.set(decisionError(error, 'Could not refresh the saved batch.'));
    }
  }

  close(): void {
    if (this.busy()) return;
    this.open.set(false);
    this.remember(null);
  }

  private acceptResult(result: BatchResult): void {
    if (this.destroy.destroyed) return;
    this.result.set(result);
    if (result.state !== 'preview') this.lastBatch.set(result.preview.id);
    this.applied.emit(result.outcomes.filter(outcome => outcome.state === 'applied').map(outcome => outcome.occurrenceId));
  }

  private remember(id: string | null): void {
    const url = new URL(location.href);
    if (id) url.searchParams.set('decisionBatch', id); else url.searchParams.delete('decisionBatch');
    history.replaceState(history.state, '', url);
  }
}
