import { HttpClient } from '@angular/common/http';
import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { OperatorAttentionService } from '../services/operator-attention.service';
import { groupAttention } from '../models/operator-attention.model';
import { changeActorText, changeKindLabel, slugLabel, type ChangeRecordEntry } from '../../../models/change-record';
import { sum, sumSentence } from '../../../models/work-lanes';
import { countBy, type CountRow } from '../../../models/count-by';

/** Window the Activity tab reads change records for. */
const ACTIVITY_DAYS = 30;

/**
 * Decisions > Activity (AGT-5020): who decides and changes what, from the
 * change records of the last 30 days (`GET /api/decision-records/changes`)
 * and the open decision queue (`GET /api/operator/attention`). Every table
 * total is the sum of its rows (R3).
 */
@Component({
  selector: 'app-decision-activity',
  imports: [NgTemplateOutlet],
  templateUrl: './decision-activity.html',
  styleUrl: './decision-activity.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionActivityComponent {
  readonly allowed = input.required<boolean>();
  private readonly http = inject(HttpClient);
  private readonly attention = inject(OperatorAttentionService);
  protected readonly days = ACTIVITY_DAYS;

  protected readonly changes = signal<readonly ChangeRecordEntry[] | null>(null);
  protected readonly failed = signal(false);
  protected readonly byActor = computed<CountRow[]>(() => countBy(this.changes() ?? [], entry => slugLabel(entry.actorKind)));
  protected readonly byKind = computed<CountRow[]>(() => countBy(this.changes() ?? [], changeKindLabel));
  protected readonly byTeamMember = computed<CountRow[]>(() => countBy(
    (this.changes() ?? []).filter(entry => entry.actorKind === 'team-member'), changeActorText));
  protected readonly changeTotal = computed(() => sum(this.byKind().map(row => row.count)));
  protected readonly actorSum = computed(() => sumSentence(this.byActor().map(row => ({ label: row.label, value: row.count }))));
  protected readonly queue = computed(() => groupAttention(this.allowed() ? this.attention.decisions() : [])
    .map(group => ({ label: group.spec.label, value: group.items.length })));
  protected readonly queueTotal = computed(() => sum(this.queue().map(group => group.value)));
  protected readonly queueSum = computed(() => sumSentence(this.queue()));

  constructor() {
    effect(onCleanup => {
      if (!this.allowed()) return;
      const request = this.http.get<ChangeRecordEntry[]>('/api/decision-records/changes', { params: { days: ACTIVITY_DAYS } }).subscribe({
        next: entries => { this.changes.set(Array.isArray(entries) ? entries : []); this.failed.set(false); },
        error: () => this.failed.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected total(rows: readonly CountRow[]): number {
    return sum(rows.map(row => row.count));
  }
}
