import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, afterRenderEffect, computed, effect,
  inject, input, linkedSignal, output, signal, untracked, viewChild,
} from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { codeLineToken, type CodeLineRef } from '../../../../../core/navigation/task-code-route';
import { CodeHighlighter } from '../code-highlighter';
import { lineRefOf, rowIndexOf, type CodeRow } from '../code-rows.model';
import { LineWindow } from '../line-window';

/** Rows kept above and below the visible part. */
const EXTRA_ROWS = 20;
/** Number, sign and padding beside the text, in characters. */
const GUTTER_CHARACTERS = 10;
/** A longer line is cut: one line of minified code would otherwise fill the page. */
const MAX_LINE_LENGTH = 4000;

/**
 * The lines of a file. Only the rows near the visible part are in the page, so
 * a file with thousands of lines opens as fast as a short one. The list is one
 * Tab stop: the arrow keys move along the lines and Enter selects one.
 */
@Component({
  selector: 'app-code-lines',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StudioIconComponent],
  templateUrl: './code-lines.component.html',
  styleUrl: './code-lines.component.scss',
})
export class CodeLinesComponent {
  readonly rows = input.required<readonly CodeRow[]>();
  /** Names the file and mode the rows belong to. Another place starts at its top, or at its line. */
  readonly place = input.required<string>();
  readonly language = input<string | null>(null);
  readonly line = input<CodeLineRef | null>(null);
  readonly questions = input<ReadonlyMap<string, readonly string[]>>(new Map());
  readonly lineChange = output<CodeLineRef | null>();
  readonly ask = output<void>();

  private readonly scroller = viewChild.required<ElementRef<HTMLElement>>('scroller');
  private readonly probe = viewChild.required<ElementRef<HTMLElement>>('probe');

  private readonly scrollTop = signal(0);
  private readonly size = signal({ width: 800, height: 800, character: 7.5, row: 20 });
  private readonly measured = signal(0);

  private readonly window = computed(() => {
    const { width, character, row } = this.size();
    const perLine = Math.max(10, Math.floor(width / character) - GUTTER_CHARACTERS);
    const rows = this.rows();
    return new LineWindow(rows.length, index => {
      const entry = rows[index];
      return entry.kind === 'line' ? Math.max(1, Math.ceil(Math.min(entry.text.length, MAX_LINE_LENGTH) / perLine)) * row : row * 1.5;
    });
  });
  private readonly highlighter = computed(() => new CodeHighlighter(
    this.rows().map(row => row.kind === 'line' ? row.text.slice(0, MAX_LINE_LENGTH) : ''), this.language()));

  readonly selectedIndex = computed(() => rowIndexOf(this.rows(), this.line()));
  /** The row the arrow keys stand on. */
  readonly activeIndex = linkedSignal<readonly CodeRow[], number>({
    source: this.rows,
    computation: () => untracked(this.selectedIndex),
  });

  readonly visible = computed(() => {
    this.measured();
    const window = this.window();
    const { start, end } = window.range(this.scrollTop(), this.size().height, EXTRA_ROWS);
    return { start, end, top: window.top(start), height: window.height };
  });
  readonly shown = computed(() => {
    const { start, end } = this.visible();
    const highlighter = this.highlighter();
    return this.rows().slice(start, end).map((row, offset) => {
      const ref = lineRefOf(row);
      return {
        row, index: start + offset, html: highlighter.html(start + offset),
        text: row.kind === 'line' && row.text.length > MAX_LINE_LENGTH ? `${row.text.slice(0, MAX_LINE_LENGTH)} …` : row.kind === 'line' ? row.text : '',
        questions: ref ? this.questions().get(codeLineToken(ref)) ?? [] : [],
      };
    });
  });
  readonly activeId = computed(() => {
    const index = this.activeIndex();
    const { start, end } = this.visible();
    return index >= start && index < end ? `code-line-${index}` : null;
  });
  readonly selectedLabel = computed(() => {
    const line = this.line();
    if (!line || this.selectedIndex() < 0) return null;
    return line.side === 'old' ? `Removed line ${line.number}` : `Line ${line.number}`;
  });

  /** A row to bring into view once the rows around it have their real heights. */
  private target = -1;

  constructor() {
    const destroyRef = inject(DestroyRef);
    afterNextRender(() => {
      const element = this.scroller().nativeElement;
      const resize = (): void => {
        const probe = this.probe().nativeElement.getBoundingClientRect();
        const next = { width: element.clientWidth || 800, height: element.clientHeight || 800,
          character: probe.width / 10 || 7.5, row: probe.height || 20 };
        const now = this.size();
        if (now.width === next.width && now.height === next.height && now.character === next.character && now.row === next.row) return;
        const first = this.window().indexAt(this.scrollTop());
        this.size.set(next);
        if (this.target < 0 && first > 0) this.scrollTo(this.window().top(first));
      };
      resize();
      if (typeof ResizeObserver === 'undefined') return;
      const observer = new ResizeObserver(resize);
      observer.observe(element);
      destroyRef.onDestroy(() => observer.disconnect());
    });
    effect(() => {
      this.place();
      this.rows();
      untracked(() => {
        this.target = this.selectedIndex();
        if (this.target < 0) this.scrollTo(0);
      });
    });
    effect(() => {
      const { start, end } = this.visible();
      this.highlighter().request(start, end);
    });
    afterRenderEffect(() => {
      const { start } = this.visible();
      this.shown();
      untracked(() => this.settle(start));
    });
  }

  onScroll(): void {
    this.scrollTop.set(this.scroller().nativeElement.scrollTop);
  }

  onFocus(): void {
    if (this.activeIndex() < 0) this.activeIndex.set(this.nextLine(this.window().indexAt(this.scrollTop()) - 1, 1));
  }

  onClick(event: MouseEvent): void {
    // Marking text with the pointer also ends in a click.
    if (window.getSelection?.()?.type === 'Range') return;
    const row = (event.target as HTMLElement).closest<HTMLElement>('[data-index]');
    if (row) this.select(Number(row.dataset['index']));
  }

  onKey(event: KeyboardEvent): void {
    if (event.altKey || event.ctrlKey || event.metaKey) return;
    const active = this.activeIndex();
    const page = Math.max(1, Math.floor(this.size().height / this.size().row) - 1);
    switch (event.key) {
      case 'ArrowDown': this.moveTo(this.nextLine(active, 1)); break;
      case 'ArrowUp': this.moveTo(this.nextLine(active, -1)); break;
      case 'PageDown': this.moveTo(this.nextLine(Math.min(active + page, this.rows().length) - 1, 1)); break;
      case 'PageUp': this.moveTo(this.nextLine(Math.max(active - page, -1) + 1, -1)); break;
      case 'Home': this.moveTo(this.nextLine(-1, 1)); break;
      case 'End': this.moveTo(this.nextLine(this.rows().length, -1)); break;
      case 'Enter':
      case ' ': this.select(active); break;
      default: return;
    }
    event.preventDefault();
    // The arrow keys also walk the cards of a lane.
    event.stopPropagation();
  }

  private select(index: number): void {
    const line = lineRefOf(this.rows()[index]);
    if (!line) return;
    this.activeIndex.set(index);
    this.lineChange.emit(line);
  }

  /** The next row that is a line, or -1. */
  private nextLine(from: number, by: 1 | -1): number {
    const rows = this.rows();
    for (let index = from + by; index >= 0 && index < rows.length; index += by) {
      if (rows[index].kind === 'line') return index;
    }
    return -1;
  }

  private moveTo(index: number): void {
    if (index < 0) return;
    this.activeIndex.set(index);
    const top = this.window().top(index);
    const bottom = this.window().top(index + 1);
    const { height } = this.size();
    if (top < this.scrollTop()) this.scrollTo(top);
    else if (bottom > this.scrollTop() + height) this.scrollTo(bottom - height);
  }

  /** Take the real heights of the shown rows and keep the text under the reader in place. */
  private settle(start: number): void {
    const element = this.scroller().nativeElement;
    const window = this.window();
    const first = window.indexAt(this.scrollTop());
    const inside = this.scrollTop() - window.top(first);
    const heights = [...element.querySelectorAll<HTMLElement>('[data-index]')].map(row => row.getBoundingClientRect().height);
    const changed = window.measure(start, heights);
    if (this.target >= 0) {
      const middle = window.top(this.target) - this.size().height / 3;
      const reached = !changed && Math.abs(Math.max(0, middle) - this.scrollTop()) < 1;
      this.scrollTo(middle);
      if (reached || this.scrollTop() === 0 || this.scrollTop() + this.size().height >= window.height - 1) this.target = changed ? this.target : -1;
    } else if (changed && inside >= 0) {
      this.scrollTo(window.top(first) + inside);
    }
    if (changed) this.measured.update(count => count + 1);
  }

  private scrollTo(top: number): void {
    const limit = Math.max(0, this.window().height - this.size().height);
    const next = Math.max(0, Math.min(top, limit));
    this.scrollTop.set(next);
    const element = this.scroller().nativeElement;
    // The space grows with the measured rows, so the element can lag one render behind.
    if (Math.abs(element.scrollTop - next) >= 1) queueMicrotask(() => { element.scrollTop = next; });
  }
}
