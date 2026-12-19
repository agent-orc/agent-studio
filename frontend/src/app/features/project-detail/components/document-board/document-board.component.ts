import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { documentColumn, documentStateCheckDetail, dossierStatusLabel, dossierStatusTone } from '../../../../models/dossier-presentation';
import type { DocumentColumn, DocumentStateOption, WorkbenchOverview, WorkbenchOverviewItem } from '../../../../models/project-docs.model';
import { NowTickService } from '../../../../services/now-tick.service';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import { TagRegistryStore } from '../../../../services/tag-registry.store';
import { DocumentStateFormComponent } from '../document-state-form/document-state-form.component';
import { DOCUMENT_FILTER_GROUPS, DocumentBoardViewStateService, type DocumentBoardRows, type DocumentFilterGroup } from './document-board-view-state.service';

const DAY_MS = 86_400_000;
const UNSET = 'none';
const ROW_OPTIONS: readonly SegmentedOption<DocumentBoardRows>[] = [
  { value: 'one', label: 'One board' },
  { value: 'kind', label: 'By kind' },
];
const FILTER_LABELS: Record<DocumentFilterGroup, string> = {
  kind: 'Kind', area: 'Area', facet: 'Facet', owner: 'Owner',
};

interface BoardCard {
  id: string;
  item: WorkbenchOverviewItem;
  column: DocumentColumn | null;
  options: readonly DocumentStateOption[];
  filters: Record<DocumentFilterGroup, readonly string[]>;
  area: string;
  age: number | null;
  total: number;
  done: number;
  check: string | null;
}

interface BoardCell {
  column: DocumentColumn;
  label: string;
  unavailable: boolean;
  /** AGT-5022: an empty Draft lane collapses to a narrow rail (Increment 3). */
  rail: boolean;
  cards: BoardCard[];
}

@Component({
  selector: 'app-document-board',
  imports: [
    AppTooltipDirective, CountBadgeComponent, DialogComponent, DisclosureMarkerComponent,
    DocumentStateFormComponent, NgTemplateOutlet, SegmentedControlComponent, StatusIndicatorComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './document-board.component.html',
  styleUrl: './document-board.component.scss',
})
export class DocumentBoardComponent {
  readonly overview = input.required<WorkbenchOverview>();
  readonly openDocument = output<WorkbenchOverviewItem>();
  readonly documentMoved = output<void>();

  private readonly tags = inject(TagRegistryStore);
  private readonly now = inject(NowTickService).now;
  readonly readOnly = inject(PublicDemoModeService).readOnly;
  readonly view = inject(DocumentBoardViewStateService);

  readonly rowOptions = ROW_OPTIONS;
  readonly stateLabel = dossierStatusLabel;
  readonly stateTone = dossierStatusTone;
  readonly filtersExpanded = signal(false);
  readonly expandedGroup = signal<DocumentFilterGroup | null>(null);
  readonly collapsedArchive = signal<ReadonlySet<string>>(new Set());
  readonly drag = signal<BoardCard | null>(null);
  readonly dropTarget = signal<BoardCell | null>(null);
  readonly move = signal<{ card: BoardCard; options: readonly DocumentStateOption[] } | null>(null);
  readonly busy = signal(false);
  readonly hint = signal('');

  private readonly kinds = computed(() => new Map(
    this.overview().kinds?.map(kind => [kind.id, kind] as const),
  ));
  private readonly registries = computed(() => new Map(
    [...new Set(this.overview().items.map(item => item.projectName))]
      .map(project => [project, this.tags.byIdForProject(project)] as const),
  ));
  private readonly cards = computed<BoardCard[]>(() => this.overview().items.map(item => {
    const workbench = item.workbench;
    const kind = workbench.kind ?? UNSET;
    const registry = this.registries().get(item.projectName);
    const tags = workbench.tags ?? [];
    const areas = tags.filter(tag => registry?.get(tag)?.kind === 'area');
    const date = Date.parse(workbench.updatedAtUtc);
    const progress = workbench.documentation;
    return {
      id: item.projectName + ':' + workbench.id,
      item,
      column: documentColumn(workbench),
      options: (workbench.kind ? this.kinds().get(kind)?.states : this.overview().unsetKindStates) ?? [],
      filters: { kind: [kind], area: areas, facet: tags.filter(tag => !areas.includes(tag)), owner: [workbench.owner ?? UNSET] },
      area: areas.map(id => registry?.get(id)?.label ?? id).join(', '),
      age: Number.isFinite(date) ? Math.max(0, Math.floor((this.now() - date) / DAY_MS)) : null,
      total: progress ? progress.totalCount - progress.missingCount : 0,
      done: progress?.terminalCount ?? 0,
      check: documentStateCheckDetail(workbench),
    };
  }));
  private readonly searched = computed(() => {
    const text = this.view.query().trim().toLowerCase();
    return this.cards().filter(({ item: { workbench, projectName } }) =>
      [workbench.title, workbench.key, workbench.entryPath, workbench.ownerTitle, workbench.owner,
        workbench.kindLabel, workbench.summary, projectName].some(value => value?.toLowerCase().includes(text)));
  });
  private readonly base = computed(() => this.searched().filter(card =>
    (!this.view.onlyCheck() || card.check) && (!this.view.onlyDecisions() || hasDecisions(card))));
  readonly decisionCount = computed(() => this.searched().filter(card =>
    hasDecisions(card) && (!this.view.onlyCheck() || card.check) && this.matches(card)).length);
  readonly kindTotal = computed(() => this.base().filter(card => this.matches(card, 'kind')).length);
  readonly filtered = computed(() => this.base().filter(card => this.matches(card)));
  readonly unplaced = computed(() => this.filtered().filter(card => !card.column));
  readonly checkCount = computed(() => this.searched().filter(card => card.check && (!this.view.onlyDecisions() || hasDecisions(card)) && this.matches(card)).length);
  readonly selectedChipCount = computed(() =>
    DOCUMENT_FILTER_GROUPS.reduce((count, group) => count + this.view.selection()[group].length, 0));
  readonly hasFilters = computed(() => !!this.view.query().trim() || this.view.onlyCheck()
    || this.view.onlyDecisions() || this.selectedChipCount() > 0);

  readonly filterGroups = computed(() => {
    const labels: Record<DocumentFilterGroup, Map<string, string>> = {
      kind: new Map([...this.kinds().values()].map(kind => [kind.id, kind.label] as const)),
      area: new Map(),
      facet: new Map(),
      owner: new Map(),
    };
    labels.kind.set(UNSET, 'Unclassified');
    for (const tag of this.tags.workspaceTags()) {
      if (tag.kind === 'area') labels.area.set(tag.id, tag.label);
      if (tag.kind === 'facet') labels.facet.set(tag.id, tag.label);
    }
    for (const card of this.cards()) {
      const { item: { workbench, projectName }, filters } = card;
      labels.kind.set(filters.kind[0], workbench.kindLabel ?? labels.kind.get(filters.kind[0]) ?? workbench.kind ?? 'Unclassified');
      labels.owner.set(filters.owner[0], workbench.ownerTitle ?? workbench.owner ?? 'Unassigned');
      const registry = this.registries().get(projectName);
      for (const group of ['area', 'facet'] as const) {
        for (const id of filters[group]) labels[group].set(id, registry?.get(id)?.label ?? id);
      }
    }

    return DOCUMENT_FILTER_GROUPS.map(group => {
      const selected = this.view.selection()[group];
      const counts = new Map<string, number>();
      for (const card of this.base()) {
        if (!this.matches(card, group)) continue;
        for (const id of new Set(card.filters[group])) counts.set(id, (counts.get(id) ?? 0) + 1);
      }
      for (const id of selected) {
        if (!labels[group].has(id)) labels[group].set(id, id);
      }
      const chips = [...labels[group]].map(([id, label]) => ({
        id, label, count: counts.get(id) ?? 0, selected: selected.includes(id),
      }));
      if (group !== 'kind') chips.sort((left, right) => left.label.localeCompare(right.label));
      return { group, label: FILTER_LABELS[group], chips, selected: selected.length };
    });
  });

  readonly rows = computed(() => {
    const filters = this.view.selection().kind;
    const singleKind = filters.length === 1 ? filters[0] : null;
    const kindRows = this.view.rows() === 'kind';
    const kinds = this.filterGroups()[0].chips;
    const rows = kindRows ? kinds.filter(({ id }) => !filters.length || filters.includes(id)) : [{ id: 'all', label: '' }];
    const columns = this.overview().columns ?? (['draft', 'proposed', 'in-delivery', 'current', 'archived'] as const)
      .map(id => ({ id, label: dossierStatusLabel({ status: id }) }));
    const byColumn = new Map<DocumentColumn, BoardCard[]>();
    for (const card of this.filtered()) {
      if (!card.column) continue;
      const cards = byColumn.get(card.column) ?? [];
      cards.push(card);
      byColumn.set(card.column, cards);
    }
    const draftEmpty = !byColumn.get('draft')?.length;
    return rows.map(row => {
      const kind = kindRows ? row.id : singleKind;
      const states = kind === UNSET ? this.overview().unsetKindStates : kind ? this.kinds().get(kind)?.states : undefined;
      const cells = columns.map(({ id: column, label }): BoardCell => {
        const options = states?.filter(option => option.column === column);
        return {
          column,
          label: singleKind && options?.length ? options.map(option => option.label).join(' / ') : label,
          unavailable: options?.length === 0,
          rail: column === 'draft' && draftEmpty,
          cards: (byColumn.get(column) ?? []).filter(card => !kindRows || card.filters.kind.includes(row.id)),
        };
      });
      return { ...row, cells, count: cells.reduce((count, cell) => count + cell.cards.length, 0) };
    });
  });

  /** Grid tracks of the lanes: a collapsed lane takes the rail width, every other lane an equal share. */
  readonly columnTracks = computed(() => (this.rows()[0]?.cells ?? [])
    .map(cell => cell.rail ? 'var(--studio-rail-width)' : 'minmax(0, 1fr)').join(' '));

  constructor() {
    effect(() => {
      for (const project of new Set(this.overview().items.map(item => item.projectName))) this.tags.ensureProject(project);
    });
  }

  canMove(card: BoardCard): boolean {
    return !!card.column && card.options.length > 0 && !this.readOnly();
  }

  toggleArchive(row: string): void {
    this.collapsedArchive.update(current => {
      const next = new Set(current);
      if (next.has(row)) next.delete(row);
      else next.add(row);
      return next;
    });
  }

  startDrag(event: DragEvent, card: BoardCard): void {
    if (!this.canMove(card) || !event.dataTransfer || this.move()) {
      event.preventDefault();
      return;
    }
    event.dataTransfer.effectAllowed = 'move';
    event.dataTransfer.setData('text/plain', card.item.workbench.key ?? card.item.workbench.title);
    this.drag.set(card);
    this.hint.set('');
  }

  endDrag(): void {
    this.drag.set(null);
    this.dropTarget.set(null);
  }

  dragOver(event: DragEvent, cell: BoardCell, row: string): void {
    const card = this.drag();
    if (!card || !this.inRow(card, row)) {
      this.dropTarget.set(null);
      return;
    }
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'move';
    this.dropTarget.set(cell);
  }

  dragLeave(event: DragEvent, cell: BoardCell): void {
    if (this.dropTarget() === cell && !(event.currentTarget as HTMLElement).contains(event.relatedTarget as Node | null)) {
      this.dropTarget.set(null);
    }
  }

  drop(event: DragEvent, cell: BoardCell, row: string): void {
    const dragged = this.drag();
    if (!dragged) return;
    event.preventDefault();
    this.endDrag();
    if (cell.column === dragged.column || !this.inRow(dragged, row)) return;
    const card = this.cards().find(candidate => candidate.id === dragged.id);
    if (!card || card.column === cell.column || !this.canMove(card)) return;
    const options = card.options.filter(option => option.column === cell.column);
    if (options.length === 0) {
      this.hint.set(`${card.item.workbench.kindLabel ?? this.kinds().get(card.filters.kind[0])?.label ?? 'This kind'} has no state in ${cell.label}.`);
      return;
    }
    this.openMove(card, options);
  }

  openMove(card: BoardCard, options = card.options): void {
    if (!this.canMove(card) || this.move()) return;
    this.hint.set('');
    this.move.set({ card, options });
  }

  closeMove(): void {
    if (!this.busy()) this.move.set(null);
  }

  saved(): void {
    this.closeMove();
    this.hint.set('State saved.');
    this.documentMoved.emit();
  }

  scrollOnKey(event: KeyboardEvent, surface: HTMLElement): void {
    if (event.altKey || event.ctrlKey || event.metaKey || event.defaultPrevented) return;
    if ((event.target as HTMLElement).closest('input, select, textarea, [contenteditable], [role="radiogroup"]')) return;
    const moves: Record<string, number> = {
      ArrowUp: -48, ArrowDown: 48, PageUp: -surface.clientHeight, PageDown: surface.clientHeight,
      Home: -surface.scrollHeight, End: surface.scrollHeight,
    };
    if (!Object.hasOwn(moves, event.key)) return;
    event.preventDefault();
    event.stopPropagation();
    surface.scrollBy({ top: moves[event.key] });
  }

  private matches(card: BoardCard, except?: DocumentFilterGroup): boolean {
    const selection = this.view.selection();
    return DOCUMENT_FILTER_GROUPS.every(group => group === except || !selection[group].length
      || selection[group].some(id => card.filters[group].includes(id)));
  }

  private inRow(card: BoardCard, row: string): boolean {
    return row === 'all' || card.filters.kind.includes(row);
  }
}

function hasDecisions(card: BoardCard): boolean {
  return (card.item.workbench.openDecisionCount ?? 0) > 0;
}
