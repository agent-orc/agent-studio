import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { laneName, laneTone } from '../../../models/lane-presentation';
import {
  changeLabel, countsByKind, proposalState, walkState, walkTitle, type DesignWalk,
} from '../models/design-walk';

/**
 * One weekly Design walk in Progress & Story (AGT-5057): the week, finding
 * counts by rule kind and rule, one before-and-after pair per finding (last
 * walk's capture and this walk's capture of the same view and theme) and the
 * cards the walk proposed with their current state.
 */
@Component({
  selector: 'app-design-walk-entry',
  imports: [AppTooltipDirective, StatusIndicatorComponent],
  templateUrl: './design-walk-entry.html',
  styleUrl: './design-walk-entry.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DesignWalkEntryComponent {
  readonly walk = input.required<DesignWalk>();

  protected readonly title = computed(() => walkTitle(this.walk()));
  protected readonly state = computed(() => walkState(this.walk()));
  protected readonly kinds = computed(() => countsByKind(this.walk()));
  protected readonly previousWeek = computed(() => {
    const previous = this.walk().previousWalkId;
    return previous ? walkTitle({ week: '', date: previous.replace('design-walk-', '') }) : null;
  });
  protected readonly change = changeLabel;
  protected readonly proposalState = proposalState;
  protected readonly laneName = laneName;
  protected readonly laneTone = laneTone;
}
