import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { CommentFieldComponent } from '../../../../components/comment-field/comment-field';
import type { WorkbenchDecisionComment } from '../../../../models/project-docs.model';
import { MAX_NOTE } from '../../models/decision-state.model';

/**
 * The recorded comment of one answer, each part with name and time, and "Add to
 * comment" (AGT-5555). What is recorded is read-only; a new paragraph goes below
 * it. The host may put a further quiet control beside the button. The text stays here until the document has it, so a failed request loses nothing.
 */
@Component({
  selector: 'app-dossier-decision-comments',
  host: { '[attr.title]': 'null' },
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CommentFieldComponent, DatePipe, PendingButtonDirective],
  templateUrl: './dossier-decision-comments.html',
  styleUrl: './dossier-decision-comments.scss',
})
export class DossierDecisionCommentsComponent {
  private readonly injector = inject(Injector);
  readonly comments = input.required<readonly WorkbenchDecisionComment[]>();
  /** The title of the question, for the names of the controls. */
  readonly title = input.required<string>();
  readonly canAdd = input(false);
  readonly disabled = input(false);
  readonly busy = input(false);
  readonly add = output<string>();

  protected readonly writing = signal(false);
  protected readonly text = signal('');
  /** The server counts all paragraphs of an answer together, with the empty line between them. */
  protected readonly room = computed(() => Math.max(0,
    MAX_NOTE - this.comments().reduce((length, comment) => length + comment.text.length + 2, 0)));
  private readonly field = viewChild(CommentFieldComponent);
  private readonly toggle = viewChild<ElementRef<HTMLButtonElement>>('toggle');

  constructor() {
    effect(() => {
      const last = this.comments().at(-1);
      untracked(() => {
        if (this.writing() && last && last.text === this.text().trim()) this.close();
      });
    });
  }

  protected open(): void {
    this.writing.set(true);
    afterNextRender(() => this.field()?.focus(), { injector: this.injector });
  }

  protected close(): void {
    this.writing.set(false);
    this.text.set('');
    afterNextRender(() => this.toggle()?.nativeElement.focus(), { injector: this.injector });
  }

  protected save(): void {
    const text = this.text().trim();
    if (text && !this.disabled()) this.add.emit(text);
  }
}
