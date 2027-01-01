import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { firstValueFrom } from 'rxjs';
import { withRouteSegment } from '../../../services/url-hash.util';
import type { TeamMemberEntry } from '../team-member-team-view/team-member-team.model';

interface ProjectOption {
  id: string;
  displayName: string;
}

@Component({
  selector: 'app-team-member-report-card',
  imports: [DialogComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-member-report-card.html',
  styleUrl: './team-member-report-card.scss',
})
export class TeamMemberReportCardComponent implements OnInit {
  readonly teamMember = input.required<TeamMemberEntry>();
  readonly workspaceId = input.required<string>();
  readonly workspaceName = input.required<string>();
  readonly pendingRequestIds = input.required<Map<string, string>>();
  readonly closed = output<void>();

  private readonly http = inject(HttpClient);
  private readonly root = computed(() => `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members`);
  readonly projects = signal<ProjectOption[] | null>(null);
  readonly projectId = signal('');
  readonly start = signal('');
  readonly end = signal('');
  readonly submitting = signal(false);
  readonly taskKey = signal('');
  readonly error = signal('');
  readonly canSubmit = computed(() => !!this.projectId() && !!this.start() && !!this.end()
    && this.start() <= this.end() && !this.submitting() && !this.taskKey());

  ngOnInit(): void {
    void this.loadProjects();
  }

  async loadProjects(): Promise<void> {
    this.error.set('');
    try {
      const projects = await firstValueFrom(this.http.get<ProjectOption[]>(`${this.root()}/research-card-projects`));
      if (projects.length === 1) this.projectId.set(projects[0].id);
      this.projects.set(projects);
    } catch {
      this.error.set('Writable projects could not be loaded.');
    }
  }

  async submit(): Promise<void> {
    if (!this.canSubmit()) return;
    this.submitting.set(true);
    this.error.set('');
    try {
      const body = { projectId: this.projectId(), start: this.start(), end: this.end() };
      const path = `${this.root()}/${encodeURIComponent(this.teamMember().id)}/research-card`;
      const fingerprint = JSON.stringify([path, body]);
      const pending = this.pendingRequestIds();
      const requestId = pending.get(fingerprint) ?? crypto.randomUUID();
      pending.set(fingerprint, requestId);
      const card = await firstValueFrom(this.http.post<{ taskKey: string }>(path, { ...body, requestId }));
      if (typeof card?.taskKey !== 'string' || !card.taskKey) throw new Error('Missing research card task key.');
      pending.delete(fingerprint);
      this.taskKey.set(card.taskKey);
    } catch (failure) {
      const detail = failure instanceof HttpErrorResponse && failure.status < 500
        ? failure.error?.message ?? failure.error?.error : null;
      this.error.set(typeof detail === 'string' ? detail : failure instanceof HttpErrorResponse && failure.status === 403
        ? 'You need permission to create the card and publish to this workspace Magazine.'
        : 'The card could not be confirmed. Retry to check this request again.');
    } finally {
      this.submitting.set(false);
    }
  }

  close(): void {
    if (!this.submitting()) this.closed.emit();
  }

  taskHref(key: string): string {
    return withRouteSegment(window.location.hash, `/tasks/${encodeURIComponent(key)}`);
  }
}
