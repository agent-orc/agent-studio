import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { catchError, forkJoin, map, of, switchMap, type Observable } from 'rxjs';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../components/data-grid';
import { FilterSelectComponent } from '../../../../components/filter-select/filter-select.component';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { editorMemberMessage } from '../../team-editor.model';
import {
  figureText, skillDeliveriesPath, skillOutcomesPath, totalOf, versionLabel,
  type SkillDeliveriesCount, type SkillOutcomeRow, type SkillOutcomesResponse,
} from './skill-outcomes.model';

interface OutcomeData {
  outcomes: SkillOutcomesResponse;
  /** Delivery count per `deliveryKey`; null when the count could not be read. */
  delivered: ReadonlyMap<string, number | null>;
}

interface OutcomeTable {
  key: string;
  label: string;
  rows: SkillOutcomeRow[];
}

const deliveryKey = (version: string | null, projectId: string) => `${version ?? ''}\u0000${projectId}`;

/**
 * AGT-5263: the outcome figures of one skill per recorded version and project, read from the
 * outcomes route (AGT-5261), with the delivery count of the deliveries route (AGT-5260) for
 * the same version, project and window. Totals are recomputed from the visible rows, so the
 * project filter narrows them too. The figures are observed co-occurrence, not an effect.
 */
@Component({
  selector: 'app-skill-outcomes',
  imports: [DataGridComponent, FilterSelectComponent, GridCellDirective, LoadingSurfaceComponent],
  templateUrl: './skill-outcomes.html',
  styleUrl: './skill-outcomes.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SkillOutcomesComponent {
  private readonly http = inject(HttpClient);
  private readonly lookup = inject(ProjectLookupService);
  readonly workspaceId = input.required<string>();
  readonly skillId = input.required<string>();

  protected readonly data = signal<OutcomeData | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal('');
  protected readonly project = signal('');
  private readonly reloads = signal(0);

  private readonly projectNames = computed(() => new Map(this.lookup.allProjects().map(project => [project.id, project.displayName])));
  protected readonly projectOptions = computed(() => {
    const ids = new Set((this.data()?.outcomes.versions ?? []).flatMap(version => version.projects.map(row => row.projectId)));
    const names = this.projectNames();
    return [...ids].map(id => ({ value: id, label: names.get(id) ?? id }))
      .sort((left, right) => left.label.localeCompare(right.label));
  });
  /** A chosen project the current skill was not delivered to falls back to all projects. */
  protected readonly activeProject = computed(() =>
    this.projectOptions().some(option => option.value === this.project()) ? this.project() : '');
  protected readonly tables = computed<OutcomeTable[]>(() => {
    const data = this.data();
    if (!data) return [];
    const project = this.activeProject();
    const names = this.projectNames();
    return data.outcomes.versions.flatMap(version => {
      const rows: SkillOutcomeRow[] = version.projects
        .filter(row => !project || row.projectId === project)
        .map(row => ({
          ...row.figures,
          delivered: data.delivered.get(deliveryKey(version.version, row.projectId)) ?? null,
          id: row.projectId,
          label: names.get(row.projectId) ?? row.projectId,
          total: false,
        }));
      if (!rows.length) return [];
      const label = versionLabel(version.version);
      return [{
        key: version.version ?? '\u0000unknown',
        label,
        rows: [...rows, { ...totalOf(rows), id: '\u0000total', label: rows.length === 1 ? 'Total' : `Total of ${rows.length} projects`, total: true }],
      }];
    });
  });
  /** The delivery window the route answered; the library asks for every recorded delivery. */
  protected readonly windowLabel = computed(() => {
    const { from = null, to = null } = this.data()?.outcomes ?? {};
    if (!from && !to) return 'All recorded deliveries';
    return ['Deliveries', from && 'from ' + from.slice(0, 10), to && 'to ' + to.slice(0, 10)].filter(Boolean).join(' ');
  });

  /** Widths keep the longer headers such as "Accepted of terminal" on one line beside their neighbours. */
  protected readonly columns: readonly GridColumn[] = [
    { key: 'label', header: 'Project', role: 'identity', width: '16%' },
    { key: 'delivered', header: 'Deliveries', role: 'meta', numeric: true, width: '10%' },
    { key: 'cardsReached', header: 'Cards reached', role: 'meta', numeric: true, width: '12%' },
    { key: 'cardsOpen', header: 'Open', role: 'meta', numeric: true, width: '8%' },
    { key: 'terminalCards', header: 'Terminal', role: 'meta', numeric: true, width: '10%' },
    { key: 'acceptedTerminalCards', header: 'Accepted of terminal', role: 'meta', numeric: true, width: '16%' },
    { key: 'meanFixRounds', header: 'Mean fix rounds', role: 'meta', numeric: true, width: '14%' },
    { key: 'cardsWithFindings', header: 'With findings', role: 'meta', numeric: true, width: '14%' },
  ];
  protected readonly rowId = (row: SkillOutcomeRow) => row.id;
  protected readonly rowTestId = (row: SkillOutcomeRow) => row.total ? 'skill-outcome-total' : 'skill-outcome-row-' + row.id;
  protected readonly figure = figureText;

  constructor() {
    effect(onCleanup => {
      const workspaceId = this.workspaceId();
      const skillId = this.skillId();
      this.reloads();
      this.data.set(null);
      this.error.set('');
      this.loading.set(true);
      const request = this.http.get<SkillOutcomesResponse>(skillOutcomesPath(workspaceId, skillId)).pipe(
        switchMap(outcomes => this.readDeliveries(workspaceId, skillId, outcomes).pipe(map(delivered => ({ outcomes, delivered })))),
      ).subscribe({
        next: data => {
          this.data.set(data);
          this.loading.set(false);
        },
        error: failure => {
          this.error.set(editorMemberMessage(failure, 'The outcome figures of this skill could not be loaded.'));
          this.loading.set(false);
        },
      });
      // A newer skill cancels this request; it must not leave the section loading.
      onCleanup(() => {
        request.unsubscribe();
        this.loading.set(false);
      });
    });
  }

  protected reload(): void {
    this.reloads.update(count => count + 1);
  }

  /**
   * One delivery count per known version and project in the outcomes window. A version the
   * delivery recorded none for cannot be asked for, and a failed count stays unknown.
   */
  private readDeliveries(workspaceId: string, skillId: string, outcomes: SkillOutcomesResponse): Observable<Map<string, number | null>> {
    const reads = outcomes.versions.flatMap(({ version, projects }) => version === null ? [] : projects.map(row => {
      const key = deliveryKey(version, row.projectId);
      return this.http.get<SkillDeliveriesCount>(skillDeliveriesPath(workspaceId, skillId, version, row.projectId, outcomes.from, outcomes.to)).pipe(
        map(page => [key, typeof page.delivered === 'number' ? page.delivered : null] as const),
        catchError(() => of([key, null] as const)),
      );
    }));
    return reads.length ? forkJoin(reads).pipe(map(entries => new Map(entries))) : of(new Map());
  }
}
