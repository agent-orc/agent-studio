import { SourceCitationsComponent } from '../../decision-records/source-citations/source-citations.component';
import { DatePipe, DecimalPipe, NgTemplateOutlet, TitleCasePipe } from '@angular/common';
import { HttpClient, HttpParams } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, TemplateRef, effect, inject, input, output, signal } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { firstValueFrom, forkJoin } from 'rxjs';
import { DecisionSummaryComponent } from '../../decision-records/decision-summary/decision-summary.component';
import type { DecisionRecord } from '../../decision-records/decision-record';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';
import { teamMemberReasonLabel } from '../team-member-reasons';

interface TeamMemberDecision {
  id: string;
  decisionId?: string;
  kind: string;
  title: string;
  text: string;
  links: string[];
  state: string;
  createdAtUtc: string;
  ownerDecision: { outcome: string; chosenOption?: string; reason: string; actor: string | null; atUtc: string } | null;
  measuredResult: string | null;
}

interface LogEntry {
  sequence: number;
  digest: string;
  previousDigest: string | null;
  event: {
    kind: string;
    atUtc: string;
    occurrenceKey: string;
    triggers: string[];
    triggerRefs: string[];
    sourceIds: string[];
    outputIds: string[];
    memoryWrites: string[];
    model: string | null;
    thinkingLevel?: string | null;
    readSources?: { kind: string; ref: string; revision: string; tokenCount: number | null }[];
    omittedSources?: string[];
    reason?: string;
    state: string;
    inputTokens: number;
    outputTokens: number;
    cacheReadTokens: number;
    cacheWriteTokens: number;
  };
}

interface LogPage { entries: LogEntry[]; nextBefore: number | null }

interface TeamMemberNote {
  id: string;
  kind: string;
  source: string;
  created: string;
  expires: string | null;
  areas: string[];
  text: string;
}

interface NoteRow {
  note: TeamMemberNote;
  revision: string;
  useCount: number;
  citationKey?: string;
  citationProject?: string | null;
  lastUsedAtUtc: string | null;
}

type NoteEdit = Pick<TeamMemberNote, 'kind' | 'source' | 'text'> & { expires: string; areas: string };

@Component({
  selector: 'app-team-member-memory',
  imports: [SourceCitationsComponent, DatePipe, DecimalPipe, NgTemplateOutlet, TitleCasePipe, LoadingSurfaceComponent, StatusIndicatorComponent, PendingButtonDirective, DecisionSummaryComponent, ChangePreviewComponent],
  templateUrl: './team-member-memory.html',
  styleUrl: './team-member-memory.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberMemoryComponent {
  private readonly http = inject(HttpClient);
  readonly endpoint = input.required<string>();
  readonly instanceId = input<string>();
  /** The owner preference id `<workspace>:<instance>`; its edits show their consequences first (AGT-4977). */
  readonly preferenceId = input<string>();
  readonly notePreview = signal<{ noteId: string; action: 'edit' | 'delete'; request: ChangePreviewRequest } | null>(null);
  readonly records = signal<DecisionRecord[]>([]);
  readonly lessons = signal<NoteRow[]>([]);
  readonly lessonsUnavailable = signal(false);
  readonly section = input.required<'log' | 'decisions' | 'notes'>();
  readonly copyProjects = input<readonly { id: string; displayName: string }[]>([]);
  readonly copyBusy = input(false);
  readonly verification = input<TemplateRef<unknown>>();
  readonly copyRequested = output<string>();
  readonly copyProject = signal('');
  readonly decisions = signal<TeamMemberDecision[] | null>(null);
  readonly log = signal<LogPage | null>(null);
  readonly unavailable = signal(false);
  readonly retry = signal(0);
  readonly before = signal<number | null>(null);
  readonly notes = signal<NoteRow[] | null>(null);
  readonly edit = signal<{ id: string; revision: string; fields: NoteEdit } | null>(null);
  readonly confirmingDelete = signal<string | null>(null);
  readonly pending = signal('');
  readonly message = signal('');
  readonly actionError = signal('');
  readonly proposedCard = signal<string | null>(null);

  constructor() {
    effect(onCleanup => {
      const section = this.section();
      const endpoint = this.endpoint() + '/' + section;
      this.retry();
      this.unavailable.set(false);
      this.decisions.set(null);
      this.records.set([]);
      this.lessons.set([]);
      this.lessonsUnavailable.set(false);
      this.log.set(null);
      this.notes.set(null);
      const error = () => this.unavailable.set(true);
      if (section === 'decisions') {
        const lessons = this.http.get<NoteRow[]>(this.endpoint() + '/decision-lessons').subscribe({
          next: rows => this.lessons.set(rows),
          error: () => this.lessonsUnavailable.set(true),
        });
        onCleanup(() => lessons.unsubscribe());
        const key = this.instanceId()!;
        const request = forkJoin({
          items: this.http.get<TeamMemberDecision[]>(endpoint),
          records: this.http.get<DecisionRecord[]>('/api/decision-records', { params: { place: 'team-member', key } }),
        }).subscribe({
          next: ({ items, records }) => {
            this.records.set(records);
            this.decisions.set(items.filter(item => !item.decisionId));
          },
          error,
        });
        onCleanup(() => request.unsubscribe());
      } else if (section === 'notes') {
        const request = this.http.get<NoteRow[]>(endpoint).subscribe({ next: rows => this.notes.set(rows), error });
        onCleanup(() => request.unsubscribe());
      } else {
        const before = this.before();
        const params = before === null ? new HttpParams() : new HttpParams().set('before', before);
        const request = this.http.get<LogPage>(endpoint, { params }).subscribe({
          next: page => this.log.set(page), error,
        });
        onCleanup(() => request.unsubscribe());
      }
    });
  }

  retryLoad(): void { this.retry.update(value => value + 1); }

  requestCopy(): void {
    const project = this.copyProject();
    if (!project || this.copyBusy()) return;
    this.copyRequested.emit(project);
    this.copyProject.set('');
  }

  startEdit(row: NoteRow): void {
    this.notePreview.set(null);
    const { id, kind, source, expires, areas, text } = row.note;
    this.confirmingDelete.set(null);
    this.edit.set({ id, revision: row.revision, fields: { kind, source, expires: expires ?? '', areas: areas.join(', '), text } });
  }

  updateEdit(field: keyof NoteEdit, value: string): void {
    this.notePreview.set(null);
    this.edit.update(edit => edit ? { ...edit, fields: { ...edit.fields, [field]: value } } : null);
  }

  /** An edit or deletion that touches an owner preference shows who reads the preferences before it is saved. */
  review(row: NoteRow, action: 'edit' | 'delete'): void {
    const preference = this.preferenceId();
    const kinds = [row.note.kind, action === 'edit' ? this.edit()?.fields.kind : undefined];
    if (!preference || !kinds.includes('owner-preference')) {
      void this.change(row, action);
      return;
    }
    this.notePreview.set({ noteId: row.note.id, action, request: { kind: 'owner-preference', id: preference, change: { action: 'edit' } } });
  }

  async change(row: NoteRow, action: 'edit' | 'delete' | 'propose', previewId?: string): Promise<void> {
    if (this.pending()) return;
    const endpoint = this.endpoint();
    this.pending.set(action + row.note.id);
    this.actionError.set('');
    this.message.set('');
    this.proposedCard.set(null);
    const url = endpoint + '/notes/' + encodeURIComponent(row.note.id);
    try {
      if (action === 'edit') {
        const edit = this.edit();
        if (!edit || edit.id !== row.note.id) return;
        const { fields, revision } = edit;
        await firstValueFrom(this.http.put(url, {
          ...fields, revision, expires: fields.expires || null,
          areas: fields.areas.split(',').map(area => area.trim()).filter(Boolean),
        }, { headers: changePreviewHeaders(previewId) }));
        if (endpoint !== this.endpoint()) return;
        this.edit.set(null);
        this.message.set('Edit queued for the daily Git batch.');
      } else if (action === 'delete') {
        await firstValueFrom(this.http.delete(url, { params: { revision: row.revision }, headers: changePreviewHeaders(previewId) }));
        if (endpoint !== this.endpoint()) return;
        this.confirmingDelete.set(null);
        this.message.set('Deletion queued for the daily Git batch.');
      } else {
        const card = await firstValueFrom(this.http.post<{ taskKey: string }>(url + '/propose-rule', { revision: row.revision }));
        if (endpoint !== this.endpoint()) return;
        this.proposedCard.set(card.taskKey);
      }
      this.notePreview.set(null);
      this.retryLoad();
    } catch (failure) {
      if (endpoint !== this.endpoint()) return;
      const error = failure as { error?: { message?: string; detail?: string } };
      this.actionError.set(error.error?.message ?? error.error?.detail ?? 'The note action could not be completed.');
    } finally { this.pending.set(''); }
  }

  protected readonly reasonLabel = teamMemberReasonLabel;

  label(value: string): string {
    return value.charAt(0).toUpperCase() + value.slice(1).replaceAll('-', ' ');
  }
}
