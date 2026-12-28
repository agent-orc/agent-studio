import { ChangeDetectionStrategy, Component, DestroyRef, TemplateRef, computed, effect, inject, untracked, viewChild } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { DecideListService, DecideQuestionService } from '../../decide';
import { AuthSessionState } from '../../../services/auth.service';
import { SubAppBar } from '../services/sub-app-bar';
import { SubAppLeaveGuard } from '../services/sub-app-leave-guard';
import { SubAppRouteService } from '../services/sub-app-route.service';
import { RoundMemberComponent } from './components/round-member/round-member';
import { RoundMinutesComponent } from './components/round-minutes/round-minutes';
import { RoundRailComponent } from './components/round-rail/round-rail';
import { RoundStartComponent } from './components/round-start/round-start';
import { ALL, MINUTES, SETUP, parseRoundAddress } from './models/round-address';
import { findRoundProject } from './models/round-project';
import { counted } from './models/round-text';
import { MorningRoundService } from './services/morning-round.service';
import { RoundAnswersService } from './services/round-answers.service';
import { RoundAskService } from './services/round-ask.service';
import { RoundSetupComponent } from './round-setup/round-setup';

/** Project shown last on this device. */
export const ROUND_PROJECT_KEY = 'atp.studio.morning-round.project';

function readLastProject(): string | null {
  try { return localStorage.getItem(ROUND_PROJECT_KEY); } catch { return null; }
}

function writeLastProject(id: string): void {
  try { localStorage.setItem(ROUND_PROJECT_KEY, id); } catch { /* Storage blocked: the next visit starts with the first project. */ }
}

/**
 * The morning round: six figures and six people on one page
 * (`#/apps/morning-round/<project>/all`), one page per role with its report and open
 * questions (`/<role>`), and the minutes that send the answers (`/minutes`).
 * No decision is written before "Send" in the minutes; a question to a member goes to
 * the project chat at once, and the Owner's conversation with a member starts lookups.
 * "Schedule and skills"
 * (`#/apps/morning-round/setup[/<role>]`) is for the Owner and saves at once.
 */
@Component({
  selector: 'app-morning-round',
  imports: [EmptyStateComponent, LoadingSurfaceComponent, RoundMemberComponent, RoundMinutesComponent, RoundRailComponent, RoundSetupComponent, RoundStartComponent, StudioIconComponent],
  // Per visit: chosen answers and the questions to members live as long as the open page.
  providers: [DecideListService, DecideQuestionService, MorningRoundService, RoundAnswersService, RoundAskService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './morning-round.html',
  styleUrl: './morning-round.scss',
})
export class MorningRoundComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly bar = inject(SubAppBar);
  private readonly guard = inject(SubAppLeaveGuard);
  private readonly answers = inject(RoundAnswersService);
  private readonly session = inject(AuthSessionState);
  private readonly subject = viewChild.required<TemplateRef<unknown>>('subject');
  private readonly navigation = viewChild.required<TemplateRef<unknown>>('navigation');
  protected readonly round = inject(MorningRoundService);

  protected readonly projects = computed(() => this.round.projects.hasValue() ? this.round.projects.value() : []);
  private readonly address = computed(() => parseRoundAddress(this.route.route()?.subPath ?? [],
    segment => findRoundProject(this.projects(), segment) !== null));
  /** The page is for the Owner and this person is not: it says so, and nothing is read. */
  protected readonly closed = computed(() => this.address().page === SETUP && !this.session.owner());
  /** The project the address names; the one shown last, or the first one, while it names none. */
  protected readonly project = computed(() => {
    if (this.closed()) return null;
    const segment = this.address().project;
    const projects = this.projects();
    if (segment) return findRoundProject(projects, segment);
    const last = untracked(this.round.project)?.id ?? readLastProject();
    return projects.find(project => project.id === last) ?? projects[0] ?? null;
  });
  protected readonly unknownProject = computed(() => this.projects().length && !this.project() ? this.address().project : null);
  private readonly page = computed(() => this.address().page);
  /** Set on the page "Schedule and skills": the role whose skill is open, null for the shared one. */
  protected readonly setup = computed(() => this.page() === SETUP ? { member: this.address().member } : null);

  protected readonly stops = computed(() => this.round.seats().map(seat => ({
    seat, href: this.href(seat.role.id), current: seat.role.id === this.page(), open: this.answers.unanswered(seat.role.id),
  })));
  protected readonly start = computed(() => ({ href: this.href(ALL), current: this.page() === ALL }));
  protected readonly minutes = computed(() => ({ href: this.href(MINUTES), current: this.page() === MINUTES }));
  protected readonly stop = computed(() => this.stops().find(stop => stop.current) ?? null);
  /** The project to offer when the address names one that does not exist. */
  protected readonly fallback = computed(() => {
    const [first] = this.projects();
    return first ? { name: first.name, href: this.route.href([first.segment, ALL]) } : null;
  });

  constructor() {
    effect(() => {
      const unsent = this.answers.unsent();
      this.guard.loss.set(unsent === 0 ? null : {
        title: 'Leave without sending?',
        message: `You chose ${counted(unsent, 'answer', 'answers')} that ${unsent === 1 ? 'is' : 'are'} not sent. `
          + `${unsent === 1 ? 'It is' : 'They are'} lost when you leave the morning round.`,
      });
    });
    effect(() => {
      this.bar.subject.set(this.subject());
      this.bar.navigation.set(this.navigation());
    });
    effect(() => this.round.open.set(!this.closed()));
    effect(() => {
      const project = this.project();
      const { page, member } = this.address();
      const address = this.route.route()?.subPath.join('/');
      untracked(() => {
        // An answer that lists the same project again does not start the reads again.
        if (project?.id !== this.round.project()?.id) this.round.project.set(project);
        if (!project) return;
        writeLastProject(project.id);
        const complete = this.round.subPath(project, page, member);
        if (address !== complete.join('/')) this.route.open(complete, true);
      });
    });
    inject(DestroyRef).onDestroy(() => {
      this.guard.loss.set(null);
      this.bar.subject.set(null);
      this.bar.navigation.set(null);
    });
  }

  protected choose(event: Event): void {
    const { page, member } = this.address();
    // The address of the setup names no project, so the step adds no entry of its own.
    this.route.open([(event.target as HTMLSelectElement).value, page, ...(member ? [member] : [])], page === SETUP);
  }

  private href(page: string): string {
    return this.route.href([this.project()?.segment ?? '', page]);
  }
}
