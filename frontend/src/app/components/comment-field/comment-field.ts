import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, inject, input, output, viewChild,
} from '@angular/core';

const ROWS = 4;
const MAX_ROWS = 12;
let fields = 0;

/**
 * The comment on a decision (AGT-5555): four rows that grow with the text to
 * twelve and then scroll. The decision rail and the phone's Decide page share it.
 */
@Component({
  selector: 'app-comment-field',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './comment-field.html',
  styleUrl: './comment-field.scss',
})
export class CommentFieldComponent {
  readonly value = input('');
  readonly disabled = input(false);
  readonly maxLength = input(20_000);
  readonly testId = input('comment-field');
  readonly valueChange = output<string>();

  protected readonly rows = ROWS;
  protected readonly helpId = `comment-field-help-${++fields}`;
  private readonly field = viewChild.required<ElementRef<HTMLTextAreaElement>>('field');

  constructor() {
    afterRenderEffect(() => {
      const value = this.value();
      const field = this.field().nativeElement;
      // A host keeps the text without outer spaces; writing that back would take the space just typed.
      if (field.value.trim() !== value.trim()) field.value = value;
      this.fit();
    });
    const destroyRef = inject(DestroyRef);
    afterRenderEffect(() => {
      const field = this.field().nativeElement;
      if (typeof ResizeObserver === 'undefined') return;
      // Another width breaks the lines at other places.
      let width = field.clientWidth;
      const observer = new ResizeObserver(() => {
        if (field.clientWidth === width) return;
        width = field.clientWidth;
        this.fit();
      });
      observer.observe(field);
      destroyRef.onDestroy(() => observer.disconnect());
    });
  }

  focus(): void {
    this.field().nativeElement.focus();
  }

  protected write(): void {
    this.fit();
    this.valueChange.emit(this.field().nativeElement.value);
  }

  /** The fewest rows that show the whole text, between four and twelve. */
  private fit(): void {
    const field = this.field().nativeElement;
    const overflows = () => field.scrollHeight > field.clientHeight;
    while (field.rows > ROWS && !overflows()) field.rows--;
    while (field.rows < MAX_ROWS && overflows()) field.rows++;
  }
}
