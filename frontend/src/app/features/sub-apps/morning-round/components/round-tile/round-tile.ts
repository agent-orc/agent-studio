import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { ReportWidgetTileComponent } from '../../../../report-widgets';
import type { RoundTile } from '../../models/round-tile';

/** One member of the round: a sentence, a number and a small chart. */
@Component({
  selector: 'app-round-tile',
  imports: [ReportWidgetTileComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-tile.html',
  styleUrl: './round-tile.scss',
})
export class RoundTileComponent {
  readonly tile = input.required<RoundTile>();
  /** Address of the page of the member. */
  readonly href = input.required<string>();
  readonly loading = input(false);

  protected readonly portrait = computed(() => portraitOf(this.tile().role));
}
