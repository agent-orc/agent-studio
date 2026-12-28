import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { speakerRole } from '../../models/round-speech';
import { loudnessAt, spokenWords, wordAt } from '../../models/spoken-words';
import { RoundPlayerService } from '../../services/round-player.service';

/** Who speaks: picture, name, role and the text with the spoken word marked. */
@Component({
  selector: 'app-round-speaker',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-speaker.html',
  styleUrl: './round-speaker.scss',
})
export class RoundSpeakerComponent {
  readonly names = input.required<Readonly<Record<string, string>>>();
  /** Pictures of the members by instance id; the drawing of the role stands in without one. */
  readonly portraits = input<Readonly<Record<string, string>>>({});

  protected readonly player = inject(RoundPlayerService);
  private readonly member = computed(() => this.player.speaker()?.member ?? null);
  private readonly part = computed(() => this.player.speaker()?.part ?? 0);
  protected readonly role = computed(() => speakerRole(this.member()?.roleId ?? ''));
  protected readonly name = computed(() => this.names()[this.member()?.instanceId ?? ''] ?? this.role().title);
  protected readonly portrait = computed(() => {
    const own = this.portraits()[this.member()?.instanceId ?? ''];
    return own && own !== this.missing() ? own : this.role().portrait;
  });
  /** A picture that could not be loaded. */
  protected readonly missing = signal<string | null>(null);
  /** The parts spoken before this one. */
  protected readonly earlier = computed(() => this.member()?.parts.slice(0, this.part()) ?? []);
  protected readonly words = computed(() => spokenWords(this.member()?.parts[this.part()].text ?? ''));
  protected readonly marked = computed(() => {
    const speaker = this.player.speaker();
    return speaker && !speaker.ended ? wordAt(this.words(), speaker.place) : -1;
  });
  protected readonly loudness = computed(() => {
    const speaker = this.player.speaker();
    return speaker?.speaking ? loudnessAt(speaker.member.parts[speaker.part].levels, speaker.place) : 0;
  });
}
