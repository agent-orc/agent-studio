import { ChangeDetectionStrategy, Component, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { AuthService } from '../../../../services/auth.service';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/pending-button.directive';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { magazineHref } from '../../../studio-shell/services/studio-route';
import type { MagazineOwnerAttention, OrchestratorLogEntry } from '../../models/orchestrator.model';

/** One width-stable row in the workspace chronological event stream. */
@Component({
  selector: 'app-orchestrator-feed-entry',
  standalone: true,
  imports: [TooltipDirective, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-feed-entry.html',
  styleUrl: './orchestrator-feed-entry.scss',
})
export class OrchestratorFeedEntryComponent {
  private readonly http = inject(HttpClient);
  readonly auth = inject(AuthService);
  readonly undoBusy = signal(false);
  readonly undone = signal(false);
  readonly undoError = signal<string | null>(null);
  async undo(event: Event): Promise<void> {
    event.stopPropagation();
    if (this.undoBusy()) return;
    this.undoBusy.set(true); this.undoError.set(null);
    try {
      await firstValueFrom(this.http.post(`/api/projects/${encodeURIComponent(this.entry().project || this.projectFallback())}/testing/undo/${this.entry().testingUndoSequence}`, {}));
      this.undone.set(true);
    } catch (failure: unknown) {
      this.undoError.set(failure instanceof HttpErrorResponse && typeof failure.error?.message === 'string'
        ? failure.error.message : 'Undo failed. Try again.');
    } finally { this.undoBusy.set(false); }
  }
  private readonly projectLookup = inject(ProjectLookupService);

  readonly entry = input.required<OrchestratorLogEntry>();
  readonly summary = input('');
  readonly projectFallback = input('Workspace');
  readonly selected = input(false);
  readonly selectRequest = output<OrchestratorLogEntry>();
  readonly projectFilterRequest = output<string>();
  readonly openTaskRequest = output<OrchestratorLogEntry>();

  select(): void {
    this.selectRequest.emit(this.entry());
  }

  filterProject(event: MouseEvent, project: string): void {
    event.stopPropagation();
    this.projectFilterRequest.emit(project);
  }

  openTask(event: MouseEvent): void {
    event.stopPropagation();
    this.openTaskRequest.emit(this.entry());
  }

  dossierHref(entry: OrchestratorLogEntry): string {
    const project = entry.project || this.projectFallback();
    const id = this.projectLookup.getProjectDisplay(project).id ?? project.toLowerCase().replace(/[^a-z0-9]+/g, '-');
    return `#/projects/${encodeURIComponent(id)}/workbenches/${encodeURIComponent(entry.dossierId || '')}`;
  }

  /** The ED-05 reader link to the exact revision the owner-attention row cites. */
  magazineLink(article: MagazineOwnerAttention): string {
    return magazineHref({ scope: article.scope, slug: article.slug, revision: article.revision }, window.location.hash);
  }

  /** Owner requests and the revision score, for example `2 asks · 96`. */
  ownerMeta(article: MagazineOwnerAttention): string {
    const asks = article.ownerItems === 1 ? '1 ask' : `${article.ownerItems} asks`;
    return article.score === null ? asks : `${asks} · ${article.score}`;
  }

  kindLabel(kind: string): string {
    return kind === 'alert' ? 'Alert'
      : kind === 'decision' ? 'Decision'
      : kind === 'action' ? 'Action'
      : kind === 'observation' ? 'Observation'
      : kind === 'intervention' ? 'Intervention'
      : kind === 'owner_action' ? 'Owner'
      : kind;
  }

  formatTime(iso: string): string {
    const date = new Date(iso);
    return Number.isNaN(date.getTime()) ? iso : date.toLocaleString('en-US');
  }

  formatClock(iso: string): string {
    const date = new Date(iso);
    return Number.isNaN(date.getTime())
      ? iso
      : date.toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
  }

  projectColor(project: string): string {
    return this.projectLookup.getProjectDisplay(project).color;
  }

  projectCode(project: string): string {
    const display = this.projectLookup.getProjectDisplay(project);
    if (display.shortCode) return display.shortCode;
    const words = display.displayName.match(/[A-Za-z0-9]+/g) ?? [];
    return words.length > 1
      ? words.slice(0, 4).map(word => word[0]).join('').toUpperCase()
      : (words[0] ?? '?').slice(0, 3).toUpperCase();
  }

}
