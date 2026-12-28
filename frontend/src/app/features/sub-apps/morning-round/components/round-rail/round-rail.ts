import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { notStaffed, ready, seatLabel, type RoundSeat, type RoundStop } from '../../models/round-seat';

/** The navigation of the round: in the bar of the frame, on the phone the bar at the bottom. */
@Component({
  selector: 'app-round-rail',
  imports: [StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-rail.html',
  styleUrl: './round-rail.scss',
})
export class RoundRailComponent {
  readonly start = input.required<{ readonly href: string; readonly current: boolean }>();
  readonly stops = input.required<readonly RoundStop[]>();

  protected readonly portraitOf = portraitOf;
  protected readonly notStaffed = notStaffed;
  protected readonly seatLabel = seatLabel;

  protected word(seat: RoundSeat): string {
    return ready(seat.member)?.name ?? seat.role.short;
  }
}
