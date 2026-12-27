import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import type { ReadingQuestion } from '../../models/reading-questions';

/** The open questions of a document as cards with choices (AGT-5396). A choice is only sent by the reader's button. */
@Component({
  selector: 'app-read-questions',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './read-questions.html',
  styleUrl: './read-questions.scss',
})
export class ReadQuestionsComponent {
  readonly questions = input.required<readonly ReadingQuestion[]>();
  readonly locked = input(false);
  readonly picked = output<{ questionId: string; optionIds: string[] }>();

  protected choose(question: ReadingQuestion, optionId: string): void {
    const chosen = question.choice.includes(optionId);
    const optionIds = !question.several ? [optionId]
      : chosen ? question.choice.filter(id => id !== optionId) : [...question.choice, optionId];
    this.picked.emit({ questionId: question.id, optionIds });
  }
}
