import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { notStaffed, ready, seatLabel, type RoundSeat, type RoundStop } from '../../models/round-seat';
import { counted } from '../../models/round-text';

interface PageStop { readonly href: string; readonly current: boolean }

/** The navigation of the round: in the bar of the frame, on the phone the bar at the bottom. */
@Component({
  selector: 'app-round-rail',
  imports: [CountBadgeComponent, StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-rail.html',
  styleUrl: './round-rail.scss',
})
export class RoundRailComponent {
  readonly start = input.required<PageStop>();
  readonly stops = input.required<readonly RoundStop[]>();
  readonly minutes = input.required<PageStop>();

  protected readonly portraitOf = portraitOf;
  protected readonly notStaffed = notStaffed;

  /** The name also says the number at the portrait. */
  protected label({ seat, open }: RoundStop): string {
    return open ? `${seatLabel(seat)}, ${counted(open, 'open question', 'open questions')}` : seatLabel(seat);
  }

  protected word(seat: RoundSeat): string {
    return ready(seat.member)?.name ?? seat.role.short;
  }
}
