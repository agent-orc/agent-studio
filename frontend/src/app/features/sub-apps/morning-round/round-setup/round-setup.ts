import { ChangeDetectionStrategy, Component, Injector, afterNextRender, computed, effect, inject, input, linkedSignal, signal, untracked, viewChild } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { SubAppRouteService } from '../../services/sub-app-route.service';
import { ALL, SETUP } from '../models/round-address';
import type { RoundProject } from '../models/round-project';
import { MorningRoundService } from '../services/morning-round.service';
import { EarlierRunsComponent } from './components/earlier-runs/earlier-runs';
import { RoundScheduleComponent } from './components/round-schedule/round-schedule';
import { RoundSkillsComponent } from './components/round-skills/round-skills';
import { RoundTodayComponent } from './components/round-today/round-today';
import { RoundWishComponent } from './components/round-wish/round-wish';
import type { WishSubject } from './models/round-skill';
import { loaded } from './models/setup-part';
import { RoundSetupService } from './services/round-setup.service';

/** "Schedule and skills" of the morning round: when it runs, what it cost, and what shapes the reports. For the Owner. */
@Component({
  selector: 'app-round-setup',
  imports: [EarlierRunsComponent, RoundScheduleComponent, RoundSkillsComponent, RoundTodayComponent, RoundWishComponent, StudioIconComponent],
  providers: [RoundSetupService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-setup.html',
  styleUrl: './round-setup.scss',
})
export class RoundSetupComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly injector = inject(Injector);
  private readonly round = inject(MorningRoundService);
  private readonly setup = inject(RoundSetupService);
  private readonly skillsCard = viewChild.required(RoundSkillsComponent);

  readonly project = input.required<RoundProject>();
  /** The role the address names; null for the shared skill. */
  readonly member = input<string | null>(null);

  protected readonly homeHref = computed(() => this.route.href([this.project().segment, ALL]));
  protected readonly skillName = computed(() => loaded(this.setup.skills())?.find(skill => skill.roleId === this.member())?.name ?? null);
  /** What the open dialog is about; another project closes it. */
  protected readonly wish = linkedSignal<RoundProject, WishSubject | null>({ source: this.project, computation: () => null });
  /** The skill has to come into view: a person chose it, or the address names it. */
  private readonly wanted = signal(false);

  constructor() {
    effect(() => {
      // The cards above keep their height once they have an answer.
      if (!this.wanted() || !this.setup.settled()) return;
      untracked(() => this.wanted.set(false));
      afterNextRender(() => this.skillsCard().show(), { injector: this.injector });
    });
    afterNextRender(() => { if (this.member()) this.wanted.set(true); });
  }

  protected openNamed(name: string): void {
    const skill = loaded(this.setup.skills())?.find(candidate => candidate.name === name);
    if (skill) this.open(skill.roleId);
  }

  protected open(roleId: string | null): void {
    if (roleId !== this.member()) this.route.open(this.round.subPath(this.project(), SETUP, roleId));
    this.wanted.set(true);
  }
}
