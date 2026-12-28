import { ChangeDetectionStrategy, Component, effect, inject, input, untracked } from '@angular/core';
import { DecideListService } from '../../../../decide';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundBoardComponent } from '../round-board/round-board';

/** The round at the top of a project's overview; the overview loads it through the port `ROUND_OVERVIEW`. */
@Component({
  selector: 'app-round-overview',
  imports: [RoundBoardComponent],
  providers: [DecideListService, MorningRoundService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-overview.html',
  styleUrl: './round-overview.scss',
})
export class RoundOverviewComponent {
  protected readonly round = inject(MorningRoundService);

  readonly projectName = input.required<string>();
  /** Goes up when the person refreshes the overview. */
  readonly refreshGeneration = input(0);

  constructor() {
    // The overview shows this part only to the Owner.
    this.round.open.set(true);
    this.round.details.set(false);
    effect(() => {
      const projects = this.round.projects.hasValue() ? this.round.projects.value() : [];
      const project = projects.find(row => row.name === this.projectName()) ?? null;
      if (project?.id !== untracked(this.round.project)?.id) this.round.project.set(project);
    });
    let shown = untracked(this.refreshGeneration);
    effect(() => {
      const generation = this.refreshGeneration();
      if (generation === shown) return;
      shown = generation;
      untracked(() => this.round.refresh());
    });
  }
}
