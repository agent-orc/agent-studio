import { TeamMemberNameFormComponent } from '../team-member-name-form/team-member-name-form';
import { DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { TeamMemberProfileComponent } from '../team-member-profile/team-member-profile';
import { TeamMemberMemoryComponent } from '../team-member-memory/team-member-memory';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { firstValueFrom, forkJoin } from 'rxjs';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { AuthService } from '../../../services/auth.service';
import { STEP_UP_ACTIONS, sendConfirmed, type StepUpRequestContent, type StepUpTarget } from '../../../models/step-up.model';
import { stepUpErrorCode, stepUpMessage } from '../../../services/step-up-error';
import { TaskReferenceNavigationService } from '../../../services/task-reference-navigation.service';
import { AssignmentPanelComponent } from '../assignment-panel/assignment-panel';
import { longMemberName, shortMemberName } from '../team-member-team-view/team-member-team.model';
import type { InstallationCard, InstallationDetail, InstallationRole } from './installation-team.model';

const endpoint = '/api/team-members/installation/team';
const berlinDate = new Intl.DateTimeFormat('en-GB', {
  timeZone: 'Europe/Berlin', timeZoneName: 'short', day: 'numeric', month: 'short', year: 'numeric',
  hour: '2-digit', minute: '2-digit',
});

const statuses: Record<string, { label: string; tone: StatusTone }> = {
  inactive: { label: 'Inactive', tone: 'neutral' },
  paused: { label: 'Paused', tone: 'neutral' },
  shadow: { label: 'Shadow', tone: 'info' },
  live: { label: 'Live', tone: 'success' },
  expired: { label: 'Expired grant', tone: 'warning' },
  revoked: { label: 'Revoked grant', tone: 'neutral' },
  blocked: { label: 'Blocked', tone: 'warning' },
  missed: { label: 'Missed', tone: 'danger' },
  met: { label: 'Met', tone: 'success' },
  partial: { label: 'Partial', tone: 'warning' },
  unknown: { label: 'Unknown', tone: 'neutral' },
  covered: { label: 'Covered', tone: 'success' },
  'in-progress': { label: 'In progress', tone: 'info' },
  'collecting-data': { label: 'Collecting baseline', tone: 'info' },
  'no-observations': { label: 'No observations', tone: 'neutral' },
  held: { label: 'Held', tone: 'warning' },
  'awaiting-evidence': { label: 'Awaiting evidence', tone: 'info' },
};

@Component({
  selector: 'app-installation-team',
  imports: [TeamMemberNameFormComponent, AssignmentPanelComponent, DecimalPipe, NgTemplateOutlet, LoadingSurfaceComponent, OwnerStepUpComponent,
    PendingButtonDirective, StatusIndicatorComponent, SegmentedControlComponent, TeamMemberMemoryComponent, TeamMemberProfileComponent],
  templateUrl: './installation-team.html',
  styleUrl: './installation-team.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class InstallationTeamComponent {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthService);
  private readonly navigation = inject(TaskReferenceNavigationService);
  readonly selected = input.required<string>();
  readonly selectRole = output<string>();
  readonly back = output<void>();
  readonly owner = computed(() => this.auth.status()?.user?.role === 'owner');
  readonly data = signal<{ roster: InstallationRole[]; detail: InstallationDetail } | null>(null);
  readonly loading = signal(true);
  readonly error = signal('');
  readonly actionError = signal('');
  readonly pending = signal('');
  readonly verification = signal(false);
  readonly activation = computed<StepUpTarget>(() => {
    const role = this.data()?.detail.role;
    return {
      ...this.authorityRequest('activate'), action: STEP_UP_ACTIONS.teamMemberChange,
      sentence: `You confirm: activate ${role ? this.longName(role) : this.selected()} in shadow.`,
    };
  });
  readonly reload = signal(0);
  readonly sections = [{ value: 'overview', label: 'Overview' }, { value: 'decisions', label: 'Decisions' },
    { value: 'log', label: 'Log' }] as const;
  readonly section = signal<typeof this.sections[number]['value']>('overview');
  readonly memoryEndpoint = computed(() => {
    const id = this.data()?.detail.role.instanceId;
    return id ? `/api/team-members/installation/instances/${encodeURIComponent(id)}` : null;
  });

  constructor() {
    effect(onCleanup => {
      const role = this.selected();
      this.reload();
      this.loading.set(true);
      this.error.set('');
      const request = forkJoin({
        roster: this.http.get<InstallationRole[]>(endpoint),
        detail: this.http.get<InstallationDetail>(this.roleEndpoint(role)),
      }).subscribe({
        next: data => { this.data.set(data); this.loading.set(false); },
        error: (error: HttpErrorResponse) => {
          this.data.set(null);
          this.loading.set(false);
          this.error.set(error.status === 401 || error.status === 403 ? 'Installation team members require Owner access.'
            : error.status === 404 ? 'This installation team member could not be found.' : 'Installation team members could not be loaded.');
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  retry(): void { this.reload.update(value => value + 1); }

  changeRole(role: string): void {
    this.section.set('overview');
    this.verification.set(false);
    this.actionError.set('');
    this.selectRole.emit(role);
  }

  shortName(role: InstallationRole): string {
    return role.name ? shortMemberName(role.name, role.id, role.title) : role.title;
  }

  longName(role: InstallationRole): string {
    return role.name ? longMemberName(role.name, role.title, 'Installation') : role.title;
  }

  async rename(displayName: string): Promise<void> {
    const endpoint = this.memoryEndpoint();
    if (!this.owner() || this.pending() || !endpoint) return;
    this.pending.set('rename');
    this.actionError.set('');
    try {
      await firstValueFrom(this.http.put(endpoint + '/identity', { displayName }));
      this.retry();
    } catch (error) {
      this.actionError.set(stepUpErrorCode(error) === 'team-member-name-taken'
        ? 'This name has already been used in this team.' : 'The team member could not be renamed.');
    } finally {
      this.pending.set('');
    }
  }

  async changeAuthority(action: string): Promise<void> {
    if (!this.owner() || this.pending()) return;
    if (action === 'activate' && !this.verification()) {
      this.verification.set(true);
      return;
    }
    this.pending.set(action);
    this.actionError.set('');
    try {
      await firstValueFrom(sendConfirmed(this.http, this.authorityRequest(action)));
      this.verification.set(false);
      this.retry();
    } catch (error) {
      this.actionError.set(stepUpMessage(error, 'The installation authority could not be updated.'));
    } finally {
      this.pending.set('');
    }
  }

  status(state: string): { label: string; tone: StatusTone } {
    return statuses[state] ?? { label: this.label(state), tone: 'neutral' };
  }

  label(value: string): string {
    return value.charAt(0).toUpperCase() + value.slice(1).replaceAll('-', ' ');
  }

  date(value: string): string { return berlinDate.format(new Date(value)); }
  unit(unit: string): string { return unit === 'percent' ? '%' : ' ' + unit; }
  trendUnit(unit: string): string { return unit === 'percent' ? ' pp' : this.unit(unit); }
  card(card: InstallationCard): void { this.navigation.openCreatedTask(card.watchPath, card.id); }
  result(card: InstallationCard, version: string): string {
    const query = new HttpParams().set('watchPath', card.watchPath).toString();
    return '/api/tasks/' + encodeURIComponent(card.id) + '/result-history/' + encodeURIComponent(version) + '?' + query;
  }
  receipt(key: string): string {
    return this.roleEndpoint(this.selected()) + '/receipt?' + new HttpParams().set('key', key).toString();
  }

  private authorityRequest(action: string): StepUpRequestContent {
    return { method: 'POST', url: this.roleEndpoint(this.selected()) + '/' + action, body: {} };
  }

  private roleEndpoint(role: string): string { return endpoint + '/' + encodeURIComponent(role); }
}
