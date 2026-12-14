import { ChangeDetectionStrategy, Component, computed, input, linkedSignal, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { initialSelection, type ConceptBlock } from '../concept-review.model';

/**
 * One open workbench decision of a concept card (AGT-5018): its question, options,
 * recommendation and reason. Deciding writes the choice through the workbench
 * prepare and confirm routes; the block then shows who decided and the choice.
 */
@Component({
  selector: 'app-concept-decision-block',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './concept-decision-block.component.html',
  styleUrl: './concept-decision-block.component.scss',
})
export class ConceptDecisionBlockComponent {
  readonly block = input.required<ConceptBlock>();
  readonly position = input.required<number>();
  readonly total = input.required<number>();
  /** True while this block's decision is being written. */
  readonly busy = input(false);
  /** True when the card cannot take a decision, for example outside Human review. */
  readonly locked = input(false);
  readonly decide = output<string[]>();

  readonly selection = linkedSignal(() => initialSelection(this.block()));
  readonly multi = computed(() => this.block().kind === 'multi');
  readonly chosenLabels = computed(() => {
    const decision = this.block().decision;
    return decision ? this.block().options.filter(option => decision.optionIds.includes(option.id))
      .map(option => option.label).join(', ') : '';
  });
  readonly changed = computed(() => {
    const decided = this.block().decision?.optionIds ?? [];
    const picked = this.selection();
    return decided.length !== picked.length || picked.some(id => !decided.includes(id));
  });
  readonly canDecide = computed(() => !this.busy() && !this.locked() && this.selection().length > 0 && this.changed());

  toggle(optionId: string, checked: boolean): void {
    if (!this.multi()) {
      this.selection.set([optionId]);
      return;
    }
    this.selection.update(current => checked
      ? [...current.filter(id => id !== optionId), optionId]
      : current.filter(id => id !== optionId));
  }

  submit(): void {
    if (this.canDecide()) this.decide.emit([...this.selection()]);
  }
}
