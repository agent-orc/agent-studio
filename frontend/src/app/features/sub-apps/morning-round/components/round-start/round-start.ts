import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { NowTickService } from '../../../../../services/now-tick.service';
import { GeminiKeyLinkComponent } from '../../../../secrets';
import type { RoundProject } from '../../models/round-project';
import type { RoundStop } from '../../models/round-seat';
import { dayText } from '../../models/round-text';
import { RoundBoardComponent } from '../round-board/round-board';

/** The first page: where the project stands, through the tiles of the six members. */
@Component({
  selector: 'app-round-start',
  imports: [GeminiKeyLinkComponent, RoundBoardComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-start.html',
  styleUrl: './round-start.scss',
})
export class RoundStartComponent {
  private readonly now = inject(NowTickService).now;

  readonly stops = input.required<readonly RoundStop[]>();
  readonly project = input.required<RoundProject>();

  protected readonly today = computed(() => dayText(new Date(this.now()), new Date(this.now())));
}
