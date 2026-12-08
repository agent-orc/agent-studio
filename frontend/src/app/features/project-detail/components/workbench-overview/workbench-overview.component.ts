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
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import type { TaskReferenceStatus } from '../../../../components/task-reference-microcard/task-reference-microcard';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { dossierStatusLabel } from '../../../../models/dossier-presentation';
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
import type { WorkbenchOverview, WorkbenchOverviewItem } from '../../../../models/project-docs.model';
import type { ProductStateValue } from '@studio/ui';
import { ProductStateService } from '../../../../services/product-state.service';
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
  ],
  providers: [WorkbenchOverviewViewStateService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workbench-overview.component.html',
  styleUrl: './workbench-overview.component.scss',
})
export class WorkbenchOverviewComponent {
  readonly projectName = input<string | null>(null);
  readonly projectId = input<string | null>(null);
  readonly openWorkbench = output<WorkbenchOverviewItem>();

  private readonly docs = inject(ProjectDocsService);
  private readonly tagFilters = inject(BoardFiltersService);
  private readonly hub = inject(JobsHubClient);
  private readonly tasks = inject(TaskService);
  private readonly sectionState = inject(DossierSectionStateService);
  private readonly productStates = inject(ProductStateService);
  private readonly destroyRef = inject(DestroyRef);
  readonly viewState = inject(WorkbenchOverviewViewStateService);
  private refreshHandle: ReturnType<typeof setTimeout> | null = null;
  private requestGeneration = 0;

  readonly overview = signal<WorkbenchOverview | null>(null);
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
  readonly decisionPending = computed(() => this.sortedItemsWithStatus('decision-pending'));
  // AGT-4761: drafts stand with the current Dossiers, marked by their Draft status.
  readonly current = computed(() => this.viewState.sort([
    ...this.filteredItemsWithStatus('draft'),
    ...this.filteredItemsWithStatus('active'),
    ...this.filteredItemsWithStatus('decided'),
  ], item => this.statusLabel(item)));
  readonly invalid = computed(() => this.sortedItemsWithStatus('invalid'));
  readonly discarded = computed(() => this.sortedItemsWithStatus('archived'));
  readonly documented = computed(() => this.sortedItemsWithStatus('documented'));
  readonly currentCount = computed(() => this.decisionPending().length + this.current().length);
  readonly historyCount = computed(() => this.discarded().length + this.documented().length);
  readonly sectionScope = computed(() => this.projectId()?.trim() || this.projectName()?.trim() || 'all-projects');

  constructor() {
    effect(() => {
      const projectName = this.projectName();
      untracked(() => {
        this.viewState.setScope(projectName);
        this.expandedExcerptKeys.set(new Set());
        this.load(projectName, true);
      });
    });

    effect(() => {
      const scope = this.sectionScope();
      const items = this.overview()?.items;
      if (!items) return;
      untracked(() => {
        this.sectionState.observeItems(scope, 'needs-decision', countStatus(items, 'decision-pending'));
        this.sectionState.observeItems(scope, 'current', countStatus(items, 'draft', 'active', 'decided'));
        this.sectionState.observeItems(scope, 'needs-attention', countStatus(items, 'invalid'));
        this.sectionState.observeItems(scope, 'history', countStatus(items, 'documented', 'archived'));
        this.sectionState.observeItems(scope, 'documented', countStatus(items, 'documented'));
        this.sectionState.observeItems(scope, 'discarded', countStatus(items, 'archived'));
      });
    });

    effect(() => {
      const event = this.hub.workbenchEvent();
      if (!event) return;
      const scope = this.projectName();
      if (event.projectName && scope && event.projectName !== scope) return;
      untracked(() => this.scheduleRefresh());
    });

    this.destroyRef.onDestroy(() => {
      if (this.refreshHandle) clearTimeout(this.refreshHandle);
    });
  }

  open(item: WorkbenchOverviewItem): void {
    if (item.workbench.valid) this.openWorkbench.emit(item);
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
  private filteredItemsWithStatus(status: string): WorkbenchOverviewItem[] {
    return this.filteredItems().filter(item => item.workbench.status === status);
  }
  private sortedItemsWithStatus(status: string): WorkbenchOverviewItem[] {
    return this.viewState.sort(
      this.filteredItemsWithStatus(status),
      item => this.statusLabel(item),
    );
  }
  private itemKey(item: WorkbenchOverviewItem): string {
    return `${item.projectName}:${item.workbench.id}`;
  }
  private scheduleRefresh(): void {
    if (this.refreshHandle) return;
    this.refreshHandle = setTimeout(() => {
      this.refreshHandle = null;
      this.load(this.projectName(), false);
    }, 80);
  }
  private load(projectName: string | null, clear: boolean): void {
    const generation = ++this.requestGeneration;
    this.loading.set(true);
    this.error.set(false);
    if (clear) {
      this.overview.set(null);
      this.referenceStatusesByItem.set(new Map());
      this.referenceStatusesLoading.set(false);
      this.productStatesByItem.set(new Map());
    }
    this.docs.getWorkbenchOverview(projectName).subscribe({
      next: overview => {
        if (generation !== this.requestGeneration) return;
        this.overview.set(overview);
        this.loading.set(false);
        this.hydrateReferenceStatuses(overview, generation);
        this.hydrateProductStates(overview, generation);
      },
      error: () => {
        if (generation !== this.requestGeneration) return;
        this.error.set(true);
        this.loading.set(false);
        this.referenceStatusesByItem.set(new Map());
        this.referenceStatusesLoading.set(false);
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
          if (generation !== this.requestGeneration) return;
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
      if (!['decision-pending', 'draft', 'active', 'decided'].includes(item.workbench.status)) continue;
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
        if (generation !== this.requestGeneration) return;
        const byKey = new Map(
          statuses.map(status => [normalizeKey(status.key), status] as const),
        );
        this.referenceStatusesByItem.set(statusesByItem(keysByItem, byKey, overview.items));
        this.referenceStatusesLoading.set(false);
      },
      error: () => {
        if (generation !== this.requestGeneration) return;
        this.referenceStatusesLoading.set(false);
      },
    });
  }
}

function countStatus(items: readonly WorkbenchOverviewItem[], ...statuses: readonly string[]): number {
  return items.filter(item => statuses.includes(item.workbench.status)).length;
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
