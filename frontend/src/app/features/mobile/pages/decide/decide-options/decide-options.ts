import { ChangeDetectionStrategy, Component, computed, input, model } from '@angular/core';
import { RovingFocusDirective } from '@studio/ui/directives/roving-focus.directive';
import { CommentFieldComponent } from '../../../../../components/comment-field/comment-field';
import { commentLimit, type DecideOption, type DecideQuestion } from '../../../../decide';
import type { DecideDraft } from '../../../models/decide-draft';
import { OWN_ANSWER, answerOptions, asksWords } from '../models/decide-answer';

/** The choices of a question, the answer in the person's own words, and a comment beside a chosen option (AGT-5592). */
@Component({
  selector: 'app-mobile-decide-options',
  imports: [CommentFieldComponent, RovingFocusDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-options.html',
  styleUrl: './decide-options.scss',
})
export class DecideOptionsComponent {
  readonly question = input.required<DecideQuestion>();
  readonly locked = input(false);
  readonly draft = model.required<DecideDraft>();

  protected readonly options = computed(() => answerOptions(this.question()));
  protected readonly asksWords = computed(() => asksWords(this.question(), this.draft()));
  protected readonly wordsLabel = computed(() => this.draft().selected[0] === OWN_ANSWER ? 'Your answer' : 'What should happen next?');
  /** A question of a document or a card shows the field at once (AGT-5555), the others after "Add a comment". */
  protected readonly takesComment = computed(() => ['dossier', 'card'].includes(this.question().kind) || this.draft().comment !== null);
  protected readonly commentLimit = computed(() => commentLimit(this.question()));

  protected choose(option: DecideOption): void {
    const { selected } = this.draft();
    // An answer in own words stands alone, also where several options may be chosen.
    const several = this.question().multiple && option.id !== OWN_ANSWER;
    const others = selected.filter(id => id !== OWN_ANSWER);
    this.change({ selected: !several ? [option.id]
      : others.includes(option.id) ? others.filter(id => id !== option.id) : [...others, option.id] });
  }

  protected change(patch: Partial<DecideDraft>): void {
    if (!this.locked()) this.draft.update(draft => ({ ...draft, ...patch }));
  }
}
