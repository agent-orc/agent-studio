import { ChangeDetectionStrategy, Component, input } from '@angular/core';

export interface LegendEntry {
  readonly mark: 'data' | 'quiet' | 'good' | 'watch' | 'bad' | 'marker' | 'line' | 'line-expected' | 'line-before';
  readonly text: string;
}

/** What the marks of a large chart stand for. */
@Component({
  selector: 'app-chart-legend',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './chart-legend.html',
  styleUrl: './chart-legend.scss',
})
export class ChartLegendComponent {
  readonly entries = input.required<readonly LegendEntry[]>();
}
