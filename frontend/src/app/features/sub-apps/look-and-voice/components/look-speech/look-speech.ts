import { ChangeDetectionStrategy, Component, computed, effect, inject, input, untracked } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { studioProjectSlug } from '../../../../../core/navigation/studio-project-slug.util';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { ANSWER_LENGTHS, type MemberAnswerLength } from '../../../../../domain/team/team-presentation';
import { GEMINI_SETTINGS_ROUTE } from '../../../../../models/gemini-key.model';
import { RoundSpeakerComponent, clockText, fitRound, memberSeconds } from '../../../../round-player';
import type { LookMember } from '../../models/look-draft';
import { SPEEDS } from '../../models/voices';
import { LookSound, type Silence } from '../../services/look-sound';
import { LookService } from '../../services/look.service';
import { LookLengthsComponent } from '../look-lengths/look-lengths';
import { LookVoicesComponent } from '../look-voices/look-voices';

const SILENCE: Readonly<Record<Silence, { readonly text: string; readonly link: string }>> = {
  off: { text: 'The spoken round is switched off for this project, so no voice can be heard.', link: 'Open the setting' },
  'no-key': { text: 'Studio has no Google key for voices yet, so no voice can be heard.', link: 'Open Google Gemini' },
  limit: { text: 'The limit for spoken text is reached for this month, so no voice can be heard.', link: 'Open the limit' },
};

/** How the chosen member sounds: voice, speed and length, with the text of today to hear. */
@Component({
  selector: 'app-look-speech',
  imports: [LookLengthsComponent, LookVoicesComponent, RoundSpeakerComponent, SegmentedControlComponent],
  providers: [LookSound],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-speech.html',
  styleUrl: './look-speech.scss',
})
export class LookSpeechComponent {
  private readonly look = inject(LookService);
  protected readonly sound = inject(LookSound);

  readonly member = input.required<LookMember>();

  protected readonly speeds: readonly SegmentedOption<number>[] = SPEEDS.map(speed => ({ value: speed, label: String(speed), testid: `look-speed-${speed}` }));
  protected readonly draft = computed(() => this.look.draft()!.members[this.member().id]);
  /** The round of today with the speed and the length of the draft for this member. */
  private readonly round = computed(() => {
    const { speech, answerLength } = this.draft();
    const fixedParts = (answerLength.round ?? null) as 1 | 2 | 3 | 4 | null;
    return (this.sound.round()?.members ?? []).map(member =>
      member.instanceId === this.member().id ? { ...member, rate: speech.rate, fixedParts } : member);
  });
  private readonly today = computed(() => this.round().find(member => member.instanceId === this.member().id) ?? null);
  private readonly parts = computed(() => {
    const today = this.today();
    return today ? fitRound(this.round(), this.sound.seconds())[this.round().indexOf(today)] : 0;
  });
  /** The text of today, while its sound has the chosen voice. */
  private readonly spoken = computed(() => this.today()?.voice === this.draft().speech.voice ? this.today() : null);
  protected readonly times = computed(() => {
    const today = this.today();
    return today ? ANSWER_LENGTHS.map(({ value }) => clockText(memberSeconds(today, Math.min(value, today.parts.length)))) : [];
  });

  protected readonly play = computed(() => {
    const [spoken, today] = [this.spoken(), this.today()];
    if (spoken) return { label: 'Play the text of today', time: clockText(memberSeconds(spoken, this.parts())), hint: null };
    const { name } = this.member();
    return {
      label: 'Play a sample', time: null,
      hint: today ? `The text of today is spoken by ${today.voice}. Studio speaks it anew after you save.`
        : this.sound.preparing() ? 'The sound of today is being prepared.' : `There is no spoken text of ${name} today.`,
    };
  });
  protected readonly silence = computed(() => {
    const silence = this.sound.silence();
    if (!silence) return null;
    const project = this.sound.project();
    const settings = project && `/projects/${studioProjectSlug(project)}/settings/general`;
    const route = silence === 'no-key' ? GEMINI_SETTINGS_ROUTE : settings;
    return { ...SILENCE[silence], href: route && withRouteSegment(window.location.hash, route) };
  });
  protected readonly names = computed(() => ({ [this.member().id]: this.member().name }));
  protected readonly portraits = computed(() => ({ [this.member().id]: this.look.image(this.draft().pictures[this.look.draft()!.set]) }));
  private readonly memberId = computed(() => this.member().id);

  constructor() {
    // The sound is the one of the member before.
    effect(onCleanup => {
      this.memberId();
      onCleanup(() => untracked(() => this.sound.stop()));
    });
    effect(() => {
      if (this.look.saved()) untracked(() => this.sound.readAgain());
    });
  }

  protected toggle(): void {
    const spoken = this.spoken();
    if (this.sound.playing()) this.sound.stop();
    else if (spoken) this.sound.play(spoken, this.parts());
    else void this.sound.sample(this.member(), this.draft().speech.voice);
  }

  protected chooseRate(rate: number): void {
    this.look.changeMember(this.member().id, { speech: { ...this.draft().speech, rate } });
    this.sound.setRate(rate);
  }

  protected chooseLength(answerLength: MemberAnswerLength): void {
    this.look.changeMember(this.member().id, { answerLength });
  }
}
