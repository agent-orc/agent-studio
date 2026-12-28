import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { madeBy } from '../../models/round-page';
import type { RoundRole } from '../../models/round-role';

/** Name of the skill all six members share. */
const SHARED_SKILL = 'morning-round';

/** The skills behind a text, who started its run and what it cost. */
@Component({
  selector: 'app-round-made',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-made.html',
  styleUrl: './round-made.scss',
})
export class RoundMadeComponent {
  readonly made = input.required<NonNullable<ReturnType<typeof madeBy>>>();
  readonly role = input.required<RoundRole>();
  /** Address of the page "Schedule and skills". */
  readonly setupHref = input.required<string>();
  readonly roleSetupHref = input.required<string>();

  protected readonly skills = computed(() => this.made().skills.map(name => name === SHARED_SKILL
    ? { name, words: 'Shared by all six members', href: this.setupHref() }
    : { name, words: `For the role ${this.role().title}`, href: this.roleSetupHref() }));
}
