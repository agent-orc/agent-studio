import { ChangeDetectionStrategy, Component, computed, inject, output } from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { PICTURE_SETS } from '../../../../../domain/team/team-presentation';
import { firstPicture, type Picture } from '../../models/member-picture-choice';
import { LookService } from '../../services/look.service';

/** The chosen set for every role of the catalogue: the picture of the member that holds it, else the one a new member would start with. */
@Component({
  selector: 'app-look-roles',
  imports: [DialogComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-roles.html',
  styleUrl: './look-roles.scss',
})
export class LookRolesComponent {
  private readonly look = inject(LookService);

  readonly closeRequest = output<void>();

  protected readonly title = computed(() => `All roles in the set ${PICTURE_SETS.find(set => set.id === this.look.draft()?.set)?.label ?? ''}`);
  protected readonly roles = computed(() => {
    const draft = this.look.draft()!;
    const members = this.look.members();
    const taken: Picture[] = members.map(member => draft.members[member.id].pictures[draft.set]);
    return this.look.roles().map((role, index) => {
      const holder = members.find(member => member.roleId === role.id);
      const picture = holder ? draft.members[holder.id].pictures[draft.set]
        : firstPicture(draft.set, { id: role.id, roleId: role.id, place: members.length + index }, taken, this.look.peopleModule());
      if (!holder) taken.push(picture);
      return { ...role, holder: holder?.name ?? null, image: this.look.image(picture) };
    });
  });
}
