import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import type { RoundRoleId } from '../../../../../domain/morning-round/round-roles';
import { NowTickService } from '../../../../../services/now-tick.service';
import { GeminiKeyLinkComponent } from '../../../../secrets';
import type { RoundProject } from '../../models/round-project';
import { teamAsked, teamExcerpt, type AskedMember } from '../../models/round-ask';
import type { RoundDay } from '../../models/round-day';
import type { Part, RoundStop } from '../../models/round-seat';
import { dayText } from '../../models/round-text';
import { RoundAskComponent } from '../round-ask/round-ask';
import { RoundBoardComponent } from '../round-board/round-board';

/** The role that answers a question to the whole team. */
const CHIEF: RoundRoleId = 'chief-of-staff';

/** The first page: where the project stands, through the tiles of the six members, and a question to all of them. */
@Component({
  selector: 'app-round-start',
  imports: [GeminiKeyLinkComponent, RoundAskComponent, RoundBoardComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-start.html',
  styleUrl: './round-start.scss',
})
export class RoundStartComponent {
  private readonly now = inject(NowTickService).now;

  readonly stops = input.required<readonly RoundStop[]>();
  readonly project = input.required<RoundProject>();

  protected readonly today = computed(() => dayText(new Date(this.now()), new Date(this.now())));
  /** Who answers for the team; null while the team is not read. */
  protected readonly chief = computed<AskedMember | null>(() => {
    const member = this.stops().find(stop => stop.seat.role.id === CHIEF)?.seat.member;
    return member?.state === 'ready' ? teamAsked(member.value) : null;
  }, { equal: (a, b) => a?.id === b?.id && a?.name === b?.name });

  protected excerpt(day: Part<RoundDay | null>): string | null {
    return teamExcerpt(day, this.stops().map(stop => stop.seat), new Date(this.now()));
  }
}
