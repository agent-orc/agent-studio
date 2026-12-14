import { ChangeDetectionStrategy, Component, computed, inject, output, signal } from '@angular/core';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { RECENT_COMPLETED_DAYS, projectWorkTable, type ProjectWorkTable } from '../../../models/work-lanes';
import { WorkProjectTableComponent } from '../work-project-table/work-project-table';

/**
 * Increment 3 Projects list (AGT-5020): every registry project with its open
 * cards by lane and a total row. The filter narrows the rows; the total row
 * then sums the rows shown (R3). A row opens the project hub.
 */
@Component({
  selector: 'app-work-projects',
  imports: [WorkProjectTableComponent],
  templateUrl: './work-projects.html',
  styleUrl: './work-projects.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkProjectsComponent {
  readonly openProject = output<string>();
  readonly openBoard = output<void>();
  private readonly tasks = inject(TaskService);
  private readonly lookup = inject(ProjectLookupService);
  protected readonly query = signal('');
  protected readonly recentDays = RECENT_COMPLETED_DAYS;

  private readonly all = computed(() => projectWorkTable(
    this.tasks.grouped(),
    this.lookup.allProjects().filter(project => !project.archived).map(project => project.displayName),
    Date.now(),
  ));
  protected readonly table = computed<ProjectWorkTable>(() => {
    const needle = this.query().trim().toLowerCase();
    const all = this.all();
    if (!needle) return all;
    const shortCodes = new Map(this.lookup.allProjects().map(project => [project.displayName, project.shortCode ?? '']));
    return filterProjectTable(all, row => `${row.project} ${shortCodes.get(row.project) ?? ''}`.toLowerCase().includes(needle));
  });
  protected readonly projectCount = computed(() => this.all().rows.length);
}

/** Keeps the rows `keep` accepts and recomputes the total row from them (R3). */
export function filterProjectTable(table: ProjectWorkTable, keep: (row: ProjectWorkTable['rows'][number]) => boolean): ProjectWorkTable {
  const rows = table.rows.filter(keep);
  const lanes = table.totals.lanes.map(lane => ({
    ...lane, count: rows.reduce((total, row) => total + (row.summary.lanes.find(entry => entry.state === lane.state)?.count ?? 0), 0),
  }));
  const groups = table.totals.groups.map(group => ({
    ...group, lanes: lanes.filter(lane => lane.group === group.id),
    total: rows.reduce((total, row) => total + (row.summary.groups.find(entry => entry.id === group.id)?.total ?? 0), 0),
  }));
  return {
    rows,
    totals: {
      lanes, groups,
      open: rows.reduce((total, row) => total + row.summary.total, 0),
      completedRecent: rows.reduce((total, row) => total + row.completedRecent, 0),
    },
  };
}
