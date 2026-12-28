import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { MemberPlayerComponent, RoundPlayerComponent, RoundPlayerService } from '../../../app/features/round-player';

const NAMES = { 'TMI-1': 'Rowan', 'TMI-2': 'Casey', 'TMI-3': 'Sam', 'TMI-4': 'Jordan', 'TMI-5': 'Riley', 'TMI-6': 'Quinn' };

/** Stands in for the page of AGT-5609: the round, one member, and the progress per member. */
@Component({
  selector: 'mockup-round-player-host',
  imports: [MemberPlayerComponent, RoundPlayerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-player-host.component.html',
  styleUrl: './round-player-host.component.scss',
})
export class RoundPlayerHostComponent {
  protected readonly names = NAMES;
  protected readonly people = Object.entries(NAMES);
  protected readonly progress = inject(RoundPlayerService).progress;
  protected readonly open = signal(true);
}
