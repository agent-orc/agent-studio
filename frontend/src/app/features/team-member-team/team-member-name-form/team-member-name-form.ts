import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';

@Component({
  selector: 'app-team-member-name-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-member-name-form.html',
  styleUrl: './team-member-name-form.scss',
})
export class TeamMemberNameFormComponent {
  readonly name = input.required<string>();
  readonly busy = input(false);
  readonly renamed = output<string>();
}
