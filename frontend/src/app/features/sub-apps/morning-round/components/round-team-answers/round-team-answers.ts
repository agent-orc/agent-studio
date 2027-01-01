import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import type { TeamQuestion, TeamQuestionCommand } from '../../../../../services/task.service';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { ROUND_ROLES } from '../../models/round-role';
import type { SourceContext } from '../../models/round-page';
import { RoundTextMarksComponent } from '../round-text-marks/round-text-marks';

@Component({
  selector: 'app-round-team-answers',
  imports: [MarkdownViewComponent, PendingButtonDirective, StatusIndicatorComponent, RoundTextMarksComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-team-answers.html',
  styleUrl: './round-team-answers.scss',
})
export class RoundTeamAnswersComponent {
  readonly question = input.required<TeamQuestion>();
  readonly context = input.required<SourceContext>();
  readonly pending = input.required<TeamQuestionCommand | null>();
  readonly changeQuestion = output<Extract<TeamQuestionCommand, { questionId: string }>>();

  protected readonly stopping = computed(() => {
    const command = this.pending();
    return !!command && 'stop' in command;
  });
  protected readonly adding = computed(() => {
    const command = this.pending();
    return command && 'askInstanceId' in command ? command.askInstanceId : null;
  });

  protected readonly rows = computed(() => {
    const answers = this.question().answers;
    const next = answers.find(answer => answer.status === 'waiting');
    const context = this.context();
    return answers.map(answer => ({
      ...answer, next: answer === next, name: answer.member?.name ?? 'Studio chat',
      portrait: answer.member?.portraitUrl ?? this.rolePicture(answer.member?.role),
      sources: { ...context, memberId: answer.member?.instanceId ?? '' },
    }));
  });

  private rolePicture(title?: string): string | null {
    const role = ROUND_ROLES.find(item => item.title === title);
    return role ? portraitOf(role) : null;
  }
}
