import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { TeamMemberReportContentComponent } from '../team-member-report-content/team-member-report-content';
import { teamMemberWakeLabels, type DepartmentStatus, type TeamMemberReport, type TeamMemberWake } from '../team-member-team-view/team-member-team.model';
import { DepartmentSeriesComponent } from '../department-series/department-series';
import { teamMemberReasonLabel } from '../team-member-reasons';

export interface DepartmentRow {
  projectId: string;
  instanceId: string;
  name: string;
  report: TeamMemberReport | null;
  stubReason: string | null;
  lastRunAtUtc: string | null;
  nextWake: TeamMemberWake | null;
}

export type WorkspaceRows = DepartmentRow[] | 'error';
const statusTones: Record<DepartmentStatus, StatusTone> = { good: 'success', watch: 'warning', bad: 'danger' };

@Component({
  selector: 'app-departments-view',
  imports: [AppTooltipDirective, DatePipe, DecimalPipe, DepartmentSeriesComponent, DisclosureMarkerComponent, FirstLoadComponent,
    LoadingSurfaceComponent, TeamMemberReportContentComponent, StatusIndicatorComponent],
  templateUrl: './departments-view.html',
  styleUrl: './departments-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DepartmentsViewComponent {
  readonly workspaces = input.required<readonly RegistryWorkspaceListItem[]>();
  readonly workspaceRows = input<Partial<Record<string, WorkspaceRows>> | null>(null);
  readonly reloadRequested = output<void>();
  protected readonly openRow = signal<string | null>(null);
  protected readonly wakeLabels = teamMemberWakeLabels;
  protected readonly trendArrows = { up: '↑', flat: '→', down: '↓' } as const;
  protected readonly statusTones = statusTones;

  comparisonHint(report: TeamMemberReport | null): string {
    return report?.figures?.map(figure => {
      const value = figure.trend?.previousValue;
      const comparison = value == null ? 'No weekly comparison'
        : 'Previous week: ' + value.toLocaleString('en-US', { maximumFractionDigits: 6 }) + ' ' + figure.unit;
      return figure.name + ': ' + comparison;
    }).join('\n') ?? '';
  }
  protected readonly stubLabel = teamMemberReasonLabel;
  protected readonly rows = signal<Partial<Record<string, WorkspaceRows>>>({});
  protected readonly displayRows = computed(() => this.workspaceRows() ?? this.rows());
  protected readonly projects = computed(() => this.workspaces().flatMap(workspace => {
    const rows = this.displayRows()[workspace.id];
    return workspace.projects.map(project => ({
      workspace, project,
      rows: Array.isArray(rows) ? rows.filter(row => row.projectId === project.id) : rows,
    }));
  }));
  protected readonly revision = signal(0);
  private readonly http = inject(HttpClient);
  /** AGT-5403: no project is only a fact once the registry answered. */
  protected readonly registry = inject(ProjectLookupService).registryRead;

  constructor() {
    effect(onCleanup => {
      const workspaces = this.workspaces();
      this.revision();
      this.rows.set({});
      if (this.workspaceRows()) return;
      const requests = workspaces.map(workspace => {
        const save = (rows: WorkspaceRows) => this.rows.update(current => ({ ...current, [workspace.id]: rows }));
        return this.http.get<DepartmentRow[]>(`/api/workspaces/${encodeURIComponent(workspace.id)}/team-members/departments`)
          .subscribe({ next: save, error: () => save('error') });
      });
      onCleanup(() => requests.forEach(request => request.unsubscribe()));
    });
  }

  protected retry(): void {
    if (this.workspaceRows()) this.reloadRequested.emit();
    else this.revision.update(value => value + 1);
  }

  protected toggle(rowKey: string): void {
    this.openRow.update(open => open === rowKey ? null : rowKey);
  }
}
