import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/**
 * The frame of a workspace-wide view (AGT-5116): Goals, Insights, Wiki and
 * Progress & Story with All projects chosen. A title, a meta line naming the
 * projects read, the filters on the right, and the view's content below.
 *
 *   <app-workspace-view title="Goals" testid="workspace-goals">
 *     <ng-container meta>12 goals in 3 projects</ng-container>
 *     <app-filter-select controls ... />
 *     ...content
 *   </app-workspace-view>
 */
@Component({
  selector: 'app-workspace-view',
  host: { '[attr.title]': 'null' },
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-view.component.html',
  styleUrl: './workspace-view.component.scss',
})
export class WorkspaceViewComponent {
  readonly title = input.required<string>();
  readonly testid = input.required<string>();
}
