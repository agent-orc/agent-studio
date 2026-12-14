import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { catchError, map, of, switchMap } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TaskState, type PromotedConceptTask, type TaskInfo } from '../../../../models/task.model';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { TaskService } from '../../../../services/task.service';
import { WorkbenchDecisionStore } from '../../../../services/workbench-decision.store';
import { ConceptDecisionBlockComponent } from '../concept-decision-block/concept-decision-block.component';
import { ConceptDocumentReaderComponent } from '../concept-document-reader/concept-document-reader.component';
import { ConceptPreviewWorkbenchComponent } from '../concept-preview-workbench/concept-preview-workbench.component';
import {
  CONCEPT_DECIDER, approvalNote, canApproveConcept, conceptBlocks, conceptDossierPath, decidedCount,
  documentParagraphs, followUpPrompt, pendingComments, responsesWithChoice, type ConceptBlock,
} from '../concept-review.model';

type LoadState = 'loading' | 'ready' | 'missing' | 'error';

/**
 * The Concept tab (AGT-5018): a finished concept card is reviewed on the card. The
 * owner decides the workbench decisions as blocks, comments on the delivered
 * document per paragraph (one follow-up round), and approves the concept, which
 * creates its implementation cards and accepts the card. The HTML previews of
 * the delivery open in embedded browser frames below the decisions (AGT-5027).
 */
@Component({
  selector: 'app-concept-review-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent, ConceptDecisionBlockComponent, ConceptDocumentReaderComponent, ConceptPreviewWorkbenchComponent],
  templateUrl: './concept-review-tab.component.html',
  styleUrl: './concept-review-tab.component.scss',
})
export class ConceptReviewTabComponent {
  private readonly tasks = inject(TaskService);
  private readonly docs = inject(ProjectDocsService);
  private readonly decisions = inject(WorkbenchDecisionStore);
  private readonly notifications = inject(NotificationService);

  readonly job = input.required<TaskInfo>();
  readonly changed = output<void>();

  readonly decider = CONCEPT_DECIDER;
  readonly document = signal<WorkbenchDocument | null>(null);
  readonly loadState = signal<LoadState>('loading');
  readonly comments = signal<Record<number, string>>({});
  readonly pendingBlock = signal<string | null>(null);
  /** True from a saved decision until the workbench with its new revision is read again. */
  readonly refreshing = signal(false);
  readonly sending = signal(false);
  readonly approving = signal(false);
  readonly approvedCards = signal<string[] | null>(null);
  readonly error = signal<string | null>(null);
  private readonly reload = signal(0);

  readonly blocks = computed(() => this.document() ? conceptBlocks(this.document()!) : []);
  readonly paragraphs = computed(() => this.document() ? documentParagraphs(this.document()!) : []);
  readonly decided = computed(() => decidedCount(this.blocks()));
  readonly inReview = computed(() => this.job().state === TaskState.HumanReview);
  readonly approved = computed(() => this.job().state === TaskState.Completed || this.approvedCards() !== null);
  readonly commentsToSend = computed(() => pendingComments(this.paragraphs(), this.comments()));
  readonly canApprove = computed(() => this.loadState() === 'ready' && !this.approving() && !this.refreshing()
    && this.approvedCards() === null && canApproveConcept(this.job(), this.blocks()));
  readonly canSend = computed(() => this.loadState() === 'ready' && !this.sending()
    && this.inReview() && this.commentsToSend().length > 0);
  readonly runCost = computed(() => {
    const cost = this.job().tokenSummary?.estimatedApiCostUsd;
    return typeof cost === 'number' ? `$${cost.toFixed(2)}` : null;
  });

  /** The card, its Dossier and its lane; a change reloads the workbench, a refresh does not. */
  readonly cardKey = computed(() => this.job().taskKey ?? this.job().id);
  private readonly source = computed(() => {
    const job = this.job();
    const path = conceptDossierPath(job);
    return path ? { project: job.projectName, path, state: job.state } : null;
  }, { equal: (a, b) => a?.project === b?.project && a?.path === b?.path && a?.state === b?.state });

  private readonly resetForCard = effect(() => {
    void this.cardKey();
    this.document.set(null);
    this.refreshing.set(false);
    this.comments.set({});
    this.approvedCards.set(null);
    this.error.set(null);
  });

  private readonly load = effect(onCleanup => {
    void this.reload();
    const source = this.source();
    if (!source) {
      this.loadState.set('missing');
      return;
    }
    if (!untracked(this.document)) this.loadState.set('loading');
    const subscription = this.docs.getWorkbenchOverview(source.project).pipe(
      switchMap(overview => {
        const match = overview.items.find(item => item.projectName === source.project
          && item.workbench.entryPath.toLowerCase() === source.path.toLowerCase());
        return match ? this.docs.getWorkbench(source.project, match.workbench.id) : of(null);
      }),
    ).subscribe({
      next: document => {
        this.document.set(document);
        this.loadState.set(document ? 'ready' : 'missing');
        this.refreshing.set(false);
      },
      error: () => {
        this.loadState.set('error');
        this.refreshing.set(false);
      },
    });
    onCleanup(() => subscription.unsubscribe());
  });

  decide(block: ConceptBlock, optionIds: string[]): void {
    const document = this.document();
    if (!document || this.pendingBlock() || this.refreshing()) return;
    this.pendingBlock.set(block.id);
    this.error.set(null);
    this.decisions.recordChoices(this.job().projectName, document.workbench.id, {
      operationId: operationId(),
      outcome: 'record-only',
      expectedRevision: document.revision,
      expectedFingerprint: document.fingerprint,
      actor: CONCEPT_DECIDER,
      archiveReason: null,
      task: null,
      responses: responsesWithChoice(this.blocks(), block.id, optionIds),
    }).subscribe({
      next: () => {
        this.pendingBlock.set(null);
        this.refreshing.set(true);
        this.reload.update(value => value + 1);
        this.notifications.success(`${block.title}: decision saved in the Dossier.`);
      },
      error: failure => {
        this.pendingBlock.set(null);
        this.error.set(message(failure, 'The decision could not be saved.'));
        this.refreshing.set(true);
        this.reload.update(value => value + 1);
      },
    });
  }

  comment(change: { index: number; text: string }): void {
    this.comments.update(current => ({ ...current, [change.index]: change.text }));
  }

  sendComments(): void {
    const document = this.document();
    const comments = this.commentsToSend();
    if (!document || !this.canSend()) return;
    const job = this.job();
    this.sending.set(true);
    this.error.set(null);
    this.tasks.continueJob(job.id, followUpPrompt(document, comments), job.watchPath,
      undefined, undefined, undefined, undefined, 'concept', 'Concept review comments').subscribe({
      next: response => {
        this.sending.set(false);
        this.comments.set({});
        this.notifications.success(`${comments.length} ${comments.length === 1 ? 'comment' : 'comments'} sent as one follow-up round (${response.status}).`);
        this.changed.emit();
      },
      error: failure => {
        this.sending.set(false);
        this.error.set(message(failure, 'The follow-up round could not start.'));
      },
    });
  }

  approve(): void {
    const document = this.document();
    if (!document || !this.canApprove()) return;
    const job = this.job();
    const blocks = this.blocks();
    this.approving.set(true);
    this.error.set(null);
    this.tasks.getPromoteConcept(job.id, job.watchPath).pipe(
      switchMap(plan => plan.items.length === 0 ? of(plan.promoted ?? [])
        : this.tasks.promoteConcept(job.id, [], job.watchPath).pipe(
          map(result => [...(plan.promoted ?? []), ...result.created]))),
      map(cards => cardKeys(cards)),
      switchMap(keys => this.tasks.acceptHumanReview(job.id, job.watchPath, approvalNote(document, blocks, keys))
        .pipe(map(() => keys))),
      catchError(failure => {
        this.error.set(message(failure, 'The concept could not be approved.'));
        return of(null);
      }),
    ).subscribe(keys => {
      this.approving.set(false);
      if (!keys) return;
      this.approvedCards.set(keys);
      this.notifications.success(keys.length > 0
        ? `Concept approved. Implementation cards: ${keys.join(', ')}.`
        : 'Concept approved. The Dossier proposes no implementation cards.');
      this.changed.emit();
    });
  }
}

function cardKeys(cards: readonly PromotedConceptTask[]): string[] {
  return [...new Set(cards.map(card => card.taskKey?.trim() || card.jobId))];
}

function operationId(): string {
  const random = globalThis.crypto?.randomUUID?.() ?? `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
  return `concept-review-${random}`;
}

function message(failure: unknown, fallback: string): string {
  const body = (failure as { error?: { error?: string; message?: string } | string } | null)?.error;
  if (typeof body === 'string' && body.trim()) return body;
  if (body && typeof body === 'object') return body.message?.trim() || body.error?.trim() || fallback;
  return fallback;
}
