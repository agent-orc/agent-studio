import { ChangeDetectionStrategy, Component, computed, effect, input } from '@angular/core';
import { clockText, fitRound, memberSeconds } from '../../models/round-fit';
import { playerHost } from '../../services/player-host';
import { RoundNoticeComponent } from '../round-notice/round-notice';
import { RoundSpeakerComponent } from '../round-speaker/round-speaker';

/** Plays one member of the morning round, as long as in the round of the chosen time. */
@Component({
  selector: 'app-member-player',
  imports: [RoundNoticeComponent, RoundSpeakerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './member-player.html',
  styleUrl: './member-player.scss',
})
export class MemberPlayerComponent {
  /** The project as its API routes name it. */
  readonly project = input.required<string>();
  readonly instanceId = input.required<string>();
  /** Name of the member; the role stands in without one. */
  readonly name = input<string | null>(null);

  protected readonly host = playerHost(this, () => this.project());
  protected readonly names = computed(() => {
    const name = this.name();
    return name ? { [this.instanceId()]: name } : {};
  });
  protected readonly member = computed(() => {
    const read = this.host.read();
    return typeof read === 'object' ? read.members.find(member => member.instanceId === this.instanceId()) ?? null : null;
  });
  protected readonly parts = computed(() => {
    const members = this.host.ready()?.members ?? [];
    return fitRound(members, this.host.player.seconds())[members.findIndex(member => member.instanceId === this.instanceId())] ?? 0;
  });
  protected readonly time = computed(() => {
    const member = this.member();
    return member ? clockText(memberSeconds(member, this.parts())) : '';
  });

  constructor() {
    // A page that goes on to another member keeps this player; the sound is of the one before.
    effect(onCleanup => {
      this.instanceId();
      onCleanup(() => this.host.player.release(this));
    });
  }

  protected toggle(): void {
    const member = this.member();
    if (this.host.playing()) this.host.player.stop();
    else if (member) this.host.player.playMember(this, member, this.parts());
  }
}
