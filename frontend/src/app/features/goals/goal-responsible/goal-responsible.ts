import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import type { ChatParticipant } from 'coding-agent-chat/core';
import { ParticipantAvatarComponent } from 'coding-agent-chat/shared';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { teamMemberLabel } from '../../../domain/goals/goal-labels';
import type { GoalResponsible, GoalView } from '../../../models/project-goals.model';
import { GoalChooseComponent } from '../goal-choose/goal-choose';

/**
 * The one member that answers for a goal (AGT-5559), with the avatar it has in
 * the chat, or the warning that nobody does. The place that shows it writes the
 * word "Responsible" beside it. With a `projectId` the Owner can choose a member.
 */
@Component({
  selector: 'app-goal-responsible',
  imports: [GoalChooseComponent, ParticipantAvatarComponent, StatusIndicatorComponent],
  templateUrl: './goal-responsible.html',
  styleUrl: './goal-responsible.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalResponsibleComponent {
  readonly responsible = input.required<GoalResponsible>();
  readonly showRole = input(false);
  /** The project of the goal; null shows no "Choose". */
  readonly projectId = input<string | null>(null);
  readonly goalKey = input('');
  /** The goal as this page read it; null lets "Choose" read it. */
  readonly goal = input<GoalView | null>(null);
  /** The goal as the server wrote or read it. */
  readonly chosen = output<GoalView>();

  readonly role = computed(() => teamMemberLabel(this.responsible().role ?? ''));
  readonly participant = computed<ChatParticipant | null>(() => {
    const { filled, name, handle, instanceId } = this.responsible();
    if (!filled) return null;
    const label = name || handle || 'Team member';
    return { id: instanceId || handle || label, name: label, kind: instanceId ? 'agent' : 'person' };
  });
}
