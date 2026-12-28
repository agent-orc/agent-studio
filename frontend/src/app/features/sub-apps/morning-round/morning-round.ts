import { ChangeDetectionStrategy, Component, DestroyRef, TemplateRef, computed, effect, inject, untracked, viewChild } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { SubAppBar } from '../services/sub-app-bar';
import { SubAppRouteService } from '../services/sub-app-route.service';
import { RoundMemberComponent } from './components/round-member/round-member';
import { RoundRailComponent } from './components/round-rail/round-rail';
import { RoundStartComponent } from './components/round-start/round-start';
import { findRoundProject } from './models/round-project';
import { ROUND_ROLES } from './models/round-role';
import { MorningRoundService } from './services/morning-round.service';

/** Project shown last on this device. */
export const ROUND_PROJECT_KEY = 'atp.studio.morning-round.project';
/** Last segment of the page with all six people. */
const ALL = 'all';

function readLastProject(): string | null {
  try { return localStorage.getItem(ROUND_PROJECT_KEY); } catch { return null; }
}

function writeLastProject(id: string): void {
  try { localStorage.setItem(ROUND_PROJECT_KEY, id); } catch { /* Storage blocked: the next visit starts with the first project. */ }
}

/**
 * The morning round: six figures and six people on one page
 * (`#/apps/morning-round/<project>/all`), and one page per role
 * (`#/apps/morning-round/<project>/<role>`). It reads; only the Owner's
 * conversation with a member starts something, a lookup.
 */
@Component({
  selector: 'app-morning-round',
  imports: [EmptyStateComponent, LoadingSurfaceComponent, RoundMemberComponent, RoundRailComponent, RoundStartComponent, StudioIconComponent],
  providers: [MorningRoundService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './morning-round.html',
  styleUrl: './morning-round.scss',
})
export class MorningRoundComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly bar = inject(SubAppBar);
  private readonly subject = viewChild.required<TemplateRef<unknown>>('subject');
  private readonly navigation = viewChild.required<TemplateRef<unknown>>('navigation');
  protected readonly round = inject(MorningRoundService);

  protected readonly projects = computed(() => this.round.projects.hasValue() ? this.round.projects.value() : []);
  private readonly address = computed(() => this.route.route()?.subPath ?? []);
  /** The project the address names; the one shown last, or the first one, while it names none. */
  protected readonly project = computed(() => {
    const [segment] = this.address();
    const projects = this.projects();
    if (segment) return findRoundProject(projects, segment);
    const last = readLastProject();
    return projects.find(project => project.id === last) ?? projects[0] ?? null;
  });
  protected readonly unknownProject = computed(() => this.projects().length && !this.project() ? this.address()[0] : null);
  private readonly page = computed(() => ROUND_ROLES.some(role => role.id === this.address()[1]) ? this.address()[1] : ALL);

  protected readonly stops = computed(() => this.round.seats().map(seat => ({
    seat, href: this.href(seat.role.id), current: seat.role.id === this.page(),
  })));
  protected readonly start = computed(() => ({ href: this.href(ALL), current: this.page() === ALL }));
  protected readonly stop = computed(() => this.stops().find(stop => stop.current) ?? null);
  protected readonly next = computed(() => {
    const stops = this.stops();
    return stops[stops.findIndex(stop => stop.current) + 1] ?? null;
  });
  /** The project to offer when the address names one that does not exist. */
  protected readonly fallback = computed(() => {
    const [first] = this.projects();
    return first ? { name: first.name, href: this.route.href([first.segment, ALL]) } : null;
  });

  constructor() {
    effect(() => {
      this.bar.subject.set(this.subject());
      this.bar.navigation.set(this.navigation());
    });
    effect(() => {
      const project = this.project();
      const page = this.page();
      const address = this.address().join('/');
      untracked(() => {
        // An answer that lists the same project again does not start the reads again.
        if (project?.id !== this.round.project()?.id) this.round.project.set(project);
        if (!project) return;
        writeLastProject(project.id);
        if (address !== `${project.segment}/${page}`) this.route.open([project.segment, page], true);
      });
    });
    inject(DestroyRef).onDestroy(() => {
      this.bar.subject.set(null);
      this.bar.navigation.set(null);
    });
  }

  protected choose(event: Event): void {
    this.route.open([(event.target as HTMLSelectElement).value, this.page()]);
  }

  private href(page: string): string {
    return this.route.href([this.project()?.segment ?? '', page]);
  }
}
