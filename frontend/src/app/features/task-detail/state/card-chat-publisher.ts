import { DestroyRef, effect, inject, untracked, type Signal } from '@angular/core';
import type { TaskDetailPane } from '../../../core/navigation/task-detail-pane';
import { batchMemberFor } from '../../../models/batch-gate.model';
import { isDecisionCard, isDecisionOpen } from '../../../models/decision-card-presentation';
import { TaskState, type TaskDetail, type TaskInfo } from '../../../models/task.model';
import { BatchGateService } from '../../../services/batch-gate.service';
import type { CardStatement, CardTeamView } from '../../../models/card-team.model';
import { visibleTestEvidence } from '../../test-evidence';
import { CardChatFocusService } from './card-chat-focus.service';
import type { CardQuestionFacts } from './card-questions.model';

/** What the card page reads to tell the chat about itself. */
interface CardChatSource {
  detail: Signal<TaskDetail>;
  activePane: Signal<TaskDetailPane>;
  effectiveRunActive: Signal<boolean>;
  isEscalated: Signal<boolean>;
  gitCommitCount: Signal<number>;
  pipeline: Signal<{ execution: { attempt?: number } | null } | null>;
  pictures: Signal<number>;
  team: Signal<CardTeamView | null>;
}

/**
 * AGT-5860: publishes the open card, its tab and the facts behind the
 * suggested questions to {@link CardChatFocusService} while the card page is
 * open. Call it in an injection context.
 */
export function publishCardToChat(page: CardChatSource): void {
  const focus = inject(CardChatFocusService);
  const batches = inject(BatchGateService);
  effect(() => {
    const detail = page.detail();
    const info = detail.info;
    const batch = batches.state(info.projectName)();
    const card = {
      taskKey: info.displayKey ?? info.key ?? info.taskKey, taskId: info.id, watchPath: info.watchPath,
      running: page.effectiveRunActive(), tab: page.activePane(), opening: openingStatements(page.team()?.statements ?? []),
      facts: questionFacts(detail, {
        escalated: page.isEscalated(), commits: page.gitCommitCount(), pictures: page.pictures(),
        attempt: page.pipeline()?.execution?.attempt ?? 0,
        batch: batchMemberFor(batch, info.taskKey, info.key, info.displayKey, info.id) !== null,
      }),
    };
    untracked(() => focus.showCard(card));
  });
  inject(DestroyRef).onDestroy(() => focus.showCard(null));
}

/** The first member that objects, then the review lead; each once. */
export function openingStatements(statements: readonly CardStatement[]): readonly CardStatement[] {
  const objection = statements.find(item => item.state === 'objection' || item.state === 'does-not-fit');
  return statements.filter(item => item === objection || item.roleId === 'review-lead')
    .sort((a, b) => Number(b === objection) - Number(a === objection));
}

interface PageFacts {
  escalated: boolean;
  commits: number;
  pictures: number;
  attempt: number;
  batch: boolean;
}

function questionFacts(detail: TaskDetail, page: PageFacts): CardQuestionFacts {
  const info = detail.info;
  const review = info.reviewProjection;
  return {
    decisionOpen: page.escalated || waitsForPerson(info),
    acceptable: info.state === TaskState.HumanReview,
    brief: !!detail.promptMarkdown?.trim(),
    result: page.commits > 0 || !!detail.statusMarkdown?.trim(),
    changedFiles: page.commits > 0,
    tests: visibleTestEvidence(info) !== null,
    live: info.integration?.released === true || info.mergeSignal?.inRelease === true,
    mergeStopped: !!info.integration?.failure,
    batch: page.batch,
    pictures: page.pictures > 0,
    reviewed: !!detail.reviewEvidence?.length || !!review?.attempts.length,
    objections: !!review?.blockingAspects.length,
    attempts: Math.max(page.attempt, review?.rounds ?? 0),
    cost: (info.tokenSummary?.totalTokens ?? 0) > 0,
    waiters: (info.transitiveWaiters?.count ?? 0) > 0,
  };
}

function waitsForPerson(info: TaskInfo): boolean {
  return info.state === TaskState.HumanReview
    || !!info.needsInput
    || info.reviewProjection?.decisionRequired.required === true
    || (isDecisionCard(info) && isDecisionOpen(info.decision))
    || !!info.designDecisions?.some(decision => decision.choice === null);
}
