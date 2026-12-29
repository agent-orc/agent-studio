import { HttpClient } from '@angular/common/http';
import { afterNextRender, ChangeDetectionStrategy, Component, computed, ElementRef, inject, Injector, input, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { firstValueFrom } from 'rxjs';
import { teamHref } from '../../core/navigation/studio-route';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../models/step-up.model';
import { TEAM_RIGHTS_DURATIONS, type TeamStandstill } from '../../models/team-standstill.model';
import { refusedStepUp, stepUpMessage } from '../../services/step-up-error';
import { OwnerStepUpComponent } from '../owner-step-up/owner-step-up';

/**
 * AGT-5391: why a team stands still, with the one action that helps. Needs you
 * and the Team page show this same component. The server decides who may renew.
 */
@Component({
  selector: 'app-team-standstill',
  host: { 'data-testid': 'team-standstill', role: 'group', 'aria-label': 'The team stands still' },
  imports: [OwnerStepUpComponent, PendingButtonDirective],
  templateUrl: './team-standstill.html',
  styleUrl: './team-standstill.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamStandstillComponent {
  private readonly http = inject(HttpClient);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly standstill = input.required<TeamStandstill>();
  /** The Team page does not link to itself. */
  readonly onTeamPage = input(false);
  readonly disabled = input(false);
  /** The server renewed the permission; the reader loads the facts again. */
  readonly renewed = output<void>();

  protected readonly pending = signal(false);
  /** The renewal the server refused until a second factor is given for exactly it. */
  protected readonly verification = signal<StepUpTarget | null>(null);
  protected readonly error = signal('');
  /** Members the renewal left out because they have no access identity. */
  protected readonly skipped = signal<readonly { instanceId: string; displayName: string }[]>([]);

  protected readonly needsRenewal = computed(() => this.standstill().cases.some(entry => entry.kind !== 'sessions-failed'));
  protected readonly renewLabel = computed(() =>
    TEAM_RIGHTS_DURATIONS.find(option => option.value === this.standstill().renewalDuration)?.renew ?? 'Renew now');
  /** Failed sessions are looked into, not renewed. */
  protected readonly link = computed(() => {
    if (this.needsRenewal()) return null;
    const { cases, workspaceId } = this.standstill();
    const members = [...new Set(cases.flatMap(entry => entry.instanceIds))];
    if (members.length === 1) return { label: 'Open the member', href: this.memberHref(members[0]) };
    return this.onTeamPage() ? null
      : { label: 'Open the Team view', href: teamHref({ kind: 'team', teamMemberId: null, tab: 'people', workspaceId }, window.location.hash) };
  });

  protected memberHref(instanceId: string): string {
    return teamHref({ kind: 'team', teamMemberId: instanceId, workspaceId: this.standstill().workspaceId }, window.location.hash);
  }

  protected async renew(): Promise<void> {
    if (this.pending() || this.disabled()) return;
    this.pending.set(true);
    this.error.set('');
    this.skipped.set([]);
    try {
      const answer = await firstValueFrom(this.http.post<{ skipped?: { instanceId: string; displayName: string }[] }>(
        `/api/workspaces/${encodeURIComponent(this.standstill().workspaceId)}/team-members/renew-grants`, {}));
      this.verification.set(null);
      this.skipped.set(answer?.skipped ?? []);
      this.renewed.emit();
    } catch (failure) {
      const target = refusedStepUp(failure, STEP_UP_ACTIONS.teamGrantsRenew,
        `You confirm: renew the team permission of ${this.standstill().workspaceName}.`);
      if (target) this.askForFactor(target);
      else this.error.set(stepUpMessage(failure, 'The permission could not be renewed. Try again.'));
    } finally {
      this.pending.set(false);
    }
  }

  /** The code field takes the place of the button, so it also takes the focus. */
  private askForFactor(target: StepUpTarget): void {
    this.verification.set(target);
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('app-owner-step-up input')?.focus(), { injector: this.injector });
  }
}
