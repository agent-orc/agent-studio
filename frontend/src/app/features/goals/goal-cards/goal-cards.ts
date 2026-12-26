import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { taskPanePath } from '../../../core/navigation/task-detail-pane';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';
import { laneName, laneTone } from '../../../models/lane-presentation';
import type { GoalMilestone } from '../../../models/project-goals.model';
import type { TaskInfo } from '../../../models/task.model';
import { NowTickService } from '../../../services/now-tick.service';
import { cardKey, cardsByMilestone, elapsedLabel } from '../goal-cards.model';
import { milestoneStatePresentation } from '../goal-page.model';

/**
 * U3 of the goal page (AGT-5289): the cards whose goal link names the goal,
 * grouped by their milestone in due order, then "No milestone". Each row shows
 * key, title, lane and time in lane and opens the card.
 */
@Component({
  selector: 'app-goal-cards',
  imports: [CountBadgeComponent, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './goal-cards.html',
  styleUrl: './goal-cards.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalCardsComponent {
  /** The goal's cards; null while they load. */
  readonly cards = input<readonly TaskInfo[] | null>(null);
  readonly failed = input(false);
  readonly milestones = input<readonly GoalMilestone[]>([]);
  readonly reload = output<void>();

  readonly now = inject(NowTickService).now;

  readonly groups = computed(() => cardsByMilestone(this.cards() ?? [], this.milestones()));
  readonly summary = computed(() => {
    const cards = this.cards() ?? [];
    const lanes = new Map<string, number>();
    for (const card of cards) lanes.set(laneName(card.state), (lanes.get(laneName(card.state)) ?? 0) + 1);
    const counts = [...lanes].map(([lane, count]) => `${count} ${lane.toLowerCase()}`).join(', ');
    return `${cards.length} ${cards.length === 1 ? 'card' : 'cards'}${counts ? ': ' + counts : ''}`;
  });
  readonly laneName = laneName;
  readonly laneTone = laneTone;
  readonly elapsedLabel = elapsedLabel;
  readonly cardKey = cardKey;
  readonly milestoneState = milestoneStatePresentation;

  /** The card's task route; the Studio router opens it, a modified click opens it in a new browser tab. */
  href(card: TaskInfo): string {
    return withRouteSegment('', taskPanePath(cardKey(card), null));
  }
}
