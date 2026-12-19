import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
  viewChildren,
} from '@angular/core';
import { TreeRowComponent } from '@studio/ui/components/tree-row/tree-row.component';
import type { StudioIconName } from '@studio/ui/components/studio-icon/studio-icon.component';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { ServerCheckoutStore } from '../../../server-checkout/server-checkout.store';
import { serverCheckoutMissing } from '../../../server-checkout/server-checkout.model';
import {
  DossierSectionStateService,
  type DossierSectionId,
} from '../../../../services/dossier-section-state.service';
import type { ArticlePattern, WorkbenchCatalogue, WorkbenchListItem } from '../../../../models/project-docs.model';
import { documentColumn, dossierStatusLabel } from '../../../../models/dossier-presentation';
import {
  ExplorerWorkbenchStateService,
  type ExplorerWorkbenchGroupId,
} from '../../services/explorer-workbench-state.service';
import { ExplorerWorkbenchHistoryComponent } from '../explorer-workbench-history/explorer-workbench-history.component';

const STYLE_GUIDE_PATH = 'docs/operations/admin-design-guideline/index.html';

interface WorkbenchNavigationGroup {
  id: Exclude<ExplorerWorkbenchGroupId, 'history'>;
  label: string;
  empty: string;
  items: WorkbenchListItem[];
}

@Component({
  selector: 'app-explorer-workbench-list',
  standalone: true,
  imports: [StatusIndicatorComponent, TreeRowComponent, ExplorerWorkbenchHistoryComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './explorer-workbench-list.component.html',
  styleUrl: './explorer-workbench-list.component.scss',
})
export class ExplorerWorkbenchListComponent {
  readonly projectName = input.required<string>();
  readonly projectId = input<string | null>(null);
  readonly activeWorkbenchId = input<string | null>(null);
  readonly overviewActive = input(false);
  readonly openWorkbench = output<WorkbenchListItem>();
  readonly openOverview = output<void>();
  readonly openWiki = output<void>();

  private readonly docs = inject(ProjectDocsService);
  private readonly serverCheckout = inject(ServerCheckoutStore);
  private readonly hub = inject(JobsHubClient);
  private readonly navigationState = inject(ExplorerWorkbenchStateService);
  private readonly sectionState = inject(DossierSectionStateService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly loading = signal(false);
  readonly catalogue = signal<WorkbenchCatalogue | null>(null);
  readonly checkoutMissing = computed(() => {
    const project = this.serverCheckout.projectFor({ name: this.projectName() });
    if (!project || !serverCheckoutMissing(project)) return false;
    const state = this.serverCheckout.statusFor(project.id)?.state;
    return state !== 'present' && state !== 'ready';
  });
  readonly expanded = computed(() =>
    this.navigationState.stateFor(this.projectName()).dossiersExpanded);
  readonly styleGuide = computed(() =>
    this.catalogue()?.items.find(item => normalizePath(item.entryPath) === STYLE_GUIDE_PATH) ?? null);
  readonly currentGroups = computed<WorkbenchNavigationGroup[]>(() => {
    const items = this.dossierItems();
    return [
      {
        id: 'needs-decision',
        label: 'Needs a decision',
        empty: 'No decisions waiting',
        items: items.filter(item => this.openCount(item) > 0 || item.status === 'invalid'),
      },
      {
        id: 'in-implementation',
        label: 'Draft and in delivery',
        empty: 'No documents in delivery',
        items: items.filter(item => isInWork(item) && this.openCount(item) === 0),
      },
    ];
  });
  readonly historyItems = computed(() =>
    this.dossierItems().filter(item => isSettled(item)));
  readonly pendingDecisionCount = computed(() =>
    (this.catalogue()?.items ?? [])
      .reduce((count, item) => count + this.openCount(item), 0));
  readonly dossierCount = computed(() => this.dossierItems().length);
  readonly sectionScope = computed(() => this.projectId()?.trim() || this.projectName());

  private readonly topics = viewChildren<ElementRef<HTMLElement>>('workbenchTopic');
  private readonly styleGuideRow = viewChild<ElementRef<HTMLElement>>('styleGuideRow');
  private lastProjectName: string | null = null;
  private lastRevealedWorkbench: string | null = null;

  constructor() {
    effect(() => {
      const projectName = this.projectName();
      const checkoutMissing = this.checkoutMissing();
      const activeWorkbenchId = this.activeWorkbenchId();
      const catalogue = this.catalogue();
      if (projectName !== this.lastProjectName) {
        this.lastProjectName = projectName;
        this.lastRevealedWorkbench = null;
        untracked(() => {
          this.catalogue.set(null);
          if (!checkoutMissing) this.loadCatalogue();
        });
        return;
      }
      if (!checkoutMissing && !catalogue) untracked(() => this.loadCatalogue());
      if (activeWorkbenchId && catalogue?.projectName === projectName) {
        untracked(() => this.revealActiveWorkbench(activeWorkbenchId));
      } else if (!activeWorkbenchId) {
        this.lastRevealedWorkbench = null;
      }
    });

    effect(() => {
      const scope = this.sectionScope();
      const catalogue = this.catalogue();
      if (!catalogue) return;
      const groups = this.currentGroups();
      untracked(() => {
        for (const group of groups) {
          this.sectionState.observeItems(scope, sectionId(group.id), group.items.length);
        }
        this.sectionState.observeItems(scope, 'history', this.historyItems().length);
      });
    });

    effect(() => {
      const event = this.hub.workbenchEvent();
      if (!event || event.projectName && event.projectName !== this.projectName()) return;
      untracked(() => this.refreshCatalogue());
    });

    effect(() => {
      const activeWorkbenchId = this.activeWorkbenchId();
      const activeTopic = this.topics()
        .map(topic => topic.nativeElement.querySelector<HTMLButtonElement>('[aria-current="page"]'))
        .find(topic => topic !== null);
      const activeStyleGuide = this.styleGuideRow()?.nativeElement
        .querySelector<HTMLButtonElement>('[aria-current="page"]');
      const activeRow = activeTopic ?? activeStyleGuide;
      if (!activeWorkbenchId || !activeRow || typeof activeRow.scrollIntoView !== 'function') return;
      queueMicrotask(() => activeRow.scrollIntoView({ block: 'nearest', inline: 'nearest' }));
    });
  }

  toggle(): void {
    this.setExpanded(!this.expanded());
  }

  openOverviewPage(): void {
    this.setExpanded(true);
    this.openOverview.emit();
  }

  groupExpanded(group: ExplorerWorkbenchGroupId): boolean {
    return this.sectionState.expanded(this.sectionScope(), sectionId(group));
  }

  toggleGroup(group: ExplorerWorkbenchGroupId): void {
    const expanded = this.groupExpanded(group);
    if (expanded) this.focusGroupHeaderWhenNeeded(group);
    this.sectionState.setExpanded(this.sectionScope(), sectionId(group), !expanded);
  }

  groupContentId(group: ExplorerWorkbenchGroupId): string {
    return `studio-explorer-dossier-${encodeURIComponent(this.projectName())}-${group}`;
  }

  isActive(item: WorkbenchListItem): boolean {
    return item.id === this.activeWorkbenchId();
  }

  documentPattern(item: WorkbenchListItem): ArticlePattern {
    return item.pattern === 'ui' ? 'ui' : 'concept';
  }

  patternIcon(item: WorkbenchListItem): StudioIconName {
    return this.documentPattern(item) === 'ui' ? 'grid' : 'book';
  }

  secondaryMeta(item: WorkbenchListItem): string {
    if (!item.valid) return item.error || 'Descriptor needs repair';
    if (item.documentation?.eligible) return 'Ready to document';
    return dossierStatusLabel(item);
  }

  openCount(item: WorkbenchListItem): number {
    if (item.status === 'decided' || item.status === 'documented' || item.status === 'archived')
      return 0;
    return item.openDecisionCount ?? (
      item.status === 'decision-pending' || item.phase === 'decision-ready'
        || item.lifecycleState === 'review-requested' ? 1 : 0);
  }

  accessibleMeta(item: WorkbenchListItem): string {
    const days = Math.max(0, Math.floor((Date.now() - new Date(item.updatedAtUtc).getTime()) / 86_400_000));
    const updated = days === 0 ? 'updated today' : `updated ${days} days ago`;
    return `${this.documentPattern(item)} pattern, ${this.secondaryMeta(item)}, ${updated}`;
  }

  navTooltip(item: WorkbenchListItem): string {
    const tags = item.tags?.length ? `Tags: ${item.tags.join(', ')}` : null;
    return [item.title, item.key, this.accessibleMeta(item), tags].filter(Boolean).join('\n');
  }

  dossierAriaLabel(): string {
    const count = this.dossierCount();
    return count > 0 ? `Documents, ${count} documents` : 'Documents';
  }

  private dossierItems(): WorkbenchListItem[] {
    const styleGuideId = this.styleGuide()?.id;
    return (this.catalogue()?.items ?? []).filter(item => item.id !== styleGuideId);
  }

  private setExpanded(expanded: boolean): void {
    this.navigationState.setDossiersExpanded(this.projectName(), expanded);
    if (expanded) this.loadCatalogue();
  }

  private loadCatalogue(): void {
    if (this.checkoutMissing() || this.catalogue() || this.loading()) return;
    this.loading.set(true);
    this.docs.getWorkbenches(this.projectName(), true).subscribe({
      next: value => {
        this.catalogue.set(value);
        this.loading.set(false);
      },
      error: () => this.loading.set(false),
    });
  }

  private refreshCatalogue(): void {
    if (this.checkoutMissing()) return;
    this.docs.getWorkbenches(this.projectName(), true).subscribe({
      next: value => this.catalogue.set(value),
      error: () => undefined,
    });
  }

  private revealActiveWorkbench(activeWorkbenchId: string): void {
    const item = this.catalogue()?.items.find(candidate => candidate.id === activeWorkbenchId);
    if (!item) return;
    const revealKey = `${this.projectName()}:${activeWorkbenchId}`;
    if (this.lastRevealedWorkbench === revealKey) return;
    this.lastRevealedWorkbench = revealKey;
    if (item.id === this.styleGuide()?.id) return;
    this.setExpanded(true);
    if (isSettled(item)) {
      this.sectionState.setExpanded(this.sectionScope(), 'history', true);
    } else {
      const group = this.openCount(item) > 0 || !item.valid
        ? 'needs-decision'
        : 'in-implementation';
      this.sectionState.setExpanded(this.sectionScope(), sectionId(group), true);
    }
  }

  private focusGroupHeaderWhenNeeded(group: ExplorerWorkbenchGroupId): void {
    const suffix = group === 'history' ? 'history-items' : `group-items-${group}`;
    const content = this.host.nativeElement.querySelector<HTMLElement>(
      `[data-dossier-section-content="${suffix}"]`,
    );
    if (!content?.contains(document.activeElement)) return;
    this.host.nativeElement.querySelector<HTMLButtonElement>(
      `[data-testid="${group === 'history'
        ? `studio-explorer-workbench-history-${this.projectName()}`
        : `studio-explorer-workbench-group-${this.projectName()}-${group}`}"]`,
    )?.focus();
  }
}

/** Draft, Proposed or In delivery: the columns of documents still in work. */
function isInWork(item: WorkbenchListItem): boolean {
  const column = documentColumn(item);
  return column === 'draft' || column === 'proposed' || column === 'in-delivery';
}

/** Current or Archived: the columns the rail lists under Current and archived. */
function isSettled(item: WorkbenchListItem): boolean {
  const column = documentColumn(item);
  return column === 'current' || column === 'archived';
}

function sectionId(group: ExplorerWorkbenchGroupId): DossierSectionId {
  return group === 'in-implementation' ? 'current' : group;
}

function normalizePath(value: string): string {
  return value.replace(/\\/g, '/').replace(/^\/+/, '');
}
