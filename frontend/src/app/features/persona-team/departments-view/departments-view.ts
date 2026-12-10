import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { PersonaReportContentComponent } from '../persona-report-content/persona-report-content';
import { personaWakeLabels, type DepartmentStatus, type PersonaReport, type PersonaWake } from '../persona-team-view/persona-team.model';
import { DepartmentSeriesComponent } from '../department-series/department-series';

export interface DepartmentRow {
  projectId: string;
  instanceId: string;
  name: string;
  report: PersonaReport | null;
  stubReason: string | null;
  lastRunAtUtc: string | null;
  nextWake: PersonaWake | null;
}

type WorkspaceRows = DepartmentRow[] | 'error';
const statusTones: Record<DepartmentStatus, StatusTone> = { good: 'success', watch: 'warning', bad: 'danger' };

@Component({
  selector: 'app-departments-view',
  imports: [DatePipe, DecimalPipe, DepartmentSeriesComponent, DisclosureMarkerComponent,
    LoadingSurfaceComponent, PersonaReportContentComponent, StatusIndicatorComponent],
  templateUrl: './departments-view.html',
  styleUrl: './departments-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DepartmentsViewComponent {
  readonly workspaces = input.required<readonly RegistryWorkspaceListItem[]>();
  protected readonly openRow = signal<string | null>(null);
  protected readonly wakeLabels = personaWakeLabels;
  protected readonly trendArrows = { up: '↑', flat: '→', down: '↓' } as const;
  protected readonly statusTones = statusTones;
  protected readonly stubLabel = (reason: string): string => reason === 'workspace-quota-warning'
    ? 'Workspace quota warning' : reason;
  protected readonly rows = signal<Partial<Record<string, WorkspaceRows>>>({});
  protected readonly projects = computed(() => this.workspaces().flatMap(workspace => {
    const rows = this.rows()[workspace.id];
    return workspace.projects.map(project => ({
      workspace, project,
      rows: Array.isArray(rows) ? rows.filter(row => row.projectId === project.id) : rows,
    }));
  }));
  protected readonly revision = signal(0);
  private readonly http = inject(HttpClient);

  constructor() {
    effect(onCleanup => {
      const workspaces = this.workspaces();
      this.revision();
      this.rows.set({});
      const requests = workspaces.map(workspace => {
        const save = (rows: WorkspaceRows) => this.rows.update(current => ({ ...current, [workspace.id]: rows }));
        return this.http.get<DepartmentRow[]>(`/api/workspaces/${encodeURIComponent(workspace.id)}/personas/departments`)
          .subscribe({ next: save, error: () => save('error') });
      });
      onCleanup(() => requests.forEach(request => request.unsubscribe()));
    });
  }

  protected retry(): void { this.revision.update(value => value + 1); }

  protected toggle(rowKey: string): void {
    this.openRow.update(open => open === rowKey ? null : rowKey);
  }
}
