import { ChangeDetectionStrategy, Component, computed, effect, inject, input, linkedSignal, output, signal, viewChild } from '@angular/core';
import { NotificationService } from '@studio/ui/services/notification.service';
import { PaneTabsComponent, type PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { cardStartSummary } from '../../../../models/decision-card-starts.model';
import type { DecisionCardStarts, WorkbenchDocument } from '../../../../models/project-docs.model';
import { DECISION_OWNER, changedQuestion, reportResponses } from '../../models/decision-state.model';
import { DossierDecisionStateStore } from '../../state/dossier-decision-state.store';
import { DossierDecisionRailComponent } from '../dossier-decision-rail/dossier-decision-rail';
import { DossierReportFrameComponent } from '../dossier-report-frame/dossier-report-frame';

type RailTab = 'decisions' | 'comments';

/**
 * UI-1 (UI-D1 to UI-D3): the Report and Decisions workspace of a Dossier. The
 * delivered report fills about two thirds of the width; the decision rail sits
 * beside it and can be hidden for a full-width reading mode. Report and rail
 * share one decision state (`DossierDecisionStateStore`); Confirm records the
 * shown choices in the Dossier. Hosts add their own actions to the rail foot
 * (`[railFoot]`) and may add a comments panel (`[railComments]`).
 */
@Component({
  selector: 'app-dossier-report-workspace',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DossierReportFrameComponent, DossierDecisionRailComponent, PaneTabsComponent],
  templateUrl: './dossier-report-workspace.html',
  styleUrl: './dossier-report-workspace.scss',
})
export class DossierReportWorkspaceComponent {
  private readonly store = inject(DossierDecisionStateStore);
  private readonly notifications = inject(NotificationService);

  readonly projectName = input.required<string>();
  readonly document = input.required<WorkbenchDocument>();
  /** True when no choice can change, for example outside Human review or while the host reloads the Dossier. */
  readonly locked = input(false);
  /** Who confirms. */
  readonly actor = input(DECISION_OWNER);
  /** The number of host comments for the Comments tab; null shows no Comments tab. */
  readonly comments = input<number | null>(null);
  /** After a confirmation, successful or not: the host reloads the Dossier. */
  readonly saved = output<void>();

  private readonly frame = viewChild(DossierReportFrameComponent);

  readonly states = computed(() => this.store.states(this.projectName(), this.document()));
  readonly reportAnswers = computed(() => reportResponses(this.states()), {
    equal: (a, b) => JSON.stringify(a) === JSON.stringify(b),
  });
  readonly reading = signal(false);
  readonly tab = signal<RailTab>('decisions');
  readonly active = signal<string | null>(null);
  readonly busy = signal<string | null>(null);
  readonly error = signal<string | null>(null);
  private readonly dossierId = computed(() => this.document().workbench.id);
  /** The cards of the last confirmation; they stay while the host reloads the same Dossier. */
  readonly cardStarts = linkedSignal<string, DecisionCardStarts | null>({ source: this.dossierId, computation: () => null });
  /** The one shared tab pattern (DR-27); the counts live in the rail itself, not in the tab label. */
  readonly tabs = computed<readonly PaneTabDef[]>(() => [
    { id: 'decisions', label: 'Decisions', testid: 'dossier-rail-tab-decisions' },
    { id: 'comments', label: 'Comments', badge: this.comments() ?? 0, testid: 'dossier-rail-tab-comments' },
  ]);

  private readonly resetForDossier = effect(() => {
    void this.document().workbench.id;
    this.active.set(null);
    this.error.set(null);
  });

  selectTab(id: string): void {
    if (id === 'decisions' || id === 'comments') this.tab.set(id);
  }

  toggleReading(): void {
    this.reading.update(value => !value);
  }

  onReportChange(value: unknown): void {
    if (this.locked()) return;
    const before = this.reportAnswers();
    const after = this.store.fromReport(this.projectName(), this.document(), value);
    if (after) this.active.set(changedQuestion(before, after) ?? this.active());
  }

  mark(change: { questionId: string; optionIds: string[] }): void {
    if (this.locked()) return;
    this.store.mark(this.projectName(), this.document(), change.questionId, change.optionIds);
    this.active.set(change.questionId);
  }

  note(change: { questionId: string; note: string }): void {
    if (this.locked()) return;
    this.store.note(this.projectName(), this.document(), change.questionId, change.note);
  }

  reveal(questionId: string): void {
    this.active.set(questionId);
    this.frame()?.reveal(questionId);
  }

  confirm(questionIds: string[]): void {
    if (this.locked() || this.busy() || questionIds.length === 0) return;
    const titles = this.states().filter(item => questionIds.includes(item.questionId)).map(item => item.title);
    this.busy.set(questionIds.length === 1 ? questionIds[0] : 'all');
    this.error.set(null);
    this.store.confirm(this.projectName(), this.document(), questionIds, this.actor()).subscribe({
      next: result => {
        this.busy.set(null);
        this.cardStarts.set(result.cardStarts ?? null);
        const confirmed = titles.length === 1
          ? `${titles[0]}: confirmed in the Dossier.`
          : `${titles.length} decisions confirmed in the Dossier.`;
        this.notifications.success([confirmed, cardStartSummary(result.cardStarts)].filter(Boolean).join(' '));
        this.saved.emit();
      },
      error: failure => {
        this.busy.set(null);
        this.error.set(failureMessage(failure, 'The decision could not be confirmed.'));
        this.saved.emit();
      },
    });
  }
}

function failureMessage(failure: unknown, fallback: string): string {
  const body = (failure as { error?: { error?: string; message?: string } | string } | null)?.error;
  if (typeof body === 'string' && body.trim()) return body;
  if (body && typeof body === 'object') return body.error?.trim() || body.message?.trim() || fallback;
  return fallback;
}
