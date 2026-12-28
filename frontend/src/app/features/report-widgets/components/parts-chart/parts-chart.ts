import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { ChartPointDirective, ChartPointsDirective } from '../../directives/chart-points';
import { chartValues, numberText, tooltipText } from '../../models/chart-values';
import type { ChartOf, ChartSize } from '../../models/round-widget';

@Component({
  selector: 'app-parts-chart',
  imports: [ChartPointDirective, ChartPointsDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './parts-chart.html',
  styleUrl: './parts-chart.scss',
})
export class PartsChartComponent {
  readonly chart = input.required<ChartOf<'parts'>>();
  readonly size = input.required<ChartSize>();

  protected readonly large = computed(() => this.size() === 'large');
  protected readonly tips = computed(() => chartValues(this.chart()).map(tooltipText));
  protected readonly parts = computed(() => this.chart().parts.map(part => ({ ...part, amount: numberText(part.value) })));
  protected readonly words = computed(() => this.parts().map(part => `${part.amount} ${part.label.toLowerCase()}`).join(' · '));
}
