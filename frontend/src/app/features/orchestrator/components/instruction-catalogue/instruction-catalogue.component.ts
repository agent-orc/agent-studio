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
import {
  INSTRUCTION_TYPE_LABELS,
  InstructionCatalogResponse,
  InstructionCatalogService,
  InstructionItem,
  InstructionType,
} from '../../../../services/instruction-catalog.service';

type TypeFilter = 'all' | InstructionType;

/** Unowned instructions get their own owner filter value. */
export const UNOWNED = '__unowned__';

const TYPE_ORDER: readonly InstructionType[] = ['prompt', 'skill', 'agent-doc', 'charter'];
const PENDING_RETRY_MS = 3_000;
const PENDING_RETRIES = 5;

/**
 * The Instructions catalogue (AGT-4787): every prompt, override, skill, agent
 * doc and persona charter with its owner persona, last change and release.
 * Filters by type, owner and (once AGT-4785 supplies it) product state.
 */
@Component({
  selector: 'app-instruction-catalogue',
  standalone: true,
  imports: [DatePipe, SegmentedControlComponent],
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
  /** Product state filter slot; only offered once an item carries a product state. */
  readonly productStateFilter = signal<string>('all');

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

  readonly productStates = computed(() => [...new Set(this.scopedItems()
    .map(item => item.productState?.label)
    .filter((label): label is string => !!label))].sort());

  readonly visibleItems = computed(() => {
    const type = this.typeFilter();
    const owner = this.ownerFilter();
    const state = this.productStateFilter();
    return this.scopedItems().filter(item =>
      (type === 'all' || item.type === type)
      && (owner === 'all' || (owner === UNOWNED ? item.owner == null : item.owner === owner))
      && (state === 'all' || item.productState?.label === state));
  });

  readonly unownedCount = computed(() => this.scopedItems().filter(item => item.owner == null).length);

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

  setProductState(value: string): void {
    this.productStateFilter.set(value);
  }

  private async load(retries: number): Promise<void> {
    try {
      const catalog = await this.api.catalog();
      this.catalog.set(catalog);
      this.error.set(null);
      // The first catalogue read starts the history producer; read once more
      // when it has had time to publish, a bounded number of times.
      if (catalog.history.state === 'pending' && retries > 0) {
        const timer = setTimeout(() => void this.load(retries - 1), PENDING_RETRY_MS);
        this.destroyRef.onDestroy(() => clearTimeout(timer));
      }
    } catch {
      this.error.set('The Instructions catalogue could not be loaded.');
    }
  }
}
