import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe, DecimalPipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  OnInit,
  computed,
  inject,
  input,
  output,
  signal,
} from '@angular/core';
import {
  SegmentedControlComponent,
  type SegmentedOption,
} from '@studio/ui/components/segmented-control/segmented-control.component';
import { PaneTabsComponent, ProductStateBadgeComponent, type PaneTabDef } from '@studio/ui';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { PromptCatalogItem } from '../../../../services/prompt-admin.service';
import { promptReviewStatus } from '../prompt-review-section/prompt-review-status';
import {
  INSTRUCTION_TYPE_LABELS,
  InstructionCatalogResponse,
  InstructionCatalogService,
  instructionsInProject,
  InstructionItem,
  InstructionType,
  InstructionVersionSource,
} from '../../../../services/instruction-catalog.service';
import {
  INSTRUCTION_STATE_FILTERS,
  instructionStateFilter,
  type InstructionStateFilter,
} from './instruction-product-state';

type TypeFilter = 'all' | InstructionType;

/** Unowned instructions get their own owner filter value. */
export const UNOWNED = '__unowned__';

const TYPE_ORDER: readonly InstructionType[] = ['prompt', 'skill', 'agent-doc', 'charter'];
const KIND_TABS: readonly { id: TypeFilter; label: string }[] = [
  { id: 'all', label: 'All' },
  { id: 'prompt', label: 'Prompts' },
  { id: 'charter', label: 'Role charters' },
  { id: 'skill', label: 'Skills' },
  { id: 'agent-doc', label: 'Agent docs' },
];
const VERSION_SOURCE_LABELS: Readonly<Record<InstructionVersionSource, string>> = {
  kept: 'Kept prompt version',
  git: 'Commit',
  revision: 'Charter revision',
  digest: 'Content digest',
  package: 'Package version',
};
const PENDING_RETRY_MS = 3_000;
const PENDING_RETRIES = 5;

/**
 * The Instructions catalogue (AGT-4787): every prompt, override, skill, agent
 * doc and team member charter with its owner team member, last change and release.
 * Filters by type, owner and product state; the product state of each
 * repository file is the AGT-4785 badge (AGT-4817).
 */
@Component({
  selector: 'app-instruction-catalogue',
  standalone: true,
  imports: [AppTooltipDirective, DatePipe, DecimalPipe, PaneTabsComponent, ProductStateBadgeComponent, SegmentedControlComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './instruction-catalogue.component.html',
  styleUrl: './instruction-catalogue.component.scss',
})
export class InstructionCatalogueComponent implements OnInit {
  private readonly api = inject(InstructionCatalogService);
  private readonly destroyRef = inject(DestroyRef);

  /** Project scope: limits project overrides to this project; null shows every project. */
  readonly projectName = input<string | null>(null);
  readonly workspaceInstructions = input(false);
  readonly promptItems = input<readonly PromptCatalogItem[]>([]);
  readonly openInstruction = output<InstructionItem>();

  readonly catalog = signal<InstructionCatalogResponse | null>(null);
  readonly error = signal<string | null>(null);
  readonly typeFilter = signal<TypeFilter>('all');
  readonly query = signal('');
  readonly ownerFilter = signal<string>('all');
  readonly productStateFilter = signal<'all' | InstructionStateFilter>('all');

  readonly typeLabels = INSTRUCTION_TYPE_LABELS;
  readonly unowned = UNOWNED;

  readonly scopedItems = computed(() => instructionsInProject(this.catalog()?.items ?? [], this.projectName()));

  readonly typeOptions = computed<readonly SegmentedOption<TypeFilter>[]>(() => {
    const items = this.scopedItems();
    return [
      { value: 'all', label: `All ${items.length}`, testid: 'instruction-filter-type-all' },
      ...TYPE_ORDER.map(type => ({
        value: type as TypeFilter,
        label: `${INSTRUCTION_TYPE_LABELS[type]}s ${items.filter(item => item.type === type).length}`,
        testid: `instruction-filter-type-${type}`,
      })),
    ];
  });

  readonly kindTabs = computed<readonly PaneTabDef[]>(() => {
    const items = this.scopedItems();
    return KIND_TABS.map(tab => ({
      ...tab,
      badge: String(tab.id === 'all' ? items.length : items.filter(item => item.type === tab.id).length),
      testid: `instruction-filter-type-${tab.id}`,
    }));
  });

  readonly promptByName = computed(() => new Map(this.promptItems().map(item => [item.name, item])));

  readonly owners = computed(() => this.catalog()?.owners ?? []);

  /** Product states are shown when the installation has a Studio source project to read them from. */
  readonly showsProductState = computed(() => !!this.catalog()?.productStates);

  /** The states present in scope, in delivery order, with their counts. */
  readonly productStateOptions = computed(() => {
    const counts = new Map<InstructionStateFilter, number>();
    for (const item of this.scopedItems()) {
      const key = instructionStateFilter(item.productState);
      counts.set(key, (counts.get(key) ?? 0) + 1);
    }
    return INSTRUCTION_STATE_FILTERS.filter(option => counts.has(option.value))
      .map(option => ({ ...option, count: counts.get(option.value) ?? 0 }));
  });

  readonly visibleItems = computed(() => {
    const type = this.typeFilter();
    const owner = this.ownerFilter();
    const state = this.productStateFilter();
    const query = this.query().trim().toLowerCase();
    return this.scopedItems().filter(item =>
      (type === 'all' || item.type === type)
      && (owner === 'all' || (owner === UNOWNED ? item.owner == null : item.owner === owner))
      && (state === 'all' || instructionStateFilter(item.productState) === state)
      && (!query || [
        item.id, item.title, item.name, item.path, item.owner, item.ownerTitle, item.description,
      ].some(value => value?.toLowerCase().includes(query))));
  });

  readonly unownedCount = computed(() => this.scopedItems().filter(item => item.owner == null).length);

  readonly productStateNote = computed(() => {
    const status = this.catalog()?.productStates;
    switch (status?.availability) {
      case 'warming': return 'Reading the product states of the instructions…';
      case 'unavailable': return `No product state: ${status.detail ?? 'unavailable'}`;
      case 'partial': return status.detail;
      default: return null;
    }
  });

  /**
   * The workspace view needs no Git history for its columns (AGT-5118): versions come
   * from kept numbers or content digests, so it shows no history notice.
   */
  readonly historyNote = computed(() => {
    const history = this.catalog()?.history;
    if (this.workspaceInstructions() || !history || history.state === 'ready') return null;
    return history.state === 'pending'
      ? 'Reading the Git history of the instructions…'
      : `No Git history: ${history.reason ?? 'unavailable'}`;
  });

  ngOnInit(): void {
    void this.load(PENDING_RETRIES);
  }

  selectKind(id: string): void {
    const tab = KIND_TABS.find(tab => tab.id === id);
    if (tab) this.typeFilter.set(tab.id);
  }

  versionLabel(item: InstructionItem): string | null {
    return item.version?.label || item.revision || item.lastChange?.sha.slice(0, 7) || null;
  }

  /** The full version, its source and the last change, for the version chip's title. */
  versionTitle(item: InstructionItem): string {
    const version = item.version;
    const parts = version ? [`${VERSION_SOURCE_LABELS[version.source]} ${version.id}`] : [];
    const change = item.lastChange;
    if (change) {
      parts.push(`Last change ${change.committedAt.slice(0, 10)}, ${change.release ? 'in ' + change.release : 'not in a release yet'}`);
    } else if (item.isOverride && item.overrideUpdatedAt) {
      parts.push(`Edited here ${item.overrideUpdatedAt.slice(0, 10)}`);
    }
    return parts.join('\n');
  }

  renderCount(item: InstructionItem): number | undefined {
    if (item.type !== 'prompt') return undefined;
    const prompt = this.promptByName().get(item.name);
    // Telemetry totals cover the template name across versions and origins.
    if (item.isOverride && (item.overrideScope !== 'global' || prompt?.hasDefault !== false)) return undefined;
    return prompt?.calls?.calls7d;
  }

  reviewState(item: InstructionItem) {
    if (item.isOverride) {
      const prompt = this.promptByName().get(item.name);
      const drift = item.overrideScope === 'global'
        ? prompt?.globalDefaultChangedSinceOverride ?? (
          !prompt?.projectOverrides?.length && prompt?.defaultChangedSinceOverride
        )
        : prompt?.projectOverrides?.some(origin =>
          origin.projectName === item.overrideProject && origin.stepId === item.overrideStep
          && origin.defaultChangedSinceOverride);
      if (drift) return { label: 'Drift', tone: 'warning' } as const;
    }
    if (!item.reviewStatus) return null;
    const review = promptReviewStatus(item.reviewStatus);
    return item.reviewStatus === 'current' && item.lastReviewedAt
      ? { ...review, label: 'Reviewed' }
      : review;
  }

  ownerHint(item: InstructionItem): string {
    switch (item.ownerSource) {
      case 'package': return 'Owner declared by the package';
      case 'inherited': return 'Owner of the overridden prompt';
      case 'override': return 'Owner recorded with the override';
      case 'type-default': return 'Default owner of this type';
      default: return '';
    }
  }

  overrideLabel(item: InstructionItem): string | null {
    if (!item.isOverride) return null;
    return item.overrideScope === 'project'
      ? `Override in ${item.overrideProject} · ${item.overrideStep}`
      : 'Application-wide override';
  }

  setOwner(value: string): void {
    this.ownerFilter.set(value);
  }

  setProductState(value: 'all' | InstructionStateFilter): void {
    this.productStateFilter.set(value);
  }

  private async load(retries: number): Promise<void> {
    try {
      const catalog = await this.api.catalog();
      this.catalog.set(catalog);
      this.error.set(null);
      // The first catalogue read starts the history producer and the product
      // state refresh; read once more when they have had time to publish, a
      // bounded number of times.
      const pending = catalog.history.state === 'pending' || catalog.productStates?.availability === 'warming';
      if (pending && retries > 0) {
        const timer = setTimeout(() => void this.load(retries - 1), PENDING_RETRY_MS);
        this.destroyRef.onDestroy(() => clearTimeout(timer));
      }
    } catch {
      this.error.set('The Instructions catalogue could not be loaded.');
    }
  }
}
