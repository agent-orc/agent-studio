import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import type { ConceptComment } from '../concept-review.model';

/**
 * UI-1 (UI-D3): review comments in the decision rail instead of a flattened
 * copy of the report. Each comment may name a section heading of the report;
 * the owner sends all of them as one follow-up round.
 */
@Component({
  selector: 'app-concept-comment-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PendingButtonDirective],
  templateUrl: './concept-comment-panel.html',
  styleUrl: './concept-comment-panel.scss',
})
export class ConceptCommentPanelComponent {
  readonly sections = input.required<readonly string[]>();
  readonly comments = input.required<readonly ConceptComment[]>();
  /** True when no comment can be added or sent, for example outside Human review. */
  readonly locked = input(false);
  readonly sending = input(false);
  readonly add = output<{ section: string | null; text: string }>();
  readonly remove = output<number>();
  readonly send = output<void>();

  readonly section = signal('');
  readonly text = signal('');
  readonly canAdd = computed(() => !this.locked() && this.text().trim().length > 0);
  readonly canSend = computed(() => !this.locked() && !this.sending() && this.comments().length > 0);
  readonly sendLabel = computed(() => {
    const count = this.comments().length;
    return `Send ${count} ${count === 1 ? 'comment' : 'comments'} as follow-up round`;
  });

  pickSection(event: Event): void {
    this.section.set((event.target as HTMLSelectElement).value);
  }

  write(event: Event): void {
    this.text.set((event.target as HTMLTextAreaElement).value);
  }

  submit(event: Event): void {
    event.preventDefault();
    if (!this.canAdd()) return;
    this.add.emit({ section: this.section() || null, text: this.text().trim() });
    this.text.set('');
  }
}
