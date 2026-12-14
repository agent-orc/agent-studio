import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { CHANGE_PREVIEW_URL, ChangePreviewComponent, type ChangePreview, type ChangePreviewRequest, type RelationChoice } from '../../change-impact';

/** A serving team member that can take over a relation. */
export interface HandoverHolder { id: string; label: string }

/** What the retirement sends: the preview it showed, the successor and a holder or none per relation. */
export interface Handover { previewId: string; successor: string | null; relations: RelationChoice[] }

/** The holder choice that follows the successor. */
const SUCCESSOR = 'successor';

/**
 * AGT-4984 (owner decision X9): retiring asks for a successor and, for each relation the
 * preview lists, a new holder or none. Notes and goals follow the successor. The consequences
 * are previewed again with the choices, so a fixed limit blocks until its relation is reassigned.
 */
@Component({
  selector: 'app-team-member-handover',
  imports: [ChangePreviewComponent],
  templateUrl: './team-member-handover.html',
  styleUrl: './team-member-handover.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberHandoverComponent {
  private readonly http = inject(HttpClient);
  readonly workspaceId = input.required<string>();
  readonly memberId = input.required<string>();
  /** Serving members of the workspace that may hold a relation. */
  readonly holders = input<readonly HandoverHolder[]>([]);
  readonly confirmLabel = input('Retire');
  readonly busy = input(false);
  readonly confirmed = output<Handover>();
  readonly cancelled = output<void>();
  protected readonly base = signal<ChangePreview | null>(null);
  protected readonly failed = signal(false);
  protected readonly successor = signal('');
  protected readonly choices = signal<Record<string, string>>({});
  protected readonly others = computed(() => this.holders().filter(holder => holder.id !== this.memberId()));
  protected readonly relations = computed(() => this.base()?.unheldRelations ?? []);
  protected readonly request = computed<ChangePreviewRequest>(() => ({
    kind: 'team-member', id: this.memberId(), workspaceId: this.workspaceId(),
    change: { action: 'retire', successor: this.successor() || null, relations: this.relationChoices() },
  }));

  constructor() {
    effect(onCleanup => {
      const request: ChangePreviewRequest = { kind: 'team-member', id: this.memberId(), workspaceId: this.workspaceId(),
        change: { action: 'retire' } };
      this.base.set(null); this.failed.set(false); this.successor.set(''); this.choices.set({});
      const call = this.http.post<ChangePreview>(CHANGE_PREVIEW_URL, request).subscribe({
        next: preview => {
          this.base.set({ ...preview, unheldRelations: preview.unheldRelations ?? [], successors: preview.successors ?? [] });
          this.successor.set(preview.successors?.[0]?.id ?? '');
        },
        error: () => this.failed.set(true),
      });
      onCleanup(() => call.unsubscribe());
    });
  }

  protected key(relation: { team: string; kind: string; subject: string }): string {
    return `${relation.team}|${relation.kind}|${relation.subject}`;
  }

  protected choice(relation: { team: string; kind: string; subject: string }): string {
    return this.choices()[this.key(relation)] ?? SUCCESSOR;
  }

  protected choose(relation: { team: string; kind: string; subject: string }, holder: string): void {
    this.choices.update(current => ({ ...current, [this.key(relation)]: holder }));
  }

  protected confirm(previewId: string): void {
    this.confirmed.emit({ previewId, successor: this.successor() || null, relations: this.relationChoices() });
  }

  /** Every listed relation is sent: the chosen holder, the successor, or none. */
  private relationChoices(): RelationChoice[] {
    return this.relations().map(relation => {
      const chosen = this.choice(relation);
      return { team: relation.team, kind: relation.kind, subject: relation.subject,
        newHolder: chosen === SUCCESSOR ? this.successor() || null : chosen || null };
    });
  }
}
