import { ChangeDetectionStrategy, Component, input, output, signal } from '@angular/core';
import type { ConceptParagraph } from '../concept-review.model';

/**
 * The delivered concept document as readable paragraphs (AGT-5018). Each paragraph
 * can take one comment; the tab sends all comments as one follow-up round. The text
 * is rendered as text, never as repository HTML.
 */
@Component({
  selector: 'app-concept-document-reader',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './concept-document-reader.component.html',
  styleUrl: './concept-document-reader.component.scss',
})
export class ConceptDocumentReaderComponent {
  readonly paragraphs = input.required<readonly ConceptParagraph[]>();
  readonly comments = input.required<Readonly<Partial<Record<number, string>>>>();
  readonly locked = input(false);
  readonly commentChange = output<{ index: number; text: string }>();

  readonly editing = signal<number | null>(null);

  edit(index: number): void {
    this.editing.set(index);
  }

  close(): void {
    this.editing.set(null);
  }

  update(index: number, event: Event): void {
    this.commentChange.emit({ index, text: (event.target as HTMLTextAreaElement).value });
  }

  remove(index: number): void {
    this.commentChange.emit({ index, text: '' });
    this.editing.set(null);
  }
}
