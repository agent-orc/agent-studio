import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { CredentialAlertsComponent } from '../../../credentials/credential-alerts/credential-alerts.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';

/**
 * The studio view bar's action strip: document history and board actions.
 * The open task's run badge, lane pager, lane choice and triage cluster moved
 * into the Increment 3 task header (`app-task-header`, AGT-5021).
 *
 * AGT-2819: this was 168 lines of markup inlined in `app.html`, which made the
 * shell's template the single largest template in the application and left the
 * strip unreachable by any test that did not mount the whole app. It stays
 * presentational: it renders the actions and reports what the user pressed.
 */
@Component({
  selector: 'app-studio-tab-actions',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CredentialAlertsComponent, TooltipDirective, StudioIconComponent, CountBadgeComponent],
  templateUrl: './studio-tab-actions.component.html',
  styleUrl: './studio-tab-actions.component.scss',
})
export class StudioTabActionsComponent {
  /** Renders the back/forward pair for tabs that keep a document history. */
  readonly documentHistoryVisible = input.required<boolean>();
  readonly canNavigateBack = input.required<boolean>();
  readonly canNavigateForward = input.required<boolean>();
  readonly documentHistoryLength = input.required<number>();

  /** Board tab actions. */
  readonly boardActionsVisible = input.required<boolean>();
  readonly groupByDossier = input.required<boolean>();
  /** The board filter panel (formerly the activity-bar Filters panel) and its active filter count. */
  readonly boardQuery = input('');
  readonly boardQueryChange = output<string>();
  readonly filtersOpen = input(false);
  readonly filterCount = input(0);

  /** Blocks every mutating action while an update is in flight. */
  readonly mutationsBlocked = input.required<boolean>();

  readonly navigateDocumentHistory = output<1 | -1>();
  readonly toggleGroupByDossier = output<void>();
  readonly toggleFilters = output<void>();
  readonly addTask = output<void>();
}
