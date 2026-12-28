import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { ReportWidgetTileComponent } from '../../../../report-widgets';
import { MemberPlayerComponent } from '../../../../round-player';
import type { RoundTile } from '../../models/round-tile';

/** One member of the round: a sentence, a number, a small chart and the button to listen. */
@Component({
  selector: 'app-round-tile',
  imports: [MemberPlayerComponent, ReportWidgetTileComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-tile.html',
  styleUrl: './round-tile.scss',
})
export class RoundTileComponent {
  readonly tile = input.required<RoundTile>();
  /** Address of the page of the member. */
  readonly href = input.required<string>();
  readonly loading = input(false);
  /** The project as its API routes name it; null while nothing may be played. */
  readonly project = input<string | null>(null);
  /** How much the member has spoken, from 0 to 1; null while the member does not speak. */
  readonly spoken = input<number | null>(null);
  readonly heard = input(false);

  protected readonly portrait = computed(() => portraitOf(this.tile().role));
}
