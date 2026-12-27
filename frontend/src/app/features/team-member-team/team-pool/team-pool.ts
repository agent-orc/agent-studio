import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import type { FirstLoadRead } from '../../../utils/first-load';

/** One token amount of the weekly pool. */
export interface PoolFigure {
  readonly label: string;
  readonly value: number;
  readonly testid?: string;
}

/** The weekly token pool; an amount is a fact only once the team was read (AGT-5403). */
@Component({
  selector: 'app-team-pool',
  imports: [DecimalPipe, FirstLoadComponent],
  templateUrl: './team-pool.html',
  styleUrl: './team-pool.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamPoolComponent {
  readonly read = input.required<FirstLoadRead>();
  readonly figures = input.required<readonly PoolFigure[]>();
}
