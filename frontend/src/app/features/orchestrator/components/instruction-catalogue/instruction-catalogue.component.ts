import { DatePipe } from '@angular/common';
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
import { ProductStateBadgeComponent } from '@studio/ui';
import {
  INSTRUCTION_TYPE_LABELS,
  InstructionCatalogResponse,
  InstructionCatalogService,
  InstructionItem,
  InstructionType,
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
  imports: [DatePipe, ProductStateBadgeComponent, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './instruction-catalogue.component.html',
  styleUrl: './instruction-catalogue.component.scss',
})
export class InstructionCatalogueComponent implements OnInit {
  private readonly api = inject(InstructionCatalogService);
  private readonly destroyRef = inject(DestroyRef);

  /** Project scope: limits project overrides to this project; null shows every project. */
  readonly projectName = input<string | null>(null);
  readonly openInstruction = output<InstructionItem>();

  readonly catalog = signal<InstructionCatalogResponse | null>(null);
  readonly error = signal<string | null>(null);
  readonly typeFilter = signal<TypeFilter>('all');
  readonly ownerFilter = signal<string>('all');
  readonly productStateFilter = signal<'all' | InstructionStateFilter>('all');

  readonly typeLabels = INSTRUCTION_TYPE_LABELS;
  readonly unowned = UNOWNED;

  readonly scopedItems = computed(() => {
    const project = this.projectName();
    const items = this.catalog()?.items ?? [];
    return project
      ? items.filter(item => item.overrideScope !== 'project'
        || item.overrideProject?.localeCompare(project, undefined, { sensitivity: 'accent' }) === 0)
      : items;
  });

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
    return this.scopedItems().filter(item =>
      (type === 'all' || item.type === type)
      && (owner === 'all' || (owner === UNOWNED ? item.owner == null : item.owner === owner))
      && (state === 'all' || instructionStateFilter(item.productState) === state));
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

  readonly historyNote = computed(() => {
    const history = this.catalog()?.history;
    if (!history || history.state === 'ready') return null;
    return history.state === 'pending'
      ? 'Reading the Git history of the instructions…'
      : `No Git history: ${history.reason ?? 'unavailable'}`;
  });

  ngOnInit(): void {
    void this.load(PENDING_RETRIES);
  }

  ownerHint(item: InstructionItem): string {
    switch (item.ownerSource) {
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
