import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, inject, input, output, viewChild } from '@angular/core';

const MIN_ROWS = 4;
const MAX_ROWS = 12;
let fields = 0;

/**
 * The comment of an answer (AGT-5555): one labelled text field with its help
 * text. It opens with four rows, grows with the text to twelve and scrolls
 * after that. The host keeps the text.
 */
@Component({
  selector: 'app-comment-field',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './comment-field.html',
  styleUrl: './comment-field.scss',
})
export class CommentFieldComponent {
  readonly value = input('');
  readonly label = input('Comment');
  readonly help = input('Say why, or what must be different.');
  readonly maxLength = input(20_000);
  readonly disabled = input(false);
  readonly testId = input('comment-field');
  readonly valueChange = output<string>();

  protected readonly helpId = `comment-field-help-${++fields}`;
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private readonly area = viewChild.required<ElementRef<HTMLTextAreaElement>>('area');

  constructor() {
    afterRenderEffect(() => {
      this.value();
      this.fit();
    });
    if (typeof ResizeObserver === 'undefined') return;
    // The same text needs other rows in another width; the own change of height is no reason to measure again.
    let width = 0;
    const observer = new ResizeObserver(([entry]) => {
      if (entry.contentRect.width === width) return;
      width = entry.contentRect.width;
      this.fit();
    });
    observer.observe(this.host);
    inject(DestroyRef).onDestroy(() => observer.disconnect());
  }

  focus(): void {
    this.area().nativeElement.focus();
  }

  protected write(text: string): void {
    this.fit();
    this.valueChange.emit(text);
  }

  private fit(): void {
    const area = this.area().nativeElement;
    const style = getComputedStyle(area);
    const line = parseFloat(style.lineHeight);
    // The page keeps its height while the field is measured, so it does not jump.
    this.host.style.minHeight = `${this.host.offsetHeight}px`;
    // A field that scrolls has room for a scrollbar in its height.
    area.style.overflowY = 'hidden';
    area.rows = MIN_ROWS;
    const text = area.scrollHeight - (parseFloat(style.paddingTop) || 0) - (parseFloat(style.paddingBottom) || 0);
    const rows = line > 0 ? Math.round(text / line) : MIN_ROWS;
    area.rows = Math.min(MAX_ROWS, Math.max(MIN_ROWS, rows));
    area.style.overflowY = rows > MAX_ROWS ? 'auto' : 'hidden';
    this.host.style.minHeight = '';
  }
}
