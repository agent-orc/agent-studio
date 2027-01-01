import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { STEP_SECONDS, clockText, fitRound, planSeconds, spokenTime, timeRange } from '../../models/round-fit';
import { playerHost } from '../../services/player-host';
import { RoundNoticeComponent } from '../round-notice/round-notice';
import { RoundSpeakerComponent } from '../round-speaker/round-speaker';

/** Plays the whole morning round of a project in the time the person has. */
@Component({
  selector: 'app-round-player',
  imports: [RoundNoticeComponent, RoundSpeakerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-player.html',
  styleUrl: './round-player.scss',
})
export class RoundPlayerComponent {
  /** The project as its API routes name it. */
  readonly project = input.required<string>();
  /** Names of the members by instance id; without one the role stands in. */
  readonly names = input<Readonly<Record<string, string>>>({});
  /** Pictures of the members by instance id; without one the drawing of the role stands in. */
  readonly portraits = input<Readonly<Record<string, string>>>({});

  protected readonly host = playerHost(this, () => this.project());
  protected readonly members = computed(() => {
    const read = this.host.read();
    return typeof read === 'object' ? read.members : [];
  });
  protected readonly range = computed(() => timeRange(this.members()));
  /** The remembered time, within what this round can be. */
  protected readonly chosen = computed(() => Math.min(this.range().max, Math.max(this.range().min, this.host.player.seconds())));
  protected readonly total = computed(() => planSeconds(this.members(), fitRound(this.members(), this.host.player.seconds())));
  protected readonly clock = computed(() => this.host.playing() ? this.host.player.clock() : null);
  protected readonly step = STEP_SECONDS;
  protected readonly clockText = clockText;
  protected readonly spokenTime = spokenTime;

  protected toggle(): void {
    if (this.host.playing()) this.host.player.stop();
    else this.host.player.playRound(this, this.members());
  }

  protected next(): void {
    if (this.host.playing()) this.host.player.next();
  }

  protected choose(event: Event): void {
    this.host.player.setSeconds((event.target as HTMLInputElement).valueAsNumber);
  }
}
