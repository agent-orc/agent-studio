import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { LookMember } from '../../models/look-draft';
import { VOICE_GROUPS, soundOf, suggestedVoices } from '../../models/voices';
import { LookSound } from '../../services/look-sound';
import { LookService } from '../../services/look.service';

/** The voice of a member: three suggestions, then all voices of Google in their groups. Each can be heard on its own. */
@Component({
  selector: 'app-look-voices',
  imports: [DisclosureMarkerComponent, NgTemplateOutlet],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-voices.html',
  styleUrl: './look-voices.scss',
})
export class LookVoicesComponent {
  private readonly look = inject(LookService);
  protected readonly sound = inject(LookSound);

  readonly member = input.required<LookMember>();

  protected readonly open = signal(false);
  protected readonly chosen = computed(() => this.look.draft()!.members[this.member().id].speech.voice);
  /** Names of the other members by voice. */
  private readonly holders = computed(() => {
    const members = this.look.draft()!.members;
    const holders = new Map<string, string[]>();
    for (const { id, name } of this.look.members()) {
      if (id === this.member().id) continue;
      const { voice } = members[id].speech;
      holders.set(voice, [...holders.get(voice) ?? [], name]);
    }
    return holders;
  });
  protected readonly suggestions = computed(() => suggestedVoices(this.member().roleId, this.member().place).map(name => this.entry(name, soundOf(name))));
  protected readonly groups = computed(() => VOICE_GROUPS.map(group => ({ name: group.name, voices: group.voices.map(name => this.entry(name, null)) })));

  protected choose(voice: string): void {
    const { speech } = this.look.draft()!.members[this.member().id];
    this.look.changeMember(this.member().id, { speech: { ...speech, voice } });
  }

  protected play(voice: string): void {
    void this.sound.sample(this.member(), voice);
  }

  private entry(name: string, sounds: string | null) {
    const holder = this.holders().get(name)?.join(', ') ?? null;
    return { name, sounds, holder, label: [name, sounds, holder && `voice of ${holder}`].filter(Boolean).join(', ') };
  }
}
