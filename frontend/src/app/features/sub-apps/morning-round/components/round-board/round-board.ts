import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { NowTickService } from '../../../../../services/now-tick.service';
import { DecideListService } from '../../../../decide';
import { finishedMembers, objectionNote, writtenAt } from '../../models/round-day';
import { roundHref } from '../../models/round-project';
import { isRoundQuestion, roleOfQuestion } from '../../models/round-question';
import { deadlineText, shortMoment } from '../../models/round-text';
import { roundTile } from '../../models/round-tile';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundBoardService } from '../../services/round-board.service';
import { RoundRunComponent } from '../round-run/round-run';
import { RoundTileComponent } from '../round-tile/round-tile';

/**
 * The round of the day as six tiles, on the overview of a project and on the
 * start page of the sub-app. The page around it provides the services of the
 * round and names the project.
 */
@Component({
  selector: 'app-round-board',
  imports: [RoundRunComponent, RoundTileComponent],
  providers: [RoundBoardService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-board.html',
  styleUrl: './round-board.scss',
})
export class RoundBoardComponent {
  protected readonly round = inject(MorningRoundService);
  protected readonly board = inject(RoundBoardService);
  private readonly questions = inject(DecideListService);
  private readonly now = inject(NowTickService).now;

  protected readonly tiles = computed(() => {
    const project = this.round.project();
    const [day, run, board, now] = [this.board.day(), this.board.run(), this.board.board(), new Date(this.now())];
    return project ? this.round.seats().map(seat => ({
      tile: roundTile(seat, { day, run, board, now, deadline: this.deadlineOf(seat.role.id, now) }),
      href: roundHref(project, seat.role.id),
    })) : [];
  });
  protected readonly setupHref = computed(() => {
    const project = this.round.project();
    return project && roundHref(project, 'setup');
  });
  protected readonly incomplete = computed(() => this.round.incomplete() || this.board.incomplete());
  /** When the round was written and when it runs next. */
  protected readonly times = computed(() => {
    const now = new Date(this.now());
    const [day, run, settings] = [this.board.day(), this.board.run(), this.board.settings()];
    if (run && finishedMembers(run) === run.members.length) return 'Written, the members read each other';
    if (run) return `Writing, ${finishedMembers(run)} of ${run.members.length} done`;
    const written = day && writtenAt(day);
    const next = settings?.enabled && settings.nextRunUtc ? shortMoment(new Date(settings.nextRunUtc), now).replace(/^Today/, 'today') : null;
    return [
      written ? shortMoment(written, now) : day ? 'No round yet' : null,
      next ? `next ${next}` : settings && !settings.enabled ? 'schedule off' : null,
    ].filter(Boolean).join(' · ');
  });

  protected readonly objections = computed(() => this.board.run() ? null : objectionNote(this.board.day(), new Date(this.now())));

  protected retry(): void {
    this.round.retry();
    this.board.retry();
  }

  /** The earliest date among the open questions on the page of a role. */
  private deadlineOf(roleId: string, now: Date): string | null {
    const project = this.round.project()!;
    const [first] = this.questions.items()
      .flatMap(item => item.dueAt && isRoundQuestion(item, project) && roleOfQuestion(item) === roleId ? [item.dueAt] : [])
      .sort((a, b) => Date.parse(a) - Date.parse(b));
    return first ? deadlineText(first, now) : null;
  }
}
