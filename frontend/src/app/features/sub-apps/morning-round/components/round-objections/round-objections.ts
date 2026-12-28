import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import type { RoundPageObjection, SourceContext } from '../../models/round-page';
import { ROUND_ROLES } from '../../models/round-role';
import { seatLabel, type RoundStop } from '../../models/round-seat';
import { RoundTextMarksComponent } from '../round-text-marks/round-text-marks';

/** What colleagues object to in the text of a member, each with its sources (AGT-5547). */
@Component({
  selector: 'app-round-objections',
  imports: [RoundTextMarksComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-objections.html',
  styleUrl: './round-objections.scss',
})
export class RoundObjectionsComponent {
  readonly objections = input.required<readonly RoundPageObjection[]>();
  /** All members of the round; they give the authors their names. */
  readonly stops = input.required<readonly RoundStop[]>();
  readonly context = input.required<SourceContext>();

  protected readonly rows = computed(() => this.objections().flatMap(objection => {
    const role = ROUND_ROLES.find(row => row.id === objection.roleId);
    const seat = this.stops().find(stop => stop.seat.role.id === objection.roleId)?.seat;
    return role && seat ? [{ ...objection, author: seatLabel(seat), portrait: portraitOf(role) }] : [];
  }));
}
