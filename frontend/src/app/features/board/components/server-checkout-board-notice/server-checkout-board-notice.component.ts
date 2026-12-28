import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { projectRepositoryUrl } from '../../../../models/project-basics.model';
import { ServerCheckoutStore } from '../../../server-checkout';
import { BoardFiltersService } from '../../state/board-filters.service';

const COLLAPSED_LINES = 3;

/**
 * Above the board: one notice about missing server checkouts, with one line
 * for each project the board shows (AGT-3809, AGT-5531).
 */
@Component({
  selector: 'app-server-checkout-board-notice',
  standalone: true,
  imports: [StatusIndicatorComponent, PendingButtonDirective, DisclosureMarkerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './server-checkout-board-notice.component.html',
  styleUrl: './server-checkout-board-notice.component.scss',
})
export class ServerCheckoutBoardNoticeComponent {
  private readonly store = inject(ServerCheckoutStore);
  private readonly filters = inject(BoardFiltersService);
  /** The project-scoped board's project name; null for the all-projects board. */
  readonly projectScope = input<string | null>(null);

  protected readonly collapsedLines = COLLAPSED_LINES;
  protected readonly expanded = signal(false);

  protected readonly lines = computed(() => {
    const scope = this.projectScope();
    const shown = scope ? [scope] : this.filters.shownProjects();
    const names = shown && new Set([...shown].map(name => name.toLowerCase()));
    return this.store.noticeProjects()
      .filter(project => !names || names.has(project.displayName.toLowerCase()))
      .flatMap(project => {
        const view = this.store.viewFor(project);
        return view ? [{ id: project.id, name: project.displayName, view,
          secondary: view.state === 'missing' ? projectRepositoryUrl(project) : view.detail }] : [];
      });
  });

  protected readonly headline = computed(() => {
    const open = this.lines().filter(line => line.view.state !== 'ready').length;
    if (!open) return 'Server checkouts created';
    return open === 1
      ? '1 project has no server checkout, so its cards cannot integrate'
      : `${open} projects have no server checkout, so their cards cannot integrate`;
  });

  /** The shared tone of all lines; mixed states keep the warning. */
  protected readonly tone = computed(() => {
    const tones = new Set(this.lines().map(line => line.view.tone));
    return tones.size === 1 ? [...tones][0] : 'warning';
  });

  protected create(projectId: string): void {
    this.store.start(projectId);
  }
}
