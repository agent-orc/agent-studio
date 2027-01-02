import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MemberPictureComponent } from '../../../../../components/member-picture/member-picture';
import { taskPanePath } from '../../../../../core/navigation/task-detail-pane';
import type { TaskInfo } from '../../../../../models/task.model';
import type { CardTeamView } from '../../../../../models/card-team.model';
import { taskUrlKey } from '../../../state/task-url';
import { statementText } from '../card-team-text';

/** The statements of the team in one line each, on Overview (AGT-5870). */
@Component({
  selector: 'app-team-says',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MemberPictureComponent, StatusIndicatorComponent],
  templateUrl: './team-says.html',
  styleUrl: './team-says.scss',
})
export class TeamSaysComponent {
  readonly info = input.required<TaskInfo>();
  readonly team = input.required<CardTeamView>();
  readonly openTeam = output<void>();

  protected readonly state = statementText;
  protected readonly href = computed(() => `#${taskPanePath(taskUrlKey(this.info()) ?? this.info().id, 'team')}`);
  protected readonly recommendation = computed(() => {
    const given = this.team().recommendation;
    return given && `${given.name} recommends: ${given.choice === 'accept' ? 'Accept' : 'Send back'}`;
  });

  /** A plain click stays on the page; with a modifier the browser opens the address. */
  protected open(event: MouseEvent): void {
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    this.openTeam.emit();
  }
}
