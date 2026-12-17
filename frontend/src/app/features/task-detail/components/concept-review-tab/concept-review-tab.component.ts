import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { catchError, map, of, switchMap } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TaskState, type PromotedConceptTask, type TaskInfo } from '../../../../models/task.model';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { TaskService } from '../../../../services/task.service';
import { DossierDecisionStateStore, DossierReportWorkspaceComponent, decisionCounts } from '../../../dossier-reader';
import { ConceptCommentPanelComponent } from '../concept-comment-panel/concept-comment-panel';
import { ConceptPreviewWorkbenchComponent } from '../concept-preview-workbench/concept-preview-workbench.component';
import {
  CONCEPT_DECIDER, approvalNote, canApproveConcept, conceptDossierPath, documentSections, followUpPrompt,
  pendingComments, type ConceptComment,
} from '../concept-review.model';

type LoadState = 'loading' | 'ready' | 'missing' | 'error';

/**
 * The Concept tab (AGT-5018, UI-1): a finished concept card is reviewed on the
 * card in the shared Report and Decisions workspace. The owner reads the
 * delivered Dossier at full width, picks and confirms each decision in the
 * report or in the decision rail (one shared state; a recommendation is not a
 * confirmation), leaves section comments for one follow-up round, and approves
 * the concept, which creates its implementation cards and accepts the card. The
 * other HTML files of the delivery open in browser frames below (AGT-5027).
 */
@Component({
  selector: 'app-concept-review-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent, PendingButtonDirective, DossierReportWorkspaceComponent, ConceptCommentPanelComponent, ConceptPreviewWorkbenchComponent],
  templateUrl: './concept-review-tab.component.html',
  styleUrl: './concept-review-tab.component.scss',
})
export class ConceptReviewTabComponent {
  private readonly tasks = inject(TaskService);
  private readonly docs = inject(ProjectDocsService);
  private readonly decisions = inject(DossierDecisionStateStore);
  private readonly notifications = inject(NotificationService);

  readonly job = input.required<TaskInfo>();
  readonly changed = output<void>();

  readonly decider = CONCEPT_DECIDER;
  readonly document = signal<WorkbenchDocument | null>(null);
  readonly loadState = signal<LoadState>('loading');
  readonly comments = signal<ConceptComment[]>([]);
  private commentSequence = 0;
  /** True from a confirmed decision until the workbench with its new revision is read again. */
  readonly refreshing = signal(false);
  readonly sending = signal(false);
  readonly approving = signal(false);
  readonly approvedCards = signal<string[] | null>(null);
  readonly error = signal<string | null>(null);
  private readonly reload = signal(0);

  /** The shared decision state of the Dossier: the same states the report, the rail and Documents show. */
  readonly states = computed(() => this.document() ? this.decisions.states(this.job().projectName, this.document()!) : []);
  readonly counts = computed(() => decisionCounts(this.states()));
  readonly sections = computed(() => this.document() ? documentSections(this.document()!) : []);
  readonly inReview = computed(() => this.job().state === TaskState.HumanReview);
  readonly approved = computed(() => this.job().state === TaskState.Completed || this.approvedCards() !== null);
  readonly locked = computed(() => !this.inReview() || this.refreshing() || this.approving() || this.approvedCards() !== null);
  readonly commentsToSend = computed(() => pendingComments(this.comments()));
  readonly canApprove = computed(() => this.loadState() === 'ready' && !this.approving() && !this.refreshing()
    && this.approvedCards() === null && canApproveConcept(this.job(), this.states()));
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
    this.comments.set([]);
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

  /** A confirmation was written or refused; the workbench with its new revision is read again. */
  confirmed(): void {
    this.refreshing.set(true);
    this.reload.update(value => value + 1);
  }

  addComment(comment: { section: string | null; text: string }): void {
    this.commentSequence += 1;
    this.comments.update(current => [...current, { id: this.commentSequence, ...comment }]);
  }

  removeComment(id: number): void {
    this.comments.update(current => current.filter(comment => comment.id !== id));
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
        this.comments.set([]);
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
    const states = this.states();
    this.approving.set(true);
    this.error.set(null);
    this.tasks.getPromoteConcept(job.id, job.watchPath).pipe(
      switchMap(plan => plan.items.length === 0 ? of(plan.promoted ?? [])
        : this.tasks.promoteConcept(job.id, [], job.watchPath).pipe(
          map(result => [...(plan.promoted ?? []), ...result.created]))),
      map(cards => cardKeys(cards)),
      switchMap(keys => this.tasks.acceptHumanReview(job.id, job.watchPath, approvalNote(document, states, keys))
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

function message(failure: unknown, fallback: string): string {
  const body = (failure as { error?: { error?: string; message?: string } | string } | null)?.error;
  if (typeof body === 'string' && body.trim()) return body;
  if (body && typeof body === 'object') return body.message?.trim() || body.error?.trim() || fallback;
  return fallback;
}
