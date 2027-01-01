import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { TeamMemberFigure } from '../team-member-team-view/team-member-team.model';

interface SeriesPoint { at: string; data: TeamMemberFigure }
interface SeriesPage { points: SeriesPoint[]; truncated: boolean }
interface PlottedPoint extends SeriesPoint { x: number; y: number }
interface FigurePlot {
  unit: string;
  top: number;
  bottom: number;
  line: string;
  points: PlottedPoint[];
}
interface FigureHistory { truncated: boolean; plots: FigurePlot[] }

const dayMs = 86_400_000;

function plotSeries(page: SeriesPage, from: number, to: number): FigureHistory {
  const groups = new Map<string, SeriesPoint[]>();
  for (const point of page.points) {
    const group = groups.get(point.data.unit) ?? [];
    group.push(point);
    groups.set(point.data.unit, group);
  }

  const plots = Array.from(groups, ([unit, samples]) => {
    const values = samples.map(point => point.data.value);
    const top = Math.max(...values);
    const bottom = Math.min(...values);
    // Scale before subtracting so the full range of finite figure values remains plottable.
    const scale = Math.max(Math.abs(top), Math.abs(bottom), 1);
    const spread = top / scale - bottom / scale;
    const points = samples.map(point => ({
      ...point,
      x: 2 + 96 * (Date.parse(point.at) - from) / (to - from),
      y: spread ? 6 + 88 * ((top / scale - point.data.value / scale) / spread) : 50,
    }));
    return { unit, top, bottom, points, line: points.map(point => `${point.x},${point.y}`).join(' ') };
  });
  return { truncated: page.truncated, plots };
}

@Component({
  selector: 'app-department-series',
  imports: [AppTooltipDirective, DatePipe, DecimalPipe, LoadingSurfaceComponent, SegmentedControlComponent],
  templateUrl: './department-series.html',
  styleUrl: './department-series.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DepartmentSeriesComponent {
  readonly workspaceId = input.required<string>();
  readonly instanceId = input.required<string>();
  readonly figures = input.required<TeamMemberFigure[]>();
  protected readonly options = [
    { value: 30, label: '30 days' }, { value: 90, label: '90 days' }, { value: 365, label: '365 days' },
  ] as const;
  protected readonly days = signal<30 | 90 | 365>(90);
  protected readonly range = signal({ from: 0, to: 0 });
  protected readonly histories = signal<Partial<Record<string, FigureHistory | 'error'>>>({});
  private readonly revision = signal(0);
  private readonly http = inject(HttpClient);

  constructor() {
    effect(onCleanup => {
      const root = `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/instances/${encodeURIComponent(this.instanceId())}`;
      this.revision();
      const to = Date.now();
      const from = to - this.days() * dayMs;
      this.range.set({ from, to });
      this.histories.set({});
      const requests = this.figures().map(figure => {
        const save = (history: FigureHistory | 'error') =>
          this.histories.update(current => ({ ...current, [figure.name]: history }));
        const params = { figure: figure.name, from: new Date(from).toISOString(), to: new Date(to).toISOString() };
        return this.http.get<SeriesPage>(`${root}/series`, { params }).subscribe({
          next: page => save(plotSeries(page, from, to)),
          error: () => save('error'),
        });
      });
      onCleanup(() => requests.forEach(request => request.unsubscribe()));
    });
  }

  protected retry(): void { this.revision.update(value => value + 1); }
}
