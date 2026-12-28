import { ChangeDetectionStrategy, Component, ElementRef, computed, inject, input, output, viewChild } from '@angular/core';
import { NowTickService } from '../../../../../../services/now-tick.service';
import { SubAppRouteService } from '../../../../services/sub-app-route.service';
import { SETUP } from '../../../models/round-address';
import type { RoundProject } from '../../../models/round-project';
import { inSentence, momentText } from '../../../models/round-text';
import { MorningRoundService } from '../../../services/morning-round.service';
import { skillWish, type WishSubject } from '../../models/round-skill';
import { loaded } from '../../models/setup-part';
import { RoundSetupService } from '../../services/round-setup.service';
import { RoundWidgetChoiceComponent } from '../round-widget-choice/round-widget-choice';
import { SetupPartNoteComponent } from '../setup-part-note/setup-part-note';

/** The skills that shape the reports: one for everybody and one per role, with the widgets of the role below its skill. */
@Component({
  selector: 'app-round-skills',
  imports: [RoundWidgetChoiceComponent, SetupPartNoteComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-skills.html',
  styleUrl: './round-skills.scss',
})
export class RoundSkillsComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly round = inject(MorningRoundService);
  private readonly now = inject(NowTickService).now;
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  protected readonly setup = inject(RoundSetupService);

  readonly project = input.required<RoundProject>();
  /** The role whose skill is open; null for the shared one. */
  readonly role = input<string | null>(null);
  readonly chosen = output<string | null>();
  readonly wish = output<WishSubject>();

  private readonly skills = computed(() => loaded(this.setup.skills()) ?? []);
  protected readonly entries = computed(() => {
    const nameOf = (roleId: string | null) => this.skills().find(skill => skill.roleId === roleId)?.name;
    const entry = (roleId: string | null) => ({ roleId, href: this.route.href(this.round.subPath(this.project(), SETUP, roleId)), open: roleId === this.role() });
    const people = this.setup.people();
    return [
      { ...entry(null), picture: null, count: people.length, name: nameOf(null) ?? 'Shared skill', who: 'All members' },
      ...people.map(person => ({
        ...entry(person.role.id), picture: person.picture, count: 0, name: nameOf(person.role.id) ?? person.role.title,
        who: person.name ? `${person.name}, ${person.role.title}` : `${person.role.title}, not staffed`,
      })),
    ];
  });
  protected readonly skill = computed(() => this.skills().find(skill => skill.roleId === this.role()) ?? null);
  protected readonly changed = computed(() => {
    const skill = this.skill();
    if (!skill?.changedAtUtc) return 'No change recorded';
    const day = inSentence(momentText(new Date(skill.changedAtUtc), new Date(this.now())));
    return `Changed ${day}${skill.changedBy ? ` by ${skill.changedBy}` : ''}`;
  });
  protected readonly person = computed(() => this.setup.people().find(person => person.role.id === this.role()) ?? null);

  /** Brings the open skill into view, with the keyboard on it. */
  show(): void {
    this.host.nativeElement.scrollIntoView({ block: 'start' });
    this.heading()?.nativeElement.focus({ preventScroll: true });
  }

  protected open(event: MouseEvent, roleId: string | null): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.chosen.emit(roleId);
  }

  protected suggest(): void {
    const skill = this.skill();
    if (skill) this.wish.emit(skillWish(skill));
  }
}
