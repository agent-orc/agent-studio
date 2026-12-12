import { CurrencyPipe, DatePipe, DecimalPipe, NgTemplateOutlet, TitleCasePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Subscription } from 'rxjs';
import { magazineHref, teamHref } from '../../studio-shell/services/studio-route';
import { decisionChoice, decisionRecordUrl, sourceRows, type DecisionContext, type DecisionCost, type DecisionRecord } from '../decision-record';

@Component({
  selector: 'app-decision-record-view',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, TitleCasePipe, DecimalPipe, CurrencyPipe, NgTemplateOutlet,
    LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './decision-record-view.component.html',
  styleUrl: './decision-record-view.component.scss',
})
export class DecisionRecordViewComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly id = input.required<string>();
  protected readonly record = signal<DecisionRecord | null>(null);
  protected readonly context = signal<DecisionContext | null>(null);
  protected readonly cost = signal<DecisionCost | null>(null);
  protected readonly error = signal('');
  protected readonly contextError = signal(false);
  protected readonly costError = signal(false);
  protected readonly choice = decisionChoice;
  protected readonly sources = computed(() => sourceRows(this.record()?.deciders ?? []));
  protected readonly teamVersions = computed(() => this.record()?.versions?.filter(version => version.kind === 'team') ?? []);
  protected readonly replacement = signal('');
  protected readonly reason = signal('');
  protected readonly saving = signal(false);
  protected readonly saveError = signal('');
  protected readonly saved = signal(false);
  protected readonly alternatives = computed(() => this.record()?.options.filter(option => option.id !== this.record()?.choice) ?? []);
  protected readonly showOverride = computed(() => this.context()?.canOverride && this.record()?.status !== 'open'
    && (this.alternatives().length > 0 || !this.record()?.options.length));
  protected readonly visiblePlaces = computed(() => {
    const record = this.record();
    const context = this.context();
    if (!record) return [];
    const places = record.places;
    const project = record.project ? encodeURIComponent(record.project) : null;
    const documents = [...new Set([...(places?.documentPaths ?? []), ...(places?.dossierPaths ?? []),
      ...(places?.dossierEntries ?? []).map(entry => entry.path)])];
    const articles = context?.articles ?? [];
    return [
      ...(places?.cardKeys ?? []).map(card => ({ kind: 'Card', label: card, href: this.cardLink(card) })),
      ...documents.map(path => ({ kind: 'Document', label: path, href: project
        ? `#/projects/${project}/wiki?page=${encodeURIComponent(path.replace(/^docs\//, ''))}` : null })),
      ...(places?.teamMemberIds ?? []).map(id => ({
        kind: 'Team member', label: id, href: teamHref({ kind: 'team', teamMemberId: id, workspaceId: context?.workspace ?? undefined }),
      })),
      ...articles.map(article => ({ kind: 'Magazine', label: article.title, href: magazineHref(article) })),
      ...(places?.magazineSlugs ?? []).filter(slug => !articles.some(article => article.slug === slug))
        .map(slug => ({ kind: 'Magazine', label: slug, href: null })),
    ];
  });
  private readonly reloads = signal(0);

  constructor() {
    effect(onCleanup => {
      const url = decisionRecordUrl(this.id());
      this.reloads();
      this.record.set(null);
      this.context.set(null);
      this.cost.set(null);
      this.error.set('');
      this.contextError.set(false);
      this.costError.set(false);
      this.replacement.set('');
      this.reason.set('');
      this.saved.set(false);
      this.saveError.set('');
      const requests = new Subscription();
      requests.add(this.http.get<DecisionRecord>(url).subscribe({
        next: value => {
          this.record.set(value);
          requests.add(this.http.get<DecisionContext>(url + '/context').subscribe({
            next: context => this.context.set(context),
            error: () => this.contextError.set(true),
          }));
          requests.add(this.http.get<DecisionCost>(url + '/cost').subscribe({
            next: cost => this.cost.set(cost),
            error: () => this.costError.set(true),
          }));
        },
        error: (error: HttpErrorResponse) => this.error.set(error.status === 404
          ? 'Decision record is unavailable.' : 'The decision record could not be loaded.'),
      }));
      onCleanup(() => requests.unsubscribe());
    });
  }

  protected reload(): void { this.reloads.update(value => value + 1); }

  protected cardLink(card: string): string { return '#/tasks/' + encodeURIComponent(card); }

  protected duration(milliseconds: number): string {
    if (milliseconds < 1000) return `${milliseconds} ms`;
    const seconds = Math.floor(milliseconds / 1000);
    const minutes = Math.floor(seconds / 60);
    const hours = Math.floor(minutes / 60);
    const parts = [hours ? `${hours} h` : '', minutes % 60 ? `${minutes % 60} min` : '',
      seconds % 60 ? `${seconds % 60} s` : ''];
    return parts.filter(Boolean).join(' ');
  }

  protected saveOverride(): void {
    const record = this.record();
    const choice = this.replacement().trim();
    const reason = this.reason().trim();
    if (!record || !this.showOverride() || this.saving() || !choice || choice === record.choice || !reason) return;
    this.saving.set(true);
    this.saved.set(false);
    this.saveError.set('');
    this.http.post<DecisionRecord>(decisionRecordUrl(record.id) + '/override', {
      expectedSteps: record.timeline.length, choice, reason,
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: updated => {
        if (this.record()?.id === record.id) {
          this.record.set(updated);
          this.replacement.set('');
          this.reason.set('');
          this.saved.set(true);
        }
        this.saving.set(false);
      },
      error: (error: HttpErrorResponse) => {
        this.saving.set(false);
        if (this.record()?.id === record.id) this.saveError.set(error.error?.message ?? 'The override could not be saved.');
      },
    });
  }
}
