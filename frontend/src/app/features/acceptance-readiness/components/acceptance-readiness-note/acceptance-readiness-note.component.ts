import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { TechnicalDetailsComponent } from '../../../../components/technical-details/technical-details';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { taskPanePath, type TaskDetailPane } from '../../../../core/navigation/task-detail-pane';
import { AcceptanceReadinessStore } from '../../state/acceptance-readiness.store';
import { readinessPresentation } from '../../models/acceptance-readiness.model';
import { acceptancePrimaryReason } from '../../models/acceptance-primary-reason';

/**
 * AGT-3564 - a Human Review card's acceptance readiness in plain words: the
 * class, the reason with the concern the review raised, a link to the review
 * report, and for a refused card the offer of a round that closes the gap.
 */
@Component({
  selector: 'app-acceptance-readiness-note',
  standalone: true,
  imports: [StatusIndicatorComponent, TechnicalDetailsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './acceptance-readiness-note.html',
  styleUrl: './acceptance-readiness-note.scss',
})
export class AcceptanceReadinessNoteComponent {
  private readonly store = inject(AcceptanceReadinessStore);
  readonly job = input.required<TaskInfo>();

  readonly item = computed(() => this.job().state === TaskState.HumanReview ? this.store.itemFor(this.job()) : null);
  readonly conflict = computed(() => this.job().orchestratorVerdict === 'accept'
    && ['concerns', 'block'].includes(this.item()?.contentStatus?.toLowerCase() ?? ''));
  readonly tone = computed(() => readinessPresentation(this.item()?.readiness ?? 'blocked').tone);
  /** F12: the same next step the toolbar and the acceptance grounds name. */
  readonly nextStep = computed(() => acceptancePrimaryReason(this.item())?.nextStep ?? null);

  /** The card's Review pane, where the review report renders (AGT-5021). */
  readonly reportHref = computed(() => this.taskHref('review'));

  readonly acceptanceHref = computed(() => this.taskHref(null));

  private taskHref(pane: TaskDetailPane | null): string {
    const reference = this.job().displayKey || this.job().key || this.job().id;
    const hash = typeof window === 'undefined' ? '' : window.location.hash;
    return withRouteSegment(hash, taskPanePath(reference, pane));
  }

  stop(event: Event): void {
    event.stopPropagation();
  }

  openRound(event: Event): void {
    event.stopPropagation();
    this.store.openRound(this.job());
  }
}
