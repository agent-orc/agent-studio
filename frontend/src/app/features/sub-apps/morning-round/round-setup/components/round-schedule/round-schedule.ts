import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { RoundSchedule } from '../../../../../../models/morning-round-settings.model';
import { membersText, tokenBudget, tokenText } from '../../models/round-run';
import { loaded } from '../../models/setup-part';
import { personLabel } from '../../models/setup-person';
import { RoundSetupService } from '../../services/round-setup.service';
import { SetupPartNoteComponent } from '../setup-part-note/setup-part-note';

const CHIEF = 'chief-of-staff';

/** When the round starts by itself, and how much of the day's tokens is used. Every change is saved at once. */
@Component({
  selector: 'app-round-schedule',
  imports: [SegmentedControlComponent, SetupPartNoteComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-schedule.html',
  styleUrl: './round-schedule.scss',
})
export class RoundScheduleComponent {
  protected readonly setup = inject(RoundSetupService);

  protected readonly settings = computed(() => loaded(this.setup.settings()));
  protected readonly used = computed(() => {
    const settings = this.settings();
    return settings && {
      ...tokenBudget(settings.tokensUsedToday, settings.tokenLimit),
      sum: `${tokenText(settings.tokensUsedToday)} of ${tokenText(settings.tokenLimit)} tokens used today`,
    };
  });
  /** Who writes when, by the staffed roles; null while the team is not known. */
  protected readonly order = computed(() => {
    const staffed = this.setup.people().filter(person => person.name);
    const chief = staffed.find(member => member.role.id === CHIEF);
    const others = staffed.length - (chief ? 1 : 0);
    if (!staffed.length) return null;
    if (!chief || !others) return membersText(staffed.length);
    return `${membersText(others)} ${personLabel(chief)} reads what they wrote and writes up to 20 minutes later.`;
  });

  protected readonly switchOptions: readonly SegmentedOption<'on' | 'off'>[] = [
    { value: 'on', label: 'On', testid: 'round-setup-on' }, { value: 'off', label: 'Off', testid: 'round-setup-off' },
  ];
  protected readonly dayOptions: readonly SegmentedOption<RoundSchedule['days']>[] = [
    { value: 'working', label: 'Working days', testid: 'round-setup-days-working' }, { value: 'all', label: 'Every day', testid: 'round-setup-days-all' },
  ];
  protected readonly startOptions: readonly SegmentedOption<RoundSchedule['start']>[] = (['06:00', '07:00', '08:00'] as const)
    .map(start => ({ value: start, label: start, testid: `round-setup-start-${start.slice(0, 2)}` }));
}
