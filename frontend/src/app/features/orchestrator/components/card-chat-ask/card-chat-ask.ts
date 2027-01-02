import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { ParticipantAvatarComponent } from 'coding-agent-chat/shared';
import type { ChatParticipant } from 'coding-agent-chat/core';
import { MenuComponent } from '@studio/ui/components/menu/menu.component';
import type { MenuItem, MenuItemClickEvent } from '@studio/ui/components/menu/menu.types';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { CardChatView } from '../../../../models/card-focus.model';
import { AGENT_RECIPIENT, type CardMember } from '../../card-recipient';

const STUDIO = 'studio-chat';

/**
 * AGT-5860: what stands above the text field beside a card page: suggested
 * questions, who answers, and what the question is about.
 */
@Component({
  selector: 'app-card-chat-ask',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, MenuComponent, ParticipantAvatarComponent, StudioIconComponent],
  templateUrl: './card-chat-ask.html',
  styleUrl: './card-chat-ask.scss',
})
export class CardChatAskComponent {
  readonly card = input.required<CardChatView>();
  /** Questions of the tab that nobody asked yet. */
  readonly questions = input.required<readonly string[]>();
  /** Null: the Studio chat answers. */
  readonly recipient = input.required<ChatParticipant | null>();
  readonly members = input.required<readonly CardMember[]>();
  /** Why the member named in the text does not answer. */
  readonly warning = input<string | null>(null);
  readonly disabled = input(false);

  /** Instance id of a member, the Agent's id, or null for the Studio chat. */
  readonly recipientChosen = output<string | null>();
  readonly wholeCard = output<void>();
  readonly ask = output<string>();

  readonly listOpen = signal(false);
  readonly name = computed(() => this.recipient()?.name ?? 'Studio');
  readonly role = computed(() => {
    const recipient = this.recipient();
    // Studio's own choice carries the role name of the team; the list knows the name used here.
    return recipient ? this.members().find(member => member.participant.id === recipient.id)?.participant.role ?? recipient.role : 'Answers for the team';
  });
  readonly list = computed<readonly MenuItem[]>(() => {
    const chosen = this.recipient()?.id ?? STUDIO;
    const row = (id: string, name: string, role?: string): MenuItem =>
      ({ kind: 'row', id, label: role ? `${name}, ${role}` : name, active: id === chosen });
    const members = this.members().map(({ participant }) => row(participant.id, participant.name, participant.role));
    return [
      ...(members.length ? members : [row(STUDIO, 'Studio', 'Answers for the team')]),
      { kind: 'separator' },
      row(AGENT_RECIPIENT.id, AGENT_RECIPIENT.name, AGENT_RECIPIENT.role),
    ];
  });

  choose(event: MenuItemClickEvent): void {
    this.recipientChosen.emit(event.id === STUDIO ? null : event.id);
  }
}
