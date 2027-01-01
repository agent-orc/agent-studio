import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, signal, viewChild,
} from '@angular/core';
import { DisclosureMarkerComponent, LoadingSurfaceComponent, RovingFocusDirective, SegmentedControlComponent } from '@studio/ui';
import { FilterSelectComponent } from '../../../../components/filter-select/filter-select.component';
import { containScrollKeys } from '../../../../utils/contain-scroll-keys';
import type { DailyHost, DailyPeriod, DailyValues, DailyUseResponse } from '../../models/daily-use.model';
import { ProjectCycleTimeService } from '../../services/project-cycle-time.service';
import { peakMemory } from '../cycle-time-run-time/run-time-format';

const dayMs = 86_400_000;
const dateLabel = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' });

function number(value: number | null): string {
  return value == null ? '–' : String(Number(value.toFixed(2)));
}

function percent(value: number | null): string {
  return value == null ? '–' : number(value) + '%';
}

function distribution(values: DailyValues | null, format: (value: number) => string): string {
  return values ? [values.median, values.p90, values.max].map(format).join(' / ') : '–';
}

@Component({
  selector: 'app-daily-use',
  standalone: true,
  imports: [DisclosureMarkerComponent, FilterSelectComponent, LoadingSurfaceComponent, RovingFocusDirective, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './daily-use.component.html',
  styleUrl: './daily-use.component.scss',
})
export class DailyUseComponent {
  private readonly injector = inject(Injector);
  private readonly readings = viewChild<ElementRef<HTMLElement>>('readings');
  private readonly api = inject(ProjectCycleTimeService);
  readonly containScrollKeys = containScrollKeys;
  private readonly retries = signal(0);
  readonly inspected = signal('');
  readonly report = signal<DailyUseResponse | null>(null);
  readonly period = signal<DailyPeriod>('30d');
  readonly failed = signal(false);
  readonly expanded = signal(false);
  readonly selected = signal('');
  readonly periods = [
    { value: '30d' as DailyPeriod, label: '30 days' },
    { value: '90d' as DailyPeriod, label: '90 days' },
    { value: '1y' as DailyPeriod, label: '1 year' },
    { value: 'all' as DailyPeriod, label: 'All' },
  ];
  readonly machineOptions = computed(() => (this.report()?.machines ?? []).map(item => ({
    value: item.id, label: item.name,
  })));
  readonly machine = computed(() => {
    const machines = this.report()?.machines ?? [];
    return machines.find(m => m.id === this.selected()) ?? machines[0];
  });
  readonly days = computed(() => {
    const report = this.report();
    const machine = this.machine();
    if (!report || !machine) return [];
    const rows = new Map(report.days.filter(row => row.machine.id === machine.id).map(row => [row.day, row]));
    const start = Date.parse(report.since);
    const count = (Date.parse(report.until) - start) / dayMs;
    return Array.from({ length: count }, (_, index) => {
      const date = new Date(start + index * dayMs);
      const day = date.toISOString().slice(0, 10);
      return { day, label: dateLabel.format(date), row: rows.get(day) };
    });
  });
  readonly hosts = computed(() => this.days().map(({ day, label, row }) => {
    const h = row?.host;
    return {
      day, label, h, hours: h ? number(h.hours) + ' h' : '–',
      meanCpu: percent(h?.cpuMean ?? null), meanMemory: peakMemory(h?.memoryMeanBytes ?? null),
      cpu: h ? [h.cpuMean, h.cpuP95, h.cpuMax].map(percent).join(' / ') : '–',
      memory: h ? [h.memoryMeanBytes, h.memoryMaxBytes].map(peakMemory).join(' / ') : '–',
      load: number(h?.load1 ?? null),
      slots: h ? number(h.slotsMean) + ' / ' + h.slotsMax : '–',
    };
  }));
  private readonly latestReading = computed(() => this.hosts().slice().reverse().find(point => point.h));
  readonly reading = computed(() => this.hosts().find(point => point.day === this.inspected())
    ?? this.latestReading() ?? this.hosts().at(-1));
  readonly charts = computed(() => [
    this.chart('CPU', 'cpuMean', 'cpuMax', percent, 100),
    this.chart('Used memory', 'memoryMeanBytes', 'memoryMaxBytes', peakMemory),
  ]);
  readonly tables = computed(() => ['coding', 'review'].map(kind => ({
    kind, label: kind === 'coding' ? 'Coding' : 'Review',
    rows: this.days().slice().reverse().flatMap(({ day, label, row }) => {
      const run = row?.runs.find(r => r.kind === kind);
      if (!run) return [];
      return [{
        day, label, run, cores: distribution(run.cores, number), memory: distribution(run.peakBytes, peakMemory),
      }];
    }),
  })));

  constructor() {
    effect(cleanup => {
      const period = this.period();
      this.retries();
      this.failed.set(false);
      this.report.set(null);
      const request = this.api.loadDailyUse(period).subscribe({
        next: result => this.report.set(result),
        error: () => this.failed.set(true),
      });
      cleanup(() => request.unsubscribe());
    });
  }

  toggleReadings(): void {
    this.expanded.update(open => !open);
    if (this.expanded()) {
      afterNextRender(() => {
        const panel = this.readings()?.nativeElement;
        panel?.focus({ preventScroll: true });
        panel?.querySelector('tr[aria-current="date"]')?.scrollIntoView?.({ block: 'center', behavior: 'instant' });
      }, { injector: this.injector });
    }
  }

  retry(): void {
    this.retries.update(n => n + 1);
  }

  private chart(title: string, mean: keyof DailyHost, peak: keyof DailyHost, format: (v: number | null) => string, limit?: number) {
    const hosts = this.hosts();
    const scale = limit ?? hosts.reduce((max, point) => Math.max(max, point.h?.[peak] ?? 0), 0);
    const bars = hosts.map(({ day, label, h, hours }) => {
      const average = h?.[mean] ?? null;
      const highest = h?.[peak] ?? null;
      return {
        day, label, mean: average === null ? null : scale ? average * 100 / scale : 0,
        peak: highest === null ? null : scale ? highest * 100 / scale : 0,
        title: average === null ? label + ': No readings' : `${label} · ${hours} · Mean ${format(average)} · High ${format(highest)}`,
      };
    });
    return { key: mean, title, bars, top: format(scale), available: bars.some(bar => bar.mean !== null) };
  }
}
