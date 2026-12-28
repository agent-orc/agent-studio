import { computed, effect, inject, linkedSignal, signal, untracked, type Signal } from '@angular/core';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { Observable } from 'rxjs';
import type { WorkbenchDecisionResult, WorkbenchDocument } from '../../../models/project-docs.model';
import { changedQuestion, reportResponses } from '../models/decision-state.model';
import { DossierDeciderService } from './dossier-decider.service';
import { DossierDecisionStateStore } from './dossier-decision-state.store';

interface DecisionDeskHost {
  readonly projectName: Signal<string>;
  readonly document: Signal<WorkbenchDocument | null>;
  /** True when no choice can change. */
  readonly locked: Signal<boolean>;
  /** After a write, successful or not: the host reads the Dossier again. */
  readonly saved: () => void;
}

/**
 * Report and decision rail of one shown Dossier over the shared decision state:
 * the Dossier reader and the goal page answer questions through it. Call it
 * where a component initialises its fields.
 */
export function dossierDecisionDesk(host: DecisionDeskHost) {
  const store = inject(DossierDecisionStateStore);
  const decider = inject(DossierDeciderService);
  const notifications = inject(NotificationService);

  /** The Dossier with the answers of the last write, until the host has read it again. */
  const document = linkedSignal(() => host.document());
  const states = computed(() => {
    const shown = document();
    return shown ? store.states(host.projectName(), shown) : [];
  });
  const reportAnswers = computed(() => reportResponses(states()), { equal: (a, b) => JSON.stringify(a) === JSON.stringify(b) });
  const active = signal<string | null>(null);
  const busy = signal<string | null>(null);
  const error = signal<string | null>(null);
  const id = computed(() => host.document()?.workbench.id);

  effect(() => {
    id();
    active.set(null);
    error.set(null);
  });

  /** The shown Dossier while its answers can change. */
  const open = () => host.locked() ? null : untracked(document);

  function write(name: string, request: Observable<WorkbenchDecisionResult>, done: string): void {
    const written = id();
    busy.set(name);
    error.set(null);
    request.subscribe({
      next: result => {
        busy.set(null);
        notifications.success(done);
        if (written !== id()) return;
        document.update(shown => shown && result.responses ? {
          ...shown, revision: result.revision, fingerprint: result.fingerprint,
          workbench: { ...shown.workbench, recordedResponses: result.responses },
        } : shown);
        host.saved();
      },
      error: failure => {
        busy.set(null);
        if (written !== id()) return;
        error.set(failureMessage(failure, 'The decision could not be saved.'));
        host.saved();
      },
    });
  }

  return {
    states, reportAnswers, busy: busy.asReadonly(), error: error.asReadonly(), active,

    reportChanged(value: unknown): void {
      const shown = open();
      if (!shown) return;
      const before = reportAnswers();
      const after = store.fromReport(host.projectName(), shown, value);
      if (after) active.set(changedQuestion(before, after) ?? active());
    },

    mark(change: { questionId: string; optionIds: string[] }): void {
      const shown = open();
      if (!shown) return;
      store.mark(host.projectName(), shown, change.questionId, change.optionIds);
      active.set(change.questionId);
    },

    note(change: { questionId: string; note: string }): void {
      const shown = open();
      if (shown) store.note(host.projectName(), shown, change.questionId, change.note);
    },

    confirm(questionIds: string[]): void {
      const shown = open();
      if (!shown || busy() || questionIds.length === 0) return;
      const titles = states().filter(item => questionIds.includes(item.questionId)).map(item => item.title);
      write(questionIds.length === 1 ? questionIds[0] : 'all', store.confirm(host.projectName(), shown, questionIds, decider.name()),
        titles.length === 1 ? `${titles[0]}: confirmed in the Dossier.` : `${titles.length} decisions confirmed in the Dossier.`);
    },

    addNote(change: { questionId: string; note: string }): void {
      const shown = open();
      if (!shown || busy() || !change.note.trim()) return;
      write(change.questionId, store.addNote(host.projectName(), shown, change.questionId, change.note, decider.name()),
        'The comment is saved in the Dossier.');
    },
  };
}

function failureMessage(failure: unknown, fallback: string): string {
  const body = (failure as { error?: { error?: string; message?: string } | string } | null)?.error;
  if (typeof body === 'string' && body.trim()) return body;
  if (body && typeof body === 'object') return body.error?.trim() || body.message?.trim() || fallback;
  return fallback;
}
