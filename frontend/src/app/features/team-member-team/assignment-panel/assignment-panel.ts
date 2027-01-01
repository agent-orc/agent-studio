import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AuthService } from '../../../services/auth.service';
import { TaskReferenceNavigationService } from '../../../services/task-reference-navigation.service';

interface AssignmentDraft {
  teamMember: string;
  scope: string;
  deliverable: string;
  finishCondition: string;
  costCapUsd: number;
  dueAtUtc: string;
  earliestAtUtc: string;
  actionClass: string;
  cadence: string;
  count: number | null;
  endsAtUtc: string | null;
}

interface AssignmentPreview {
  id: string;
  revision: number;
  draft: AssignmentDraft;
}

interface Occurrence {
  key: string;
  revision: number;
  dueAtUtc: string;
  state: string;
  reason: string | null;
  reservation: { card: string | null; project: string } | null;
  finish: { acceptedBy: string; acceptedAtUtc: string; resultVersion: string; evidence: string } | null;
}

interface Assignment {
  id: string;
  state: string;
  revisions: { preview: AssignmentPreview; requester: string; confirmedAtUtc: string }[];
  nextDueUtc: string | null;
  remainingInRevision: number;
  occurrences: Occurrence[];
}

interface AssignmentHistory {
  roles: { id: string; title: string; areas: string[]; state: string }[];
  assignments: Assignment[];
  model: string;
  thinking: string;
}

const endpoint = '/api/team-members/installation/assignments';

function localInput(iso: string): string {
  const date = new Date(iso);
  return new Date(date.getTime() - date.getTimezoneOffset() * 60_000).toISOString().slice(0, 16);
}

@Component({
  selector: 'app-assignment-panel',
  standalone: true,
  imports: [DatePipe, FormsModule, StatusIndicatorComponent],
  templateUrl: './assignment-panel.html',
  styleUrl: './assignment-panel.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AssignmentPanelComponent {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthService);
  private readonly navigation = inject(TaskReferenceNavigationService);
  readonly defaultTeamMember = input<string>();
  /** False when the surface around the panel brings its own button to open it. */
  readonly opener = input(true);
  readonly changed = output<void>();
  readonly owner = computed(() => this.auth.status()?.user?.role === 'owner');
  readonly open = signal(false);
  readonly busy = signal(false);
  readonly error = signal('');
  readonly history = signal<AssignmentHistory | null>(null);
  readonly preview = signal<AssignmentPreview | null>(null);
  readonly editing = signal<Assignment | null>(null);
  readonly teamMember = signal('');
  readonly scope = signal('');
  readonly deliverable = signal('');
  readonly finish = signal('');
  readonly due = signal('');
  readonly earliest = signal('');
  readonly cap = signal<number | null>(null);
  readonly cadence = signal('once');
  readonly count = signal<number | null>(null);
  readonly end = signal('');
  readonly evidenceKey = signal('');
  readonly version = signal('');
  readonly evidence = signal('');
  readonly areas = computed(() => this.history()?.roles.find(role => role.id === this.teamMember())?.areas ?? []);

  command(text: string): boolean {
    const match = /^\/assign(?:\s+([\s\S]*))?$/.exec(text.trim());
    if (!match) return false;
    if (this.owner()) {
      if (match[1] && !this.busy()) {
        this.editing.set(null);
        this.preview.set(null);
        this.deliverable.set(match[1]);
        this.finish.set('');
        this.cadence.set('once');
      }
      this.show();
    }
    return true;
  }

  show(): void {
    const teamMember = this.defaultTeamMember();
    if (!this.open() && teamMember && !this.teamMember()) this.teamMember.set(teamMember);
    this.open.set(true);
    if (!this.busy()) void this.run(() => this.refresh());
  }

  private async refresh(): Promise<void> {
    const teamMember = this.defaultTeamMember();
    const params = teamMember ? new HttpParams().set('team-member', teamMember) : undefined;
    this.history.set(await firstValueFrom(this.http.get<AssignmentHistory>(endpoint, { params })));
  }

  private async run(work: () => Promise<void>): Promise<void> {
    if (this.busy() || !this.owner()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      await work();
    } catch (error) {
      this.error.set(error instanceof HttpErrorResponse
        ? (error.error?.message ?? error.error?.error ?? 'The assignment request failed.')
        : 'The assignment request failed. Check the date and time fields.');
    } finally {
      this.busy.set(false);
    }
  }

  edit(row: Assignment): void {
    const draft = this.latest(row).draft;
    this.editing.set(row);
    this.preview.set(null);
    this.teamMember.set(draft.teamMember);
    this.scope.set(draft.scope);
    this.deliverable.set(draft.deliverable);
    this.finish.set(draft.finishCondition);
    this.due.set(row.nextDueUtc ? localInput(row.nextDueUtc) : '');
    this.earliest.set('');
    this.cap.set(draft.costCapUsd);
    this.cadence.set(draft.cadence);
    this.count.set(draft.count === null ? null : row.remainingInRevision);
    this.end.set(draft.endsAtUtc ? localInput(draft.endsAtUtc) : '');
  }

  latest(row: Assignment): AssignmentPreview {
    return row.revisions[row.revisions.length - 1].preview;
  }

  previewDraft(): void {
    void this.run(async () => {
      const editing = this.editing();
      const params = editing ? new HttpParams().set('assignment', editing.id).set('revision', this.latest(editing).revision)
        : new HttpParams();
      this.preview.set(await firstValueFrom(this.http.post<AssignmentPreview>(endpoint + '/preview', {
        teamMember: this.teamMember(), scope: this.scope(), deliverable: this.deliverable(), finishCondition: this.finish(),
        costCapUsd: this.cap(), dueAt: new Date(this.due()).toISOString(),
        earliestAt: this.earliest() ? new Date(this.earliest()).toISOString() : null,
        cadence: this.cadence(), count: this.cadence() !== 'once' ? this.count() : null,
        endsAt: this.cadence() !== 'once' && this.end() ? new Date(this.end()).toISOString() : null,
      }, { params })));
    });
  }

  confirm(draft: AssignmentPreview): void {
    void this.run(async () => {
      this.remember(await firstValueFrom(this.http.post<Assignment>(endpoint + '/confirm/' + draft.id, {})));
      this.preview.set(null);
      this.editing.set(null);
      this.deliverable.set('');
      this.finish.set('');
    });
  }

  control(row: Assignment, action: string, occurrence?: string): void {
    void this.run(async () => this.remember(await firstValueFrom(this.http.post<Assignment>(
      endpoint + '/' + row.id + '/control', { action, revision: this.latest(row).revision, occurrence }))));
  }

  tone(state: string): 'success' | 'warning' | 'neutral' | 'info' {
    if (state === 'accepted') return 'success';
    if (state === 'held' || state === 'awaiting-evidence') return 'warning';
    return state === 'cancelled' ? 'neutral' : 'info';
  }

  openCard(card: string): void {
    this.navigation.openReferenceOrNotify(card);
  }

  accept(row: Assignment, item: Occurrence): void {
    void this.run(async () => {
      this.remember(await firstValueFrom(this.http.post<Assignment>(
        endpoint + '/' + row.id + '/occurrences/' + encodeURIComponent(item.key) + '/accept',
        { resultVersion: this.version(), evidence: this.evidence() })));
      this.evidenceKey.set('');
      this.evidence.set('');
      this.version.set('');
    });
  }

  private remember(row: Assignment): void {
    const teamMember = this.defaultTeamMember();
    const matchesTeamMember = !teamMember || this.latest(row).draft.teamMember === teamMember;
    const revisions = row.revisions.filter(revision => !teamMember || revision.preview.draft.teamMember === teamMember);
    const visible = new Set(revisions.map(revision => revision.preview.revision));
    const historyRow = { ...row, revisions, occurrences: row.occurrences.filter(item => visible.has(item.revision)) };
    this.history.update(current => current && {
      ...current, assignments: [...(matchesTeamMember ? [historyRow] : []), ...current.assignments.filter(item => item.id !== row.id)],
    });
    this.changed.emit();
  }
}
