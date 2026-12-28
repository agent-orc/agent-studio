import { ChangeDetectionStrategy, Component, computed, input, linkedSignal } from '@angular/core';
import { initial } from '../../models/team-brief';

/** The portrait of a member, `assets/portraits/<role>.svg`; a role without one shows the first letter of the name. */
@Component({
  selector: 'app-mobile-face',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-face.html',
  host: { class: 'm-face', '[class]': "'m-face--' + size()", 'aria-hidden': 'true' },
})
export class MobileFaceComponent {
  /** Id of the agent role, for example `chief-of-staff`. */
  readonly role = input.required<string>();
  readonly name = input.required<string>();
  /** 20, 32, 44, 56 or 96 px. */
  readonly size = input<'small' | 'chat' | 'row' | 'mid' | 'big'>('row');

  protected readonly source = computed(() => `assets/portraits/${encodeURIComponent(this.role())}.svg`);
  /** Another role gets its own try. */
  protected readonly missing = linkedSignal({ source: this.role, computation: role => role === '' });
  protected readonly letter = computed(() => initial(this.name()));
}
