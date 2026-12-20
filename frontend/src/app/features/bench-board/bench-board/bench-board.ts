import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { BenchRunsStore } from '../state/bench-runs.store';
import { BenchRunTileComponent } from '../bench-run-tile/bench-run-tile';
import { BenchScatterComponent } from '../bench-scatter/bench-scatter';
import { BenchCompareComponent } from '../bench-compare/bench-compare';

/**
 * Benchmark board (AGT-5182), a page of the Work group: every benchmark run
 * as a tile, a scatter of tokens against passed checks, and two picked runs
 * side by side. All numbers come from run.json through `GET /api/bench/runs`.
 */
@Component({
  selector: 'app-bench-board',
  imports: [BenchCompareComponent, BenchRunTileComponent, BenchScatterComponent],
  templateUrl: './bench-board.html',
  styleUrl: './bench-board.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BenchBoardComponent {
  /** Owner and operator sessions; the routes refuse other sessions. */
  readonly allowed = input(true);
  protected readonly store = inject(BenchRunsStore);

  constructor() {
    // Opening the view reads the runs again, so a phase that moved on shows.
    this.store.reload();
  }
}
