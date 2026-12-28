import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../components/data-grid';
import { pageSpeedChange, pageSpeedValue, type PageSpeedMetricId, type PageSpeedResponse, type PageSpeedRow, type PageSpeedState } from '../../models/page-speed.model';
import { PageSpeedService } from '../../services/page-speed.service';

const STATES: Readonly<Record<PageSpeedState, { readonly tone: StatusTone; readonly label: string }>> = {
  within: { tone: 'success', label: 'Within limit' },
  over: { tone: 'danger', label: 'Over limit' },
  'not-measured': { tone: 'neutral', label: 'Not measured' },
};

const METRICS: readonly { readonly id: PageSpeedMetricId; readonly label: string; readonly width: string }[] = [
  { id: 'readable', label: 'Readable after', width: '20%' },
  { id: 'idle-main-thread', label: 'Busy in 10 idle seconds', width: '27%' },
  { id: 'data', label: 'Data', width: '17%' },
];

/** "Speed of the pages" in Operations > Insights: each main page after the last deploy, against its limits (AGT-5639). */
@Component({
  selector: 'app-page-speed-table',
  imports: [DataGridComponent, DatePipe, GridCellDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './page-speed-table.component.html',
  styleUrl: './page-speed-table.component.scss',
})
export class PageSpeedTableComponent {
  private readonly api = inject(PageSpeedService);
  private readonly destroyRef = inject(DestroyRef);

  readonly data = signal<PageSpeedResponse | null>(null);
  readonly loading = signal(false);
  readonly failed = signal(false);

  readonly states = STATES;
  readonly metrics = METRICS;
  /** The limits are the same for every page, so the heading names each one once. */
  readonly columns = computed<readonly GridColumn[]>(() => [
    { key: 'title', header: 'Page', role: 'identity', width: '24%' },
    { key: 'state', header: 'State', role: 'state', width: '12%' },
    ...METRICS.map(({ id, label, width }): GridColumn => {
      const metric = this.data()?.pages[0]?.metrics.find(item => item.id === id);
      return { key: id, header: metric ? `${label} (limit ${pageSpeedValue(metric.limit, metric.unit)})` : label, role: 'meta', width, numeric: true };
    }),
  ]);
  readonly rowId = (row: PageSpeedRow) => row.id;
  readonly rowTestId = () => 'page-speed-row';

  constructor() {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.failed.set(false);
    this.api.load().pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: data => { this.data.set(data); this.loading.set(false); },
      error: () => { this.failed.set(true); this.loading.set(false); },
    });
  }

  cell(row: PageSpeedRow, id: PageSpeedMetricId): { readonly value: string; readonly change: string; readonly over: boolean } | null {
    const metric = row.metrics.find(item => item.id === id);
    return !metric || metric.value === null ? null
      : { value: pageSpeedValue(metric.value, metric.unit), change: pageSpeedChange(metric), over: metric.over };
  }
}
