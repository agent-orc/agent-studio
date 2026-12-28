import { computed, effect, inject, linkedSignal, signal, type Signal } from '@angular/core';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { Observable } from 'rxjs';
import { cardStartSummary } from '../../../models/decision-card-starts.model';
import type { DecisionCardStarts, WorkbenchDecisionResult, WorkbenchDocument } from '../../../models/project-docs.model';
import { changedQuestion, reportResponses } from '../models/decision-state.model';
import { DossierDecisionStateStore } from './dossier-decision-state.store';

/** What a page that shows a document and its rail gives the session. */
export interface DecisionSessionHost {
  readonly projectName: Signal<string>;
  readonly document: Signal<WorkbenchDocument | null>;
  /** True when no choice can change. */
  readonly locked: Signal<boolean>;
  /** Who confirms. */
  readonly actor: Signal<string>;
  /** Shows the shared answers in the document again. */
  readonly restore: () => void;
  /** After a request, successful or not: the page reads the document again. */
  readonly saved: () => void;
}

/**
 * The answers one page gives to one document: the shared choices, what is being
 * saved and what failed. The Dossier reader and the goal page use it, so a
 * document and its rail act the same in both (AGT-5555). Create it with
 * `dossierDecisionSession` while the component is built.
 */
export class DossierDecisionSession {
  private readonly store = inject(DossierDecisionStateStore);
  private readonly notifications = inject(NotificationService);

  readonly states = computed(() => {
    const document = this.host.document();
    return document ? this.store.states(this.host.projectName(), document) : [];
  });
  /** The answers the document shows. */
  readonly reportAnswers = computed(() => reportResponses(this.states()), {
    equal: (a, b) => JSON.stringify(a) === JSON.stringify(b),
  });
  /** The question last touched in the document or the rail. */
  readonly active = signal<string | null>(null);
  /** The question being saved, `all` for several at once, else null. */
  readonly busy = signal<string | null>(null);
  readonly error = signal<string | null>(null);
  private readonly documentId = computed(() => this.host.document()?.workbench.id ?? null);
  /** The cards of the last saved answer; they stay while the page reads the same document again. */
  readonly cardStarts = linkedSignal<string | null, DecisionCardStarts | null>({ source: this.documentId, computation: () => null });

  constructor(private readonly host: DecisionSessionHost) {
    effect(() => {
      this.documentId();
      this.active.set(null);
      this.error.set(null);
    });
  }

  fromReport(value: unknown): void {
    const document = this.host.document();
    if (!document || this.host.locked()) return;
    const before = this.reportAnswers();
    const after = this.store.fromReport(this.host.projectName(), document, value);
    if (!after) return;
    this.active.set(changedQuestion(before, after) ?? this.active());
    // The recorded comment stays as it is, also when it was edited inside the document.
    if (changedQuestion(this.reportAnswers(), after)) this.host.restore();
  }

  mark(change: { questionId: string; optionIds: string[] }): void {
    const document = this.host.document();
    if (!document || this.host.locked()) return;
    this.store.mark(this.host.projectName(), document, change.questionId, change.optionIds);
    this.active.set(change.questionId);
  }

  note(change: { questionId: string; note: string }): void {
    const document = this.host.document();
    if (document && !this.host.locked()) this.store.note(this.host.projectName(), document, change.questionId, change.note);
  }

  confirm(questionIds: string[]): void {
    const document = this.host.document();
    if (!document || questionIds.length === 0) return;
    this.save(questionIds, 'The decision could not be confirmed.',
      () => this.store.confirm(this.host.projectName(), document, questionIds, this.host.actor()),
      titles => titles.length === 1 ? `${titles[0]}: confirmed in the Dossier.` : `${titles.length} decisions confirmed in the Dossier.`);
  }

  addComment(change: { questionId: string; text: string }): void {
    const document = this.host.document();
    if (!document) return;
    this.save([change.questionId], 'The comment could not be saved.',
      () => this.store.addComment(this.host.projectName(), document, change.questionId, change.text, this.host.actor()),
      ([title]) => `Comment added: ${title}`);
  }

  private save(questionIds: readonly string[], failure: string, send: () => Observable<WorkbenchDecisionResult>,
    done: (titles: readonly string[]) => string): void {
    if (this.host.locked() || this.busy()) return;
    const titles = this.states().filter(item => questionIds.includes(item.questionId)).map(item => item.title);
    this.busy.set(questionIds.length === 1 ? questionIds[0] : 'all');
    this.error.set(null);
    send().subscribe({
      next: result => {
        this.busy.set(null);
        this.cardStarts.set(result.cardStarts ?? null);
        this.notifications.success([done(titles), cardStartSummary(result.cardStarts)].filter(Boolean).join(' '));
        this.host.saved();
      },
      error: response => {
        this.busy.set(null);
        this.error.set(failureMessage(response, failure));
        this.host.saved();
      },
    });
  }
}

export function dossierDecisionSession(host: DecisionSessionHost): DossierDecisionSession {
  return new DossierDecisionSession(host);
}

function failureMessage(failure: unknown, fallback: string): string {
  const body = (failure as { error?: { error?: string; message?: string } | string } | null)?.error;
  if (typeof body === 'string' && body.trim()) return body;
  if (body && typeof body === 'object') return body.error?.trim() || body.message?.trim() || fallback;
  return fallback;
}
