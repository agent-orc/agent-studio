import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { dispatchRoute } from '../dispatch-review/dispatch-review.model';
import { goalsRoute } from '../goals-view/goals.model';

@Component({
  selector: 'app-team-scope-navigation',
  templateUrl: './team-scope-navigation.html',
  styleUrl: './team-scope-navigation.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamScopeNavigationComponent {
  readonly projects = input.required<RegistryWorkspaceListItem['projects']>();
  readonly editAllowed = input(false);
  readonly openView = output<string>();
  protected readonly dispatchRoute = dispatchRoute;
  protected readonly goalsRoute = goalsRoute;
}
