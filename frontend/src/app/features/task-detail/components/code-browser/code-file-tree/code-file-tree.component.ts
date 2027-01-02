import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, afterRenderEffect, computed, effect,
  inject, input, model, output, signal, untracked, viewChild,
} from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { GitFileChange } from '../../../../git';
import { CODE_AREAS, CODE_AREA_LABELS, areaCounts, type CodeArea } from '../code-files.model';
import { filesInTreeOrder, visibleTreeRows, type CodeTreeNode } from '../code-tree.model';

/** The changed files as a tree, with a search field and a choice of the area. */
@Component({
  selector: 'app-code-file-tree',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TooltipDirective, DisclosureMarkerComponent],
  templateUrl: './code-file-tree.component.html',
  styleUrl: './code-file-tree.component.scss',
})
export class CodeFileTreeComponent {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly tree = viewChild<ElementRef<HTMLElement>>('tree');

  readonly files = input.required<readonly GitFileChange[]>();
  /** The rows the search and the area leave. */
  readonly nodes = input.required<readonly CodeTreeNode[]>();
  readonly selected = input<string | null>(null);
  readonly query = model.required<string>();
  readonly area = model.required<CodeArea | null>();
  readonly openFile = output<string>();

  private readonly closed = signal<ReadonlySet<string>>(new Set());
  private readonly focused = signal<string | null>(null);

  readonly areas = computed(() => {
    const counts = areaCounts(this.files());
    return CODE_AREAS.map(area => ({ area, label: `${CODE_AREA_LABELS[area]} ${counts[area]}` }));
  });
  /** A search opens every folder, so no hit is hidden. */
  readonly rows = computed(() => visibleTreeRows(this.nodes(), this.query().trim() ? new Set<string>() : this.closed()));
  /** The one row the Tab key reaches. */
  readonly tabRow = computed(() => {
    const rows = this.rows();
    return rows.find(row => row.path === this.focused())?.path
      ?? rows.find(row => row.path === this.selected())?.path ?? rows[0]?.path ?? null;
  });

  /** The open file, once the list holds it: the files of a part come after the address. */
  private readonly listed = computed(() => {
    const selected = this.selected();
    return selected && filesInTreeOrder(this.nodes()).includes(selected) ? selected : null;
  });
  /** The height the tree had when its rows were last placed. */
  private height = 0;

  constructor() {
    effect(() => {
      const selected = this.selected();
      if (!selected) return;
      untracked(() => {
        this.focused.set(selected);
        this.closed.update(closed => new Set([...closed].filter(folder => !selected.startsWith(`${folder}/`))));
      });
    });
    afterRenderEffect(() => {
      const listed = this.listed();
      if (listed) untracked(() => this.reveal(listed));
    });
    // A note or a banner above the panel makes the tree lower after the row was placed.
    const destroyRef = inject(DestroyRef);
    afterNextRender(() => {
      if (typeof ResizeObserver === 'undefined') return;
      const observer = new ResizeObserver(() => this.onResize());
      observer.observe(this.host.nativeElement);
      destroyRef.onDestroy(() => observer.disconnect());
    });
  }

  isOpen(node: CodeTreeNode): boolean {
    return this.query().trim() !== '' || !this.closed().has(node.path);
  }

  setArea(value: string): void {
    this.area.set(CODE_AREAS.find(area => area === value) ?? null);
  }

  onTreeClick(event: MouseEvent): void {
    const path = (event.target as HTMLElement).closest<HTMLElement>('[data-path]')?.dataset['path'];
    const node = this.rows().find(row => row.path === path);
    if (node) this.activate(node);
  }

  private activate(node: CodeTreeNode): void {
    this.focused.set(node.path);
    if (node.file) this.openFile.emit(node.path);
    else this.toggle(node, !this.isOpen(node));
  }

  onSearchKey(event: KeyboardEvent): void {
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      this.focus(this.rows()[0]);
    } else if (event.key === 'Enter') {
      const first = this.rows().find(row => row.file);
      if (first) this.openFile.emit(first.path);
    }
  }

  onTreeKey(event: KeyboardEvent): void {
    if (event.altKey || event.ctrlKey || event.metaKey) return;
    const rows = this.rows();
    const index = rows.findIndex(row => row.path === this.tabRow());
    const node = rows[index];
    if (!node) return;
    switch (event.key) {
      case 'ArrowDown': this.focus(rows[index + 1]); break;
      case 'ArrowUp': this.focus(rows[index - 1]); break;
      case 'Home': this.focus(rows[0]); break;
      case 'End': this.focus(rows.at(-1)); break;
      case 'ArrowRight':
        if (!node.file && this.isOpen(node)) this.focus(rows[index + 1]);
        else if (!node.file) this.toggle(node, true);
        break;
      case 'ArrowLeft':
        if (!node.file && this.isOpen(node)) this.toggle(node, false);
        else this.focus(rows.slice(0, index).reverse().find(row => row.depth < node.depth));
        break;
      case 'Enter':
      case ' ': this.activate(node); break;
      default: return;
    }
    event.preventDefault();
    // The arrow keys also walk the cards of a lane.
    event.stopPropagation();
  }

  /** Keeps the row of the open file in view, unless the person scrolled away from it. */
  private onResize(): void {
    const tree = this.tree()?.nativeElement;
    const listed = this.listed();
    const row = listed ? this.element(listed) : undefined;
    if (!tree?.clientHeight || !listed || !row) return;
    const { top, bottom } = placeOf(row, tree);
    if (top >= 0 && bottom <= this.height) this.reveal(listed);
    this.height = tree.clientHeight;
  }

  /** Scrolls only the tree; `scrollIntoView` would also move the page around it. */
  private reveal(path: string): void {
    const tree = this.tree()?.nativeElement;
    const row = this.element(path);
    if (!tree || !row) return;
    this.height = tree.clientHeight;
    const { top, bottom } = placeOf(row, tree);
    if (top < 0 || bottom > this.height) tree.scrollTop += (top + bottom - this.height) / 2;
  }

  private toggle(node: CodeTreeNode, open: boolean): void {
    this.closed.update(closed => {
      const next = new Set(closed);
      if (open) next.delete(node.path);
      else next.add(node.path);
      return next;
    });
  }

  private focus(node: CodeTreeNode | undefined): void {
    if (!node) return;
    this.focused.set(node.path);
    this.element(node.path)?.focus();
  }

  private element(path: string): HTMLElement | undefined {
    return [...this.host.nativeElement.querySelectorAll<HTMLElement>('[role="treeitem"]')]
      .find(row => row.dataset['path'] === path);
  }
}

/** Upper and lower edge of a row, from the top of the visible part of the tree. */
function placeOf(row: HTMLElement, tree: HTMLElement): { top: number; bottom: number } {
  const start = tree.getBoundingClientRect().top;
  const { top, bottom } = row.getBoundingClientRect();
  return { top: top - start, bottom: bottom - start };
}
