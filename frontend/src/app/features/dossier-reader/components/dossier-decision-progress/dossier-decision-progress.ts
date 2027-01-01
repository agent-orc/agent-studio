import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { taskPanePath } from '../../../../core/navigation/task-detail-pane';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { cardName } from '../../../../models/decision-card-starts.model';
import { DECISION_STEPS, decisionStepIndex } from '../../../../models/decision-progress.model';
import { laneName } from '../../../../models/lane-presentation';
import type { DecisionProgress, DecisionProgressCard } from '../../../../models/project-docs.model';
import { TaskState } from '../../../../models/task.model';

/**
 * What became of one confirmed answer (AGT-5557): the four steps up to live, the
 * card that waits for a person, and the cards of the answer to open below. The
 * server computes the step; an answer without cards says who plans them.
 */
@Component({
  selector: 'app-dossier-decision-progress',
  host: { '[attr.title]': 'null' },
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent, StatusIndicatorComponent],
  templateUrl: './dossier-decision-progress.html',
  styleUrl: './dossier-decision-progress.scss',
})
export class DossierDecisionProgressComponent {
  readonly progress = input.required<DecisionProgress>();
  /** The title of the question, for the names of the list and the control. */
  readonly title = input.required<string>();
  /** The responsible member of the goal, when the page knows it better than the document. */
  readonly planner = input<string | null>(null);

  protected readonly steps = DECISION_STEPS;
  protected readonly reached = computed(() => decisionStepIndex(this.progress().step));
  protected readonly plannedBy = computed(() => this.planner() ?? this.progress().plannedBy ?? null);
  protected readonly held = computed(() => {
    const held = this.progress().heldBy;
    return held && `Held by ${cardName(held)}: ${held.sentence}`;
  });
  protected readonly open = signal(false);
  protected readonly laneName = laneName;

  protected href(card: DecisionProgressCard): string {
    return withRouteSegment('', taskPanePath(card.key, null));
  }

  /** Whether production runs the card, once that is a question at all. */
  protected live(card: DecisionProgressCard): { tone: StatusTone; label: string } | null {
    if (card.live) return { tone: 'success', label: 'Live' };
    return card.live === false && card.lane === TaskState.Completed ? { tone: 'neutral', label: 'Not live yet' } : null;
  }
}
