import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { ProjectBriefService } from '../../../services/project-brief.service';
import { ProjectGoalTitlesService, type ProjectGoalTitles } from '../../../services/project-goal-titles.service';
import { age } from '../../now/models/now-text';

/** The open goals of one project; each leads to its page. */
@Component({
  selector: 'app-project-goals',
  imports: [MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-goals.html',
  host: { class: 'm-parts' },
})
export class ProjectGoalsComponent {
  readonly project = input.required<string>();

  private readonly titles = inject(ProjectGoalTitlesService);
  private readonly clock = inject(ProjectBriefService).clock;
  private readonly connection = inject(MobileConnectionService);
  /** Undefined while they load, null when they could not be read. */
  protected readonly answer = signal<ProjectGoalTitles | null | undefined>(undefined);
  protected readonly copyAge = computed(() => {
    const at = this.answer()?.copyAt ?? null;
    return at === null ? null : age(Math.max(0, this.clock() - at));
  });
  /** Counts the reads, so a late answer for an earlier project is dropped. */
  private reads = 0;

  constructor() {
    effect(() => {
      this.project();
      untracked(() => {
        this.answer.set(undefined);
        void this.load();
      });
    });
    this.connection.onReturn(() => void this.load());
  }

  protected async load(): Promise<void> {
    const read = ++this.reads;
    const answer = await this.titles.read(this.project());
    if (read === this.reads) this.answer.set(answer);
  }
}
