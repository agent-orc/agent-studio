import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DecisionFocusDirective } from '../../../../components/decision-focus/decision-focus.directive';
import type { TaskInfo } from '../../../../models/task.model';
import { formatDayTime } from '../../../../services/format.util';
import { NowTickService } from '../../../../services/now-tick.service';
import type { StudioTabTriage } from '../../state/task-toolbar.model';
import { spanText } from '../card-insights/card-time.util';
import type { CardNow } from './card-now.model';
import { CardReviewActionsComponent } from './card-review-actions/card-review-actions';
import { CardWayComponent } from './card-way/card-way';
import type { CardWayStep } from './card-way/card-way.model';

/**
 * What happens with the card now, who has to act, and the way until it is live (AGT-5867). What stops the
 * card stands between the text and the way, so nobody has to look for it in a second place.
 */
@Component({
  selector: 'app-card-now',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CardReviewActionsComponent, CardWayComponent, DecisionFocusDirective, PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './card-now.html',
  styleUrl: './card-now.scss',
})
export class CardNowComponent {
  private readonly clock = inject(NowTickService).now;
  readonly info = input.required<TaskInfo>();
  readonly now = input.required<CardNow>();
  readonly way = input.required<readonly CardWayStep[]>();
  readonly triage = input<StudioTabTriage | null>(null);
  /** Why Run is held, or null. */
  readonly runHeld = input<string | null>(null);
  readonly starting = input(false);
  readonly disabled = input(false);

  readonly accept = output<void>();
  readonly decided = output<void>();
  readonly run = output<void>();
  readonly stop = output<void>();
  readonly openBrief = output<void>();

  protected readonly since = computed(() => {
    const at = this.now().since;
    const start = Date.parse(at ?? '');
    if (Number.isNaN(start)) return null;
    const minutes = Math.floor((this.clock() - start) / 60_000);
    return `Since ${formatDayTime(at)}${minutes > 0 ? `, ${spanText(minutes * 60)}` : ''}`;
  });
  /** Why Accept or Run is held, said once and in words. */
  protected readonly held = computed(() => {
    const { action } = this.now();
    const triage = this.triage();
    if (action === 'run') return this.runHeld();
    if (action !== 'decide' || !triage) return null;
    return triage.refusal?.reason ?? (triage.blockedByDecision || triage.blockedByIntegration ? triage.primaryTooltip : null);
  });
}
