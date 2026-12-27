import { HttpClient } from '@angular/common/http';
import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { EMPTY, map, switchMap } from 'rxjs';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { firstLoad } from '../../../utils/first-load';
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
  imports: [FirstLoadComponent, NgTemplateOutlet],
  templateUrl: './decision-activity.html',
  styleUrl: './decision-activity.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionActivityComponent {
  readonly allowed = input.required<boolean>();
  private readonly http = inject(HttpClient);
  protected readonly attention = inject(OperatorAttentionService);
  protected readonly days = ACTIVITY_DAYS;

  protected readonly changes = firstLoad(toObservable(this.allowed).pipe(
    switchMap(allowed => allowed
      ? this.http.get<ChangeRecordEntry[]>('/api/decision-records/changes', { params: { days: ACTIVITY_DAYS } }) : EMPTY),
    map(entries => Array.isArray(entries) ? entries : []),
  ));
  protected readonly byActor = computed<CountRow[]>(() => countBy(this.changes.value() ?? [], entry => slugLabel(entry.actorKind)));
  protected readonly byKind = computed<CountRow[]>(() => countBy(this.changes.value() ?? [], changeKindLabel));
  protected readonly byTeamMember = computed<CountRow[]>(() => countBy(
    (this.changes.value() ?? []).filter(entry => entry.actorKind === 'team-member'), changeActorText));
  protected readonly changeTotal = computed(() => sum(this.byKind().map(row => row.count)));
  protected readonly actorSum = computed(() => sumSentence(this.byActor().map(row => ({ label: row.label, value: row.count }))));
  protected readonly queue = computed(() => groupAttention(this.allowed() ? this.attention.decisions() : [])
    .map(group => ({ label: group.spec.label, value: group.items.length })));
  protected readonly queueTotal = computed(() => sum(this.queue().map(group => group.value)));
  protected readonly queueSum = computed(() => sumSentence(this.queue()));

  protected total(rows: readonly CountRow[]): number {
    return sum(rows.map(row => row.count));
  }
}
