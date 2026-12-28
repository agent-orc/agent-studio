import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { stateWord, type BriefState } from '../../models/project-brief';

const ICONS: Readonly<Record<BriefState, string>> = {
  ok: 'M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0m5.5.2 2.4 2.4 4.6-5',
  warning: 'M12 4 2.8 19.5h18.4zM12 10v4.5M12 17v.1',
  none: 'M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0m5 0h8',
};

/** The sign of one state: a check, a warning sign, or a line through a circle for "Not measured". */
@Component({
  selector: 'app-mobile-mark',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-mark.html',
})
export class MobileMarkComponent {
  readonly state = input.required<BriefState>();
  protected readonly icon = computed(() => ICONS[this.state()]);
  protected readonly word = computed(() => stateWord(this.state()));
}
