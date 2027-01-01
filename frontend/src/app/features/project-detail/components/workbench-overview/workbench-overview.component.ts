import { DocumentDecisionsComponent } from '../document-decisions/document-decisions.component';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import type { TaskReferenceStatus } from '../../../../components/task-reference-microcard/task-reference-microcard';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { documentColumn, dossierStatusLabel } from '../../../../models/dossier-presentation';
import { DossierCatalogueService } from '../../../../services/dossier-catalogue.service';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { TaskService } from '../../../../services/task.service';
import {
  DossierSectionStateService,
  type DossierSectionId,
} from '../../../../services/dossier-section-state.service';
import { WorkbenchOverviewCardComponent } from '../workbench-overview-card/workbench-overview-card.component';
import { WorkbenchOverviewControlsComponent } from '../workbench-overview-controls/workbench-overview-controls.component';
import { WorkbenchOverviewViewStateService } from './workbench-overview-view-state.service';
import { BoardFiltersService } from '../../../board/state/board-filters.service';
import { TagFiltersComponent } from '../../../../components/tag-filters/tag-filters.component';
import type { DocumentColumn, WorkbenchOverview, WorkbenchOverviewItem } from '../../../../models/project-docs.model';
import type { WorkbenchKindOption } from './workbench-overview-view-state.service';
import type { ProductStateValue } from '@studio/ui';
import { ProductStateService } from '../../../../services/product-state.service';
import { DocumentBoardComponent } from '../document-board/document-board.component';
import { DocumentsWikiComponent } from '../documents-wiki/documents-wiki.component';
import { DocumentBoardViewStateService, type DocumentOverviewView } from '../document-board/document-board-view-state.service';

const VIEW_OPTIONS: readonly SegmentedOption<DocumentOverviewView>[] = [
  { value: 'board', label: 'Board' },
  { value: 'list', label: 'List' },
  { value: 'wiki', label: 'Wiki' },
];

@Component({
  selector: 'app-workbench-overview',
  standalone: true,
  imports: [
    LoadingSurfaceComponent,
    CountBadgeComponent,
    DisclosureMarkerComponent,
    WorkbenchOverviewCardComponent,
    WorkbenchOverviewControlsComponent,
    TagFiltersComponent,
    DocumentDecisionsComponent,
    DocumentBoardComponent,
    DocumentsWikiComponent,
    SegmentedControlComponent,
  ],
  providers: [WorkbenchOverviewViewStateService, DocumentBoardViewStateService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workbench-overview.component.html',
  styleUrl: './workbench-overview.component.scss',
})
export class WorkbenchOverviewComponent {
  readonly projectName = input<string | null>(null);
  readonly projectId = input<string | null>(null);
  readonly projectNames = input<readonly string[]>([]);
  readonly openWorkbench = output<WorkbenchOverviewItem>();

  private readonly docs = inject(ProjectDocsService);
  private readonly catalogue = inject(DossierCatalogueService);
  private readonly tagFilters = inject(BoardFiltersService);
  private readonly hub = inject(JobsHubClient);
  private readonly tasks = inject(TaskService);
  private readonly sectionState = inject(DossierSectionStateService);
  private readonly productStates = inject(ProductStateService);
  private readonly destroyRef = inject(DestroyRef);
  readonly viewState = inject(WorkbenchOverviewViewStateService);
  readonly boardView = inject(DocumentBoardViewStateService);
  readonly viewOptions = VIEW_OPTIONS;
  private refreshHandle: ReturnType<typeof setTimeout> | null = null;
  private requestGeneration = 0;
  private metadataGeneration = 0;

  readonly listVisible = computed(() => this.boardView.activeView() === 'list');
  readonly catalogueProject = computed(() => this.listVisible() ? this.projectName() : null);
  readonly showWaiting = signal(false);
  readonly waitingVisible = computed(() => !this.projectName() && this.showWaiting());
  readonly assumedCount = computed(() => (this.overview()?.items ?? [])
    .reduce((count, item) => count + (item.workbench.assumedDecisionCount ?? 0), 0));

  refreshDecisions(): void {
    this.load(this.catalogueProject(), false, true);
  }

  private readonly projectOverview = signal<WorkbenchOverview | null>(null);
  readonly overview = computed(() => this.catalogueProject() ? this.projectOverview() : this.catalogue.overview());
  readonly loading = signal(false);
  readonly error = signal(false);
  readonly expandedExcerptKeys = signal<ReadonlySet<string>>(new Set());
  readonly referenceStatusesByItem = signal<ReadonlyMap<string, readonly TaskReferenceStatus[]>>(new Map());
  readonly referenceStatusesLoading = signal(false);
  /** Product state per document (AGT-4785), one batched read per project. */
  readonly productStatesByItem = signal<ReadonlyMap<string, ProductStateValue>>(new Map());

  readonly filteredItems = computed(() => this.viewState.filter(
    (this.overview()?.items ?? []).filter(item => [...this.tagFilters.activeTagFilter()]
      .every(id => item.workbench.tags?.includes(id))),
    item => this.statusLabel(item),
  ));
  readonly filteredCount = computed(() => this.filteredItems().length);
  readonly hasActiveFilters = computed(() => this.viewState.hasActiveState()
    || this.tagFilters.activeTagFilter().size > 0);
  /** The kinds present in the list, labelled by the server; `No kind` when some document has none. */
  readonly kindOptions = computed<WorkbenchKindOption[]>(() => {
    const labels = new Map<string, string>();
    for (const { workbench } of this.overview()?.items ?? []) {
      if (!workbench.valid) continue;
      labels.set(workbench.kind ?? 'none', workbench.kind ? workbench.kindLabel ?? workbench.kind : 'No kind');
    }
    return [...labels].map(([value, label]) => ({ value, label }))
      .sort((left, right) => left.value === 'none' ? 1 : right.value === 'none' ? -1
        : left.label.localeCompare(right.label));
  });
  // Sections follow the board columns of the document lifecycle map (AGT-4766).
  readonly decisionPending = computed(() => this.sortedItemsInColumn('proposed'));
  // Active work leads In delivery, then the decided documents (unchanged since AGT-2812).
  readonly current = computed(() => this.viewState.sort([
    ...this.itemsInColumn('in-delivery').filter(item => item.workbench.status === 'active'),
    ...this.itemsInColumn('in-delivery').filter(item => item.workbench.status !== 'active'),
  ], item => this.statusLabel(item)));
  readonly drafts = computed(() => this.sortedItemsInColumn('draft'));
  readonly invalid = computed(() => this.viewState.sort(
    this.filteredItems().filter(item => !documentColumn(item.workbench)),
    item => this.statusLabel(item),
  ));
  readonly discarded = computed(() => this.sortedItemsInColumn('archived'));
  readonly documented = computed(() => this.sortedItemsInColumn('current'));
  readonly currentCount = computed(() =>
    this.decisionPending().length + this.current().length + this.drafts().length);
  readonly historyCount = computed(() => this.discarded().length + this.documented().length);
  readonly sectionScope = computed(() => this.catalogueProject()
    ? this.projectId()?.trim() || this.catalogueProject()!
    : 'all-projects');

  constructor() {
    effect(() => {
      const projectName = this.projectName();
      untracked(() => {
        this.boardView.hydrate();
        this.viewState.setScope(projectName);
      });
    });

    effect(() => {
      const project = this.catalogueProject();
      untracked(() => {
        this.expandedExcerptKeys.set(new Set());
        this.load(project, true);
      });
    });

    effect(() => {
      const overview = this.overview();
      const error = this.error();
      untracked(() => {
        const generation = ++this.metadataGeneration;
        this.productStatesByItem.set(new Map());
        if (overview && !error) {
          this.hydrateReferenceStatuses(overview, generation);
          this.hydrateProductStates(overview, generation);
        } else {
          this.referenceStatusesByItem.set(new Map());
          this.referenceStatusesLoading.set(false);
        }
      });
    });

    effect(() => {
      const scope = this.sectionScope();
      const items = this.overview()?.items;
      if (!items) return;
      untracked(() => {
        this.sectionState.observeItems(scope, 'needs-decision', countColumn(items, 'proposed'));
        this.sectionState.observeItems(scope, 'current', countColumn(items, 'in-delivery'));
        this.sectionState.observeItems(scope, 'draft', countColumn(items, 'draft'));
        this.sectionState.observeItems(scope, 'needs-attention',
          items.filter(item => !documentColumn(item.workbench)).length);
        this.sectionState.observeItems(scope, 'history', countColumn(items, 'current', 'archived'));
        this.sectionState.observeItems(scope, 'documented', countColumn(items, 'current'));
        this.sectionState.observeItems(scope, 'discarded', countColumn(items, 'archived'));
      });
    });

    effect(() => {
      if (this.catalogue.overviewDropped() && !this.catalogueProject()) untracked(() => this.load(null, false));
    });

    effect(() => {
      const event = this.hub.workbenchEvent();
      if (!event) return;
      const scope = this.catalogueProject();
      if (event.projectName && scope && event.projectName !== scope) return;
      untracked(() => this.scheduleRefresh());
    });

    this.destroyRef.onDestroy(() => {
      if (this.refreshHandle) clearTimeout(this.refreshHandle);
      this.requestGeneration++;
      this.metadataGeneration++;
    });
  }

  open(item: WorkbenchOverviewItem): void {
    if (item.workbench.valid) this.openWorkbench.emit(item);
  }
  refresh(): void {
    this.load(this.catalogueProject(), false, true);
  }
  resetView(): void {
    this.viewState.reset();
    this.tagFilters.setTagSelection(new Set());
  }
  excerptExpanded(item: WorkbenchOverviewItem): boolean {
    return this.expandedExcerptKeys().has(this.itemKey(item));
  }
  excerptCanExpand(item: WorkbenchOverviewItem): boolean {
    const summary = item.workbench.error || item.workbench.summary;
    return summary.split(/\r?\n/).length > 6 || summary.length > 520;
  }
  toggleExcerpt(item: WorkbenchOverviewItem): void {
    const key = this.itemKey(item);
    this.expandedExcerptKeys.update(current => {
      const next = new Set(current);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  }
  sectionExpanded(section: DossierSectionId): boolean {
    return this.sectionState.expanded(this.sectionScope(), section);
  }
  toggleSection(section: DossierSectionId, header: HTMLElement, contentId: string): void {
    const expanded = this.sectionExpanded(section);
    const content = document.getElementById(contentId);
    if (expanded && content?.contains(document.activeElement)) header.focus();
    this.sectionState.setExpanded(this.sectionScope(), section, !expanded);
  }
  productState(item: WorkbenchOverviewItem): ProductStateValue | null {
    return this.productStatesByItem().get(this.itemKey(item)) ?? null;
  }
  referenceStatuses(item: WorkbenchOverviewItem): readonly TaskReferenceStatus[] {
    return this.referenceStatusesByItem().get(this.itemKey(item)) ?? [];
  }
  statusLabel(item: WorkbenchOverviewItem): string {
    return dossierStatusLabel(item.workbench);
  }
  private itemsInColumn(column: DocumentColumn): WorkbenchOverviewItem[] {
    return this.filteredItems().filter(item => documentColumn(item.workbench) === column);
  }
  private sortedItemsInColumn(column: DocumentColumn): WorkbenchOverviewItem[] {
    return this.viewState.sort(this.itemsInColumn(column), item => this.statusLabel(item));
  }
  private itemKey(item: WorkbenchOverviewItem): string {
    return `${item.projectName}:${item.workbench.id}`;
  }
  private scheduleRefresh(): void {
    if (this.refreshHandle) return;
    this.refreshHandle = setTimeout(() => {
      this.refreshHandle = null;
      this.load(this.catalogueProject(), false);
    }, 80);
  }
  private load(projectName: string | null, clear: boolean, refresh = false): void {
    const generation = ++this.requestGeneration;
    this.loading.set(true);
    this.error.set(false);
    if (clear) {
      this.projectOverview.set(null);
    }
    this.docs.getWorkbenchOverview(projectName, { refresh }).subscribe({
      next: overview => {
        if (generation !== this.requestGeneration) return;
        if (projectName) this.projectOverview.set(overview);
        this.loading.set(false);
      },
      error: () => {
        if (generation !== this.requestGeneration) return;
        this.error.set(true);
        this.loading.set(false);
      },
    });
  }

  /** One product-state read per project for all its valid documents; a failed read leaves its badges out. */
  private hydrateProductStates(overview: WorkbenchOverview, generation: number): void {
    const idsByProject = new Map<string, string[]>();
    for (const item of overview.items) {
      if (!item.workbench.valid) continue;
      const ids = idsByProject.get(item.projectName) ?? [];
      ids.push(item.workbench.id);
      idsByProject.set(item.projectName, ids);
    }
    for (const [project, ids] of idsByProject) {
      this.productStates.read(project, { documents: ids }).subscribe({
        next: response => {
          if (generation !== this.metadataGeneration) return;
          this.productStatesByItem.update(current => {
            const next = new Map(current);
            for (const entry of response.documents ?? []) {
              if (entry.state !== 'unknown') next.set(`${project}:${entry.subject}`, entry);
            }
            return next;
          });
        },
        error: () => undefined,
      });
    }
  }

  private hydrateReferenceStatuses(overview: WorkbenchOverview, generation: number): void {
    const keysByItem = new Map<string, string[]>();
    const allKeys: string[] = [];
    const seen = new Set<string>();
    for (const item of overview.items) {
      if (!['draft', 'proposed', 'in-delivery'].includes(documentColumn(item.workbench) ?? '')) continue;
      const keys = uniqueKeys(item.workbench.linkedTaskKeys ?? [
        ...(item.workbench.documentation?.references.map(reference => reference.key) ?? []),
        ...(item.workbench.relatedTaskKeys ?? []),
        ...item.workbench.sourceTaskKeys,
      ]);
      keysByItem.set(this.itemKey(item), keys);
      for (const key of keys) {
        const normalized = normalizeKey(key);
        if (seen.has(normalized)) continue;
        seen.add(normalized);
        allKeys.push(key);
      }
    }

    this.referenceStatusesByItem.set(statusesByItem(keysByItem, new Map(), overview.items));
    if (allKeys.length === 0) {
      this.referenceStatusesLoading.set(false);
      return;
    }

    this.referenceStatusesLoading.set(true);
    this.tasks.getReferenceStatuses(allKeys).subscribe({
      next: statuses => {
        if (generation !== this.metadataGeneration) return;
        const byKey = new Map(
          statuses.map(status => [normalizeKey(status.key), status] as const),
        );
        this.referenceStatusesByItem.set(statusesByItem(keysByItem, byKey, overview.items));
        this.referenceStatusesLoading.set(false);
      },
      error: () => {
        if (generation !== this.metadataGeneration) return;
        this.referenceStatusesLoading.set(false);
      },
    });
  }
}

function countColumn(items: readonly WorkbenchOverviewItem[], ...columns: readonly DocumentColumn[]): number {
  return items.filter(item => columns.some(column => column === documentColumn(item.workbench))).length;
}

function statusesByItem(
  keysByItem: ReadonlyMap<string, readonly string[]>,
  resolved: ReadonlyMap<string, TaskReferenceStatus>,
  items: readonly WorkbenchOverviewItem[],
): ReadonlyMap<string, readonly TaskReferenceStatus[]> {
  const projectByItem = new Map(items.map(item => [`${item.projectName}:${item.workbench.id}`, item.projectName]));
  return new Map([...keysByItem].map(([itemKey, keys]) => [
    itemKey,
    keys.map(key => resolved.get(normalizeKey(key)) ?? ghostStatus(key, projectByItem.get(itemKey) ?? '')),
  ]));
}

function uniqueKeys(keys: readonly string[]): string[] {
  const result: string[] = [];
  const seen = new Set<string>();
  for (const key of keys) {
    const normalized = normalizeKey(key);
    if (!normalized || seen.has(normalized)) continue;
    seen.add(normalized);
    result.push(key.trim());
  }
  return result;
}

function normalizeKey(value: string | null | undefined): string {
  return (value ?? '').trim().toUpperCase();
}

function ghostStatus(key: string, projectName: string): TaskReferenceStatus {
  return {
    key,
    exists: false,
    taskKey: null,
    title: null,
    lane: null,
    projectId: '',
    projectName,
    projectColor: null,
    merge: null,
    reviewGrade: null,
  };
}
