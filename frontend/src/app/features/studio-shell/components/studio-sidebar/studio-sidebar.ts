import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';

import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { StudioNavIconComponent } from '../studio-nav-icon/studio-nav-icon';
import { visibleNavGroups, type StudioNavItemId } from '../../studio-nav.model';

/** A sidebar count. `acute` takes the danger tint and is set only for a nonzero count that needs action (R4). */
export interface StudioNavCount { value: number; acute: boolean; }

/**
 * Increment 3 sidebar: the groups Work, Context, Run and Administration
 * (AGT-5019). 212 px wide, or the 56 px icon rail when collapsed. The shell
 * owns what an item opens; this component only names the active item.
 */
@Component({
  selector: 'app-studio-sidebar',
  standalone: true,
  imports: [AppTooltipDirective, CountBadgeComponent, StudioNavIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './studio-sidebar.html',
  styleUrl: './studio-sidebar.scss',
})
export class StudioSidebarComponent {
  /** Owner and operator sessions see every item; product and approver sessions see Work and Context only. */
  readonly operator = input(true);
  /** Lists the Workspaces page, for a header too narrow to show the workspace name (AGT-5561). */
  readonly workspaces = input(false);
  readonly groups = computed(() => visibleNavGroups(this.operator(), this.workspaces()));
  readonly activeItem = input<StudioNavItemId | null>(null);
  readonly collapsed = input(false);
  readonly counts = input<Partial<Record<StudioNavItemId, StudioNavCount>>>({});
  readonly itemSelect = output<StudioNavItemId>();
  readonly collapsedChange = output<boolean>();
  readonly linkOpened = output<void>();
}
