import { ChangeDetectionStrategy, Component, computed, input, linkedSignal } from '@angular/core';
import { valueText } from '../../models/project-brief';
import { lineShape } from './line-geometry';

/**
 * One number over the weeks (AGT-5590) or days (AGT-5591): its value, a line with
 * the target as a dashed line, and the value of every point on a tap. Fewer than two values show
 * the number without a line.
 */
@Component({
  selector: 'app-mobile-line-chart',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-line-chart.html',
})
export class MobileLineChartComponent {
  /** Oldest first; null is a week or day without a value. */
  readonly series = input.required<readonly (number | null)[]>();
  /** The day, or the last day of each week, for example "27 Dec". */
  readonly labels = input.required<readonly string[]>();
  readonly unit = input.required<string>();
  readonly target = input<number | null>(null);
  /** What one value stands for. */
  readonly step = input<'week' | 'day'>('week');
  /** The value should stay under the target. */
  readonly limit = input(false);

  /** The shown point; a new series shows its newest one. */
  protected readonly chosen = linkedSignal(() => this.series().length - 1);
  protected readonly shape = computed(() => lineShape(this.series(), this.target()));
  protected readonly points = computed(() => this.series().map((value, index) => ({
    index, value: valueText(value, this.unit()), label: this.labels()[index] ?? '',
  })));
  protected readonly shown = computed(() => this.points()[this.chosen()] ?? { index: -1, value: valueText(null, this.unit()), label: '' });
  protected readonly dot = computed(() => this.shape()?.points.find(point => point.index === this.chosen()) ?? null);
  protected readonly targetValue = computed(() => {
    const target = this.target();
    return target === null ? null : valueText(target, this.unit());
  });
}
