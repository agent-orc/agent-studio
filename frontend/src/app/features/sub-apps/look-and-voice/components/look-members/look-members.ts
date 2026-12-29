import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { LookService } from '../../services/look.service';

/** The members of the team side by side; the chosen one is open in the two cards below. */
@Component({
  selector: 'app-look-members',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-members.html',
  styleUrl: './look-members.scss',
})
export class LookMembersComponent {
  private readonly look = inject(LookService);

  readonly chosen = input.required<string>();
  readonly memberChosen = output<string>();

  protected readonly members = computed(() => {
    const draft = this.look.draft();
    return draft ? this.look.members().map(member => ({ ...member, image: this.look.image(draft.members[member.id].pictures[draft.set]) })) : [];
  });
}
