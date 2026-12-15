import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../components/data-grid';
import { FilterSelectComponent } from '../../../../components/filter-select/filter-select.component';
import { WorkspaceViewComponent } from '../../../../components/workspace-view/workspace-view.component';
import type { WikiRecentEdit, WikiRecentEdits } from '../../../../models/project-docs.model';
import { readEachProject, sameProjects, type ProjectRead } from '../../../../core/workspace/per-project-reads';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';

/** Recent edits read per project; the wiki landing reads the same endpoint. */
const EDITS_PER_PROJECT = 20;

/** One changed page of the workspace table. */
interface WorkspaceWikiEdit extends WikiRecentEdit {
  readonly id: string;
  readonly project: string;
}

/** One project's wiki under the page table. */
interface ProjectWikiRow {
  readonly project: string;
  readonly pages: string;
  readonly lastChange: string | null;
  readonly state: 'ready' | 'missing' | 'failed';
}

/**
 * Wiki with All projects chosen (AGT-5116): the recently changed wiki pages of
 * every project in the header workspace, newest first, narrowed by the Project
 * filter. A page opens in its project's reading view; a project's wiki opens
 * from the table below.
 */
@Component({
  selector: 'app-workspace-wiki',
  imports: [DataGridComponent, DatePipe, FilterSelectComponent, GridCellDirective, LoadingSurfaceComponent, WorkspaceViewComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-wiki.component.html',
  styleUrl: './workspace-wiki.component.scss',
})
export class WorkspaceWikiComponent {
  private readonly docs = inject(ProjectDocsService);
  private readonly tabs = inject(StudioTabStateService);
  protected readonly scope = inject(WorkspaceScopeService);

  readonly reads = signal<readonly ProjectRead<WikiRecentEdits>[] | null>(null);
  readonly project = signal('');
  private readonly revision = signal(0);

  readonly projectNames = computed(() => this.scope.projects().map(project => project.displayName), { equal: sameProjects });
  readonly projectOptions = computed(() => this.projectNames().map(name => ({ value: name, label: name })));
  readonly activeProject = computed(() => this.projectNames().includes(this.project()) ? this.project() : '');
  readonly scopeLabel = computed(() => this.scope.workspace()?.displayName ?? 'all workspaces');
  readonly edits = computed<WorkspaceWikiEdit[]>(() => (this.reads() ?? [])
    .flatMap(read => (read.value?.edits ?? []).map(edit => ({ ...edit, id: `${read.project}:${edit.relPath}:${edit.sha}`, project: read.project })))
    .sort((a, b) => b.authorDateUtc.localeCompare(a.authorDateUtc)));
  readonly rows = computed(() => {
    const project = this.activeProject();
    return project ? this.edits().filter(edit => edit.project === project) : this.edits();
  });
  readonly projectRows = computed<ProjectWikiRow[]>(() => (this.reads() ?? [])
    .filter(read => !this.activeProject() || read.project === this.activeProject())
    .map(read => ({
      project: read.project,
      pages: read.value?.exists ? String(read.value.edits.length) : '–',
      lastChange: read.value?.edits[0]?.authorDateUtc ?? null,
      state: !read.value ? 'failed' : read.value.exists ? 'ready' : 'missing',
    })));
  readonly failed = computed(() => (this.reads() ?? []).filter(read => !read.value).map(read => read.project));

  readonly columns: readonly GridColumn[] = [
    { key: 'page', header: 'Page', role: 'identity', width: '38%' },
    { key: 'project', header: 'Project', role: 'summary', width: '18%' },
    { key: 'subject', header: 'Change', role: 'meta' },
    { key: 'changed', header: 'Changed', role: 'meta', width: '11rem' },
  ];
  readonly projectColumns: readonly GridColumn[] = [
    { key: 'project', header: 'Project', role: 'identity', width: '40%' },
    { key: 'pages', header: 'Pages changed recently', role: 'meta', numeric: true },
    { key: 'lastChange', header: 'Last change', role: 'meta' },
    { key: 'open', header: 'Open wiki', role: 'actions' },
  ];
  readonly rowId = (row: WorkspaceWikiEdit) => row.id;
  readonly rowLabel = (row: WorkspaceWikiEdit) => `${row.title} in ${row.project}`;
  readonly rowTestId = () => 'workspace-wiki-page';
  readonly projectRowId = (row: ProjectWikiRow) => row.project;
  readonly projectRowTestId = () => 'workspace-wiki-project';

  constructor() {
    effect(onCleanup => {
      const projects = this.projectNames();
      this.revision();
      untracked(() => {
        this.reads.set(null);
        const subscription = readEachProject(projects, project => this.docs.getWikiRecentEdits(project, EDITS_PER_PROJECT))
          .subscribe(reads => this.reads.set(reads));
        onCleanup(() => subscription.unsubscribe());
      });
    });
  }

  reload(): void {
    this.revision.update(value => value + 1);
  }

  /** The page in its project's wiki reading view. */
  open(edit: WorkspaceWikiEdit): void {
    this.tabs.open({ kind: 'hub', projectName: edit.project, section: 'wiki',
      wikiTarget: { kind: 'page', relPath: edit.relPath, title: edit.title } });
  }

  openProject(project: string): void {
    this.tabs.open({ kind: 'hub', projectName: project, section: 'wiki' });
  }
}
