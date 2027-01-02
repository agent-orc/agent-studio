import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { participantColorIndex, participantInitials, type ChatParticipant } from 'coding-agent-chat/core';
import { ParticipantAvatarComponent } from 'coding-agent-chat/shared';

/** The picture of a team member as the chat shows it: the picture of the team file, else the initials. */
@Component({
  selector: 'app-member-picture',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ParticipantAvatarComponent],
  templateUrl: './member-picture.html',
  styleUrl: './member-picture.scss',
})
export class MemberPictureComponent {
  readonly member = input.required<{ memberId: string; name: string; portraitUrl: string | null }>();
  readonly size = input(32);

  protected readonly participant = computed<ChatParticipant>(() => {
    const { memberId, name, portraitUrl } = this.member();
    return { id: memberId, name, kind: 'agent', avatar: { initials: participantInitials(name),
      colorIndex: participantColorIndex(memberId), ...(portraitUrl ? { imageUrl: portraitUrl } : {}) } };
  });
}
