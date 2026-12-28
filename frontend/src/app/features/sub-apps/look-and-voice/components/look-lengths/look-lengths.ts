import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { ANSWER_LENGTHS, type MemberAnswerLength } from '../../../../../domain/team/team-presentation';

const PLACES = [
  { key: 'round', label: 'Morning round' },
  { key: 'chat', label: 'Chat' },
  { key: 'alert', label: 'Alert' },
  { key: 'report', label: 'Report' },
] as const;

/** How long a member answers in each place, with the time that the text of today takes. */
@Component({
  selector: 'app-look-lengths',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-lengths.html',
  styleUrl: './look-lengths.scss',
})
export class LookLengthsComponent {
  readonly chosen = input.required<MemberAnswerLength>();
  /** The time of each length, shortest first; empty without a sound of today. */
  readonly times = input.required<readonly string[]>();
  readonly lengthChosen = output<MemberAnswerLength>();

  protected readonly places = PLACES;
  protected readonly options = computed(() => ANSWER_LENGTHS.map((length, index) => ({ ...length, time: this.times()[index] ?? null })));

  protected choose(place: keyof MemberAnswerLength, value: number | undefined): void {
    this.lengthChosen.emit({ ...this.chosen(), [place]: value });
  }
}
