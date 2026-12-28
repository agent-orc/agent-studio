import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { chartValues, numberText, openCount } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';
import { ChartLegendComponent, type LegendEntry } from '../chart-legend/chart-legend';

const MOST_SQUARES = 500;

@Component({
  selector: 'app-grid-chart',
  imports: [ChartLegendComponent, ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './grid-chart.html',
  styleUrl: './grid-chart.scss',
})
export class GridChartComponent {
  readonly chart = input.required<ChartOf<'grid'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');

  /** Tests behind one square; more than one when there are too many to draw. */
  private readonly perSquare = computed(() => Math.max(1, Math.ceil(this.chart().all / MOST_SQUARES)));
  protected readonly squares = computed(() => {
    const open = Math.ceil(openCount(this.chart()) / this.perSquare());
    const all = Math.ceil(this.chart().all / this.perSquare());
    return Array.from({ length: all }, (_, index) => index >= all - open);
  });
  protected readonly scale = computed(() => this.perSquare() > 1 ? `One square stands for up to ${numberText(this.perSquare())}` : null);
  private readonly values = computed(() => chartValues(this.chart()));
  protected readonly tip = computed(() =>
    [...this.values().map(value => `${value.facts[0]} ${value.label.toLowerCase()}`), this.scale()].filter(Boolean).join('\n'));
  protected readonly legend = computed((): LegendEntry[] => {
    const [good, open] = this.values().map(value => `${value.label}, ${value.facts[0]}`);
    return [{ mark: 'data', text: good }, { mark: 'watch', text: open }];
  });
}
