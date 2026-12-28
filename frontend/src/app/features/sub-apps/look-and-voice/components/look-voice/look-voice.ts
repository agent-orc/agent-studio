import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { ANSWER_LENGTHS, type MemberAnswerLength, type MemberTone } from '../../../../../domain/team/team-presentation';
import { voiceOf, type LookMember } from '../../models/look-draft';
import { TONE_SLIDERS, toneWord } from '../../models/style-text';
import { LookService } from '../../services/look.service';
import { LookSamplesComponent } from '../look-samples/look-samples';

/** Limits of the team file. */
const MAX_LINE = 90;
const MAX_HABIT = 160;
const PLACES = [
  { key: 'chat', label: 'In the chat' },
  { key: 'alert', label: 'In an alert' },
  { key: 'round', label: 'In the morning round' },
] as const;

/** How the chosen member writes: line, tone, habit and answer length, with the text that comes out of it. */
@Component({
  selector: 'app-look-voice',
  imports: [LookSamplesComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-voice.html',
  styleUrl: './look-voice.scss',
})
export class LookVoiceComponent {
  private readonly look = inject(LookService);

  readonly member = input.required<LookMember>();

  protected readonly maxLine = MAX_LINE;
  protected readonly maxHabit = MAX_HABIT;
  protected readonly lengths = ANSWER_LENGTHS;
  protected readonly draft = computed(() => this.look.draft()!.members[this.member().id]);
  protected readonly sliders = computed(() => TONE_SLIDERS.map(slider => {
    const value = this.draft().tone[slider.key];
    return { ...slider, value, word: toneWord(slider, value) };
  }));
  protected readonly places = computed(() => PLACES.map(place => ({ ...place, value: this.draft().answerLength[place.key] ?? null })));
  protected readonly text = computed(() => voiceOf(this.draft()));

  protected write(field: 'line' | 'habit', event: Event): void {
    this.look.changeMember(this.member().id, { [field]: (event.target as HTMLInputElement).value });
  }

  protected slide(key: keyof MemberTone, event: Event): void {
    this.look.changeMember(this.member().id, { tone: { ...this.draft().tone, [key]: Number((event.target as HTMLInputElement).value) } });
  }

  protected chooseLength(key: keyof MemberAnswerLength, event: Event): void {
    const value = Number((event.target as HTMLSelectElement).value) || undefined;
    this.look.changeMember(this.member().id, { answerLength: { ...this.draft().answerLength, [key]: value } });
  }
}
