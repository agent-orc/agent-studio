import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui';
import { CallTotals, CallWindow } from '../model-call-explorer.models';

@Component({
  selector: 'app-model-call-overview',
  imports: [DatePipe, DecimalPipe, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './model-call-overview.component.html',
  styleUrls: ['../model-call-explorer.component.scss', './model-call-overview.component.scss'],
})
export class ModelCallOverviewComponent {
  readonly baseline = input.required<CallWindow>();
  readonly comparison = input<CallWindow | null>(null);
  readonly side = input<'A' | 'B'>('A');
  readonly from = input.required<number>();
  readonly until = input.required<number>();
  readonly comparisonFrom = input<number>();
  readonly bucket = input<number | null>(null);
  readonly selectBucket = output<number>();
  readonly selectSide = output<'A' | 'B'>();
  readonly compareOptions = [{ value: 'A', label: 'Explore A' }, { value: 'B', label: 'Explore B' }] as const;
  readonly modelA = input<string>();
  readonly modelB = input<string>();
  readonly measure = signal<'calls' | 'listUsd'>('listUsd');
  readonly actualMeasure = computed(() => this.baseline().totals.pricedCalls + (this.comparison()?.totals.pricedCalls ?? 0) > 0
    ? this.measure() : 'calls');
  readonly active = computed(() => this.side() === 'B' ? this.comparison() ?? this.baseline() : this.baseline());
  readonly chart = computed(() => {
    const baseline = this.baseline().explorer;
    if (!baseline || (!this.baseline().totals.calls && !this.comparison()?.totals.calls)) return [];
    const a = new Map(baseline.series.map(point => [point.offsetMs, point.totals]));
    const b = new Map(this.comparison()?.explorer?.series.map(point => [point.offsetMs, point.totals]));
    return Array.from({ length: Math.ceil((this.until() - this.from()) / baseline.atomMs) }, (_, index) => {
      const offset = index * baseline.atomMs;
      return { offset, a: a.get(offset), b: b.get(offset) };
    });
  });
  readonly max = computed(() => Math.max(0, ...this.chart().flatMap(point => [this.value(point.a) ?? 0, this.value(point.b) ?? 0])));
  readonly activeFrom = computed(() => this.side() === 'B' ? this.comparisonFrom() ?? this.from() : this.from());
  readonly activeUntil = computed(() => this.activeFrom() + this.until() - this.from());
  readonly waitingInsight = computed(() => {
    const { waits, statusChecks, calls } = this.active().totals;
    return calls >= 20 && (waits + statusChecks) / calls >= 0.1;
  });
  readonly measures = [
    { label: 'Responses', key: 'calls' }, { label: 'Known tokens', key: 'tokens' },
    { label: 'Priced subtotal (USD)', key: 'listUsd' },
  ] as const;

  value(row?: CallTotals): number | null {
    if (!row) return null;
    return row[this.actualMeasure()];
  }

  waiting(row?: CallTotals): number {
    return row ? row.waits + row.statusChecks : 0;
  }
}
