import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { DecisionTarget } from '../../hover-inspector.model';
import { HoverInspectorDirective } from '../../hover-inspector.directive';
import { decisionKeysIn } from '../../decision-breakdown.util';

/**
 * Decision record keys named in a text, such as a card brief, as links that
 * open the decision popover on hover or focus (AGT-5028). Renders nothing
 * when the text names no key.
 */
@Component({
  selector: 'app-decision-key-chips',
  standalone: true,
  imports: [HoverInspectorDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decision-key-chips.component.html',
  styleUrl: './decision-key-chips.component.scss',
})
export class DecisionKeyChipsComponent {
  /** Text to scan for keys matching `DEC-<scope>-<number>`. */
  readonly text = input<string | null | undefined>(null);
  readonly label = input('Decisions');

  readonly targets = computed<DecisionTarget[]>(() =>
    decisionKeysIn(this.text()).map(id => ({ kind: 'decision', id })));
}
