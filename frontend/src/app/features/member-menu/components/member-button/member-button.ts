import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import type { MemberRef } from '../../models/member-place';
import { MemberMenuComponent } from '../member-menu/member-menu';

/** The name or the picture of a member, inside the text of any page: a click opens the menu of the member. */
@Component({
  selector: 'app-member-button',
  imports: [MemberMenuComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './member-button.html',
  styleUrl: './member-button.scss',
})
export class MemberButtonComponent {
  readonly id = input.required<string>();
  readonly name = input.required<string>();
  readonly workspaceId = input<string | null | undefined>(null);
  /** Id or name of the project the page is about. */
  readonly project = input<string | null | undefined>(null);
  /** The button is the picture beside the name; the name is the one the keyboard reaches. */
  readonly picture = input(false);

  protected readonly open = signal(false);
  protected readonly member = computed<MemberRef>(() => ({ id: this.id(), name: this.name(), workspaceId: this.workspaceId(), project: this.project() }));
}
