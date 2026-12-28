import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { presentationChanges } from '../member-presentation.model';

/** AGT-5580: the old and the new values of a change a member proposes for its own look and voice. */
@Component({
  selector: 'app-member-presentation-changes',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './member-presentation-changes.component.html',
  styleUrl: './member-presentation-changes.component.scss',
})
export class MemberPresentationChangesComponent {
  /** The arguments of the proposal as the server stored them. */
  readonly args = input.required<unknown>();
  protected readonly changes = computed(() => presentationChanges(this.args()));
}
