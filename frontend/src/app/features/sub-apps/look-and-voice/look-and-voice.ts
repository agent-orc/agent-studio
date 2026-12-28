import { ChangeDetectionStrategy, Component, DestroyRef, TemplateRef, computed, effect, inject, linkedSignal, signal, untracked, viewChild } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { map } from 'rxjs';
import { AuthSessionState } from '../../../services/auth.service';
import { TaskService } from '../../../services/task.service';
import { readStoredWorkspaceScope } from '../../../services/workspace-scope.service';
import { SubAppBar } from '../services/sub-app-bar';
import { SubAppLeaveGuard } from '../services/sub-app-leave-guard';
import { SubAppRouteService } from '../services/sub-app-route.service';
import { LookHeadComponent } from './components/look-head/look-head';
import { LookMembersComponent } from './components/look-members/look-members';
import { LookPictureComponent } from './components/look-picture/look-picture';
import { LookRolesComponent } from './components/look-roles/look-roles';
import { LookSpeechComponent } from './components/look-speech/look-speech';
import { LookVersionsComponent } from './components/look-versions/look-versions';
import { LookVoiceComponent } from './components/look-voice/look-voice';
import type { LookMember } from './models/look-draft';
import { lookTeams, type LookTeam } from './models/look-team';
import { LookService } from './services/look.service';

/** Team shown last on this device. */
const TEAM_KEY = 'atp.studio.look-and-voice.team';

function readLastTeam(): string | null {
  try { return localStorage.getItem(TEAM_KEY); } catch { return null; }
}

function writeLastTeam(id: string): void {
  try { localStorage.setItem(TEAM_KEY, id); } catch { /* Storage blocked: the next visit starts with the first team. */ }
}

const LOSS = {
  title: 'Leave without saving?',
  message: 'The look and voice you changed are not saved. The changes are lost when you leave this team.',
};

/**
 * The Owner chooses the look, the tone and the voice of all members of a team on one page
 * (`#/apps/look-and-voice/<project or workspace>/<member>`). Nothing is written before "Save".
 */
@Component({
  selector: 'app-look-and-voice',
  imports: [EmptyStateComponent, LoadingSurfaceComponent, LookHeadComponent, LookMembersComponent, LookPictureComponent, LookRolesComponent, LookSpeechComponent, LookVersionsComponent,
    LookVoiceComponent, PendingButtonDirective, StudioIconComponent],
  providers: [LookService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-and-voice.html',
  styleUrl: './look-and-voice.scss',
})
export class LookAndVoiceComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly bar = inject(SubAppBar);
  private readonly guard = inject(SubAppLeaveGuard);
  private readonly dialog = inject(ConfirmDialogService);
  private readonly tasks = inject(TaskService);
  private readonly session = inject(AuthSessionState);
  private readonly subject = viewChild.required<TemplateRef<unknown>>('subject');
  protected readonly look = inject(LookService);

  /** Anybody but the Owner gets a sentence, and nothing is read. */
  protected readonly closed = computed(() => !this.session.owner());
  protected readonly teams = rxResource({
    params: () => !this.closed() || undefined,
    stream: () => this.tasks.getRegistryWorkspaces().pipe(map(workspaces => {
      if (!Array.isArray(workspaces)) throw new Error('The answer is not a list.');
      return lookTeams(workspaces, readStoredWorkspaceScope());
    })),
  });
  protected readonly options = computed(() => this.teams.hasValue() ? this.teams.value() : []);
  private readonly address = computed(() => this.route.route()?.subPath ?? []);
  /** The team the address names; the one shown last, or the first one, while it names none. */
  protected readonly team = computed<LookTeam | null>(() => {
    const [wanted] = this.address();
    const teams = this.options();
    if (wanted) return teams.find(team => team.id === wanted) ?? null;
    const last = untracked(this.look.team)?.id ?? readLastTeam();
    return teams.find(team => team.id === last) ?? teams[0] ?? null;
  });
  protected readonly unknown = computed(() => this.options().length > 0 && !this.team());
  protected readonly workspaceTeam = computed(() => {
    const open = this.look.team();
    const other = this.options().find(team => team.id === open?.workspaceId);
    return other && other.id !== open?.id ? { name: other.name, href: this.route.href([other.id]) } : null;
  });
  /** The member the address names. While it names another team, until the person agreed to leave, the open one stays. */
  protected readonly member = linkedSignal<{ members: readonly LookMember[]; address: readonly string[] }, LookMember | null>({
    source: () => ({ members: this.look.members(), address: this.address() }),
    computation: ({ members, address: [team, wanted] }, previous) => {
      const id = team === untracked(this.look.team)?.id ? wanted : previous?.value?.id;
      return members.find(member => member.id === id) ?? members[0] ?? null;
    },
  });
  protected readonly dialogOpen = signal<'versions' | 'roles' | null>(null);

  constructor() {
    effect(() => this.guard.loss.set(this.look.changed() ? LOSS : null));
    effect(() => this.bar.subject.set(this.subject()));
    effect(() => {
      const team = this.team();
      if (team) untracked(() => void this.show(team));
    });
    effect(() => {
      const [team, member] = [this.look.team(), this.member()];
      if (this.look.status() !== 'ready' || !team || this.team()?.id !== team.id) return;
      const complete = [team.id, ...(member ? [member.id] : [])];
      if (this.address().join('/') !== complete.join('/')) untracked(() => this.route.open(complete, true));
    });
    inject(DestroyRef).onDestroy(() => {
      this.guard.loss.set(null);
      this.bar.subject.set(null);
    });
  }

  protected chooseTeam(event: Event): void {
    this.route.open([(event.target as HTMLSelectElement).value]);
  }

  protected chooseMember(id: string): void {
    // A choice on the same page: the keyboard and the scroll position stay where they are.
    this.route.open([this.look.team()!.id, id], true);
  }

  protected async loadNewVersion(): Promise<void> {
    await this.look.load(this.look.team()!);
  }

  /** Opens another team; with unsaved changes only after the person agreed. */
  private async show(team: LookTeam): Promise<void> {
    const open = this.look.team();
    if (open?.id === team.id) return;
    if (open && this.look.changed()) {
      const leave = await this.dialog.confirm({ ...LOSS, kind: 'primary', confirmLabel: 'Leave', cancelLabel: 'Stay' });
      if (!leave) {
        this.route.open([open.id, this.member()!.id], true);
        return;
      }
      // Another address may have come while the question was open.
      if (this.team()?.id !== team.id) return;
    }
    writeLastTeam(team.id);
    await this.look.load(team);
  }
}
