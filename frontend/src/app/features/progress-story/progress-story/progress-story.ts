import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import {
  MILESTONE_FILTERS, chaptersOf, dayTitle, formatCost, formatCount, formatTokens, modelsLabel, type MilestoneFilter,
} from '../models/milestone';
import { MilestoneDigestStore } from '../state/milestone-digest.store';
import { ProgressDigestHeaderComponent } from '../progress-digest-header/progress-digest-header';
import { MilestoneCardComponent } from '../milestone-card/milestone-card';

/**
 * Progress & Story (AGT-5026, owner decision E7): the milestone digest of the
 * project chosen in the header picker, built like the Increment 2 update
 * (docs/design/prototype-inc2/evolution-story.js, route `#progress`) with
 * data from the milestone API (AGT-5024). The header sums the project, the
 * filters go to the API, and the milestones sit in day chapters, newest first.
 * With All projects it shows the digest of every project in the header
 * workspace (AGT-5116); the shell projects its Project filter into the header
 * (`[progressFilter]`), which switches to one project and back.
 */
@Component({
  selector: 'app-progress-story',
  imports: [MilestoneCardComponent, ProgressDigestHeaderComponent, SegmentedControlComponent],
  templateUrl: './progress-story.html',
  styleUrl: './progress-story.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProgressStoryComponent {
  /** Owner and operator sessions; the item is not in the sidebar of other sessions. */
  readonly allowed = input(true);
  /** The header workspace the workspace-wide digest covers. */
  readonly scopeLabel = input('all workspaces');
  protected readonly store = inject(MilestoneDigestStore);

  protected readonly chapters = computed(() => {
    const list = this.store.list();
    return list ? chaptersOf(list) : [];
  });
  protected readonly listed = computed(() => this.store.list()?.milestones.length ?? 0);
  protected readonly filters = computed<readonly SegmentedOption<MilestoneFilter>[]>(() => MILESTONE_FILTERS.map(filter => ({
    value: filter.value,
    label: filter.value === 'unread' ? `${filter.label} (${this.store.unreadCount()})` : filter.label,
    testid: `progress-filter-${filter.value}`,
  })));
  protected readonly now = Date.now();
  protected readonly dayTitle = dayTitle;
  protected readonly count = formatCount;
  protected readonly tokens = formatTokens;
  protected readonly cost = formatCost;
  protected readonly models = modelsLabel;

  constructor() {
    // Opening the view reads the digest again, so a milestone proposed meanwhile shows.
    this.store.reload();
  }

  protected setFilter(filter: MilestoneFilter): void {
    this.store.setFilter(filter);
  }
}
