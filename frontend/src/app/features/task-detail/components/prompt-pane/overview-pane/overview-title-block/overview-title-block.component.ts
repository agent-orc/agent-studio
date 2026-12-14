import { CardWaitingLineComponent } from '../../../../../../components/card-waiting-line/card-waiting-line';
import {
  ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal,
} from '@angular/core';
import { resolveProtocolImageSrc } from '../../../protocol-pane/protocol-image-resolver';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { TaskState, TASK_SUMMARY_MAX_LENGTH, type PromoteToCodingResponse, type TaskInfo } from '../../../../../../models/task.model';
import { CreateTaskFormService, type PendingAttachment } from '../../../../../board';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { ConceptDossierNoticeComponent } from '../../../concept-dossier-notice/concept-dossier-notice.component';
import { PlanningSpawnPanelComponent } from '../../../planning-spawn-panel/planning-spawn-panel.component';
import { DeliveryClaimPanelComponent } from '../../../delivery-claim-panel/delivery-claim-panel.component';
import { ContinueRoundPanelComponent } from '../../../continue-round-panel/continue-round-panel.component';
import { HumanReviewDecisionPanelComponent } from '../../../human-review-decision-panel/human-review-decision-panel.component';
import { OffStableGradeNoticeComponent } from '../../../off-stable-grade-notice/off-stable-grade-notice.component';
import { ArchiveRequestNoticeComponent } from '../../../archive-request-notice/archive-request-notice.component';
import { ReviewerSession } from '../../../../../../services/reviewer-session.service';
import { ConceptPromotionComponent } from '../../../../../../components/concept-promotion/concept-promotion.component';
import { TaskPromptPopoverComponent } from '../../task-prompt-popover/task-prompt-popover.component';
import { DossierSliceLinkComponent } from '../../../../../../components/dossier-slice-link/dossier-slice-link';
import { laneTone } from '../../../../../../models/lane-presentation';
import { lifecyclePhaseLabel } from '../../../../../../services/lifecycle-phase.util';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskService } from '../../../../../../services/task.service';
import { laneLabel } from '../overview-pane-formatters';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { lifecyclePhaseTone } from './lifecycle-phase-tone';
import { DecisionKeyChipsComponent } from '../../../../../hover-inspector';

/** Short unique id for a seeded create-modal attachment (mirrors the dialog's own). */
function makeAttachmentId(): string {
  if (typeof crypto !== 'undefined' && 'randomUUID' in crypto) {
    return crypto.randomUUID().replace(/-/g, '').slice(0, 12);
  }
  return Math.random().toString(36).slice(2, 14);
}

/**
 * The Overview tab's hero block: the lane sub-line (lane, phase, Dossier
 * slice, prompt popover), the summary and agent brief, and the promote-to-
 * coding affordance for a finished planning task. The key, title (with its
 * rename) and project sit in the Increment 3 task header (AGT-5021).
 *
 * Split out of `overview-pane.component.ts` in AGT-2819. It owns one coherent
 * job: naming the card and acting on that naming. Nothing here reads pipeline,
 * token, or run state, which is exactly why it separates cleanly.
 */
@Component({
  selector: 'app-overview-title-block',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    CardWaitingLineComponent,
    TooltipDirective,
    ConceptDossierNoticeComponent,
    ConceptPromotionComponent,
    PlanningSpawnPanelComponent,
    DeliveryClaimPanelComponent,
    ContinueRoundPanelComponent,
    HumanReviewDecisionPanelComponent,
    OffStableGradeNoticeComponent,
    ArchiveRequestNoticeComponent,
    TaskPromptPopoverComponent,
    DisclosureMarkerComponent,
    MarkdownViewComponent,
    DossierSliceLinkComponent,
    StatusIndicatorComponent,
    DecisionKeyChipsComponent,
  ],
  templateUrl: './overview-title-block.component.html',
  styleUrl: './overview-title-block.component.scss',
})
export class OverviewTitleBlockComponent {
  readonly laneLabel = laneLabel;
  readonly laneTone = laneTone;
  readonly phaseTone = lifecyclePhaseTone;

  readonly job = input.required<TaskInfo>();
  /** Raw task prompt markdown, surfaced through the sub-line's popover. */
  readonly promptMarkdown = input<string | null | undefined>('');
  /** AGT-5028: summary and brief, scanned for decision record keys. */
  readonly decisionText = computed(() => [this.job().summary, this.promptMarkdown()].filter(Boolean).join('\n'));
  readonly isRunning = input(false);
  readonly summarySaved = output<void>();
  readonly summaryMaxLength = TASK_SUMMARY_MAX_LENGTH;
  readonly summaryDraft = signal<string | null>(null);
  readonly savingSummary = signal(false);
  private readonly briefDisclosure = signal<boolean | null>(null);
  readonly briefOpen = computed(() => this.briefDisclosure() ?? !this.job().summary);
  readonly briefImageResolver = computed(() => {
    const { id, watchPath } = this.job();
    return (src: string) => resolveProtocolImageSrc(src, id, watchPath);
  });

  private readonly taskIdentity = computed(() => this.job().taskKey);
  private readonly resetSummaryEditor = effect(() => {
    this.taskIdentity();
    // A card identity change replaces the draft and disclosure state.
    this.summaryDraft.set(null);
    this.briefDisclosure.set(null);
  });
  /**
   * The pane's live tick. Passed in rather than owned here so the phase chip's
   * elapsed wording advances on the same clock as the pipeline step timings
   * instead of on a second, unsynchronised interval.
   */
  readonly nowMs = input<number>(Date.now());

  readonly referencesChanged = output<void>();

  private readonly jobService = inject(TaskService);
  private readonly reviewer = inject(ReviewerSession);
  /** AGT-3670: a Reviewer decides the review here; a further round is a run control it lacks. */
  readonly reviewsOnly = computed(() => this.reviewer.reviewsOnly(this.job().projectName));
  private readonly notifs = inject(NotificationService);
  private readonly createForm = inject(CreateTaskFormService);

  /** In-flight guard for the promote-to-coding fetch (payload + images). */
  readonly promoting = signal(false);

  /**
   * Lanes a planning task counts as "finished successfully" for the promote
   * affordance - it has reached review or completion, not a failure / still
   * running lane. See docs/concepts/planning-research-task-kinds-2026-05.md.
   */
  private static readonly FINISHED_STATES = new Set<string>([
    TaskState.AutoReview,
    TaskState.HumanReview,
    TaskState.Escalated,
    TaskState.Completed,
  ]);

  /**
   * A concept card after sight review whose Dossier is linked offers
   * Create implementation cards. Accepting the concept stays a separate move.
   */
  readonly canPromoteConcept = computed(() => {
    const job = this.job();
    return job.mode === 'concept'
      && (job.state === TaskState.HumanReview || job.state === TaskState.Completed)
      && !!job.conceptDossier?.repoRelativePath?.trim();
  });
  /**
   * "Promote to coding task" is offered only on a planning task whose latest
   * run finished. Research tasks are read-only reports by design and never show
   * it; coding tasks have nothing to promote to.
   */
  readonly canPromote = computed(() =>
    this.job().mode === 'planning'
    && OverviewTitleBlockComponent.FINISHED_STATES.has(this.job().state),
  );

  /**
   * Fetch the pre-fill draft for this planning task, pull each copyable image
   * down as a blob (so the create modal can re-upload it byte-for-byte), then
   * open the create-task modal seeded with that draft. The modal stays the
   * single source of truth for the create UX.
   */
  promote(): void {
    if (this.promoting() || !this.canPromote()) return;
    const job = this.job();
    this.promoting.set(true);
    this.jobService.getPromoteToCoding(job.id, job.watchPath).subscribe({
      next: (payload) => {
        void this.fetchPromoteAttachments(payload).then((attachments) => {
          this.createForm.openPromotePlanning(payload, attachments);
          this.promoting.set(false);
        });
      },
      error: () => {
        this.promoting.set(false);
        this.notifs.warning(
          'Could not prepare a coding task from this planning report. Try again in a moment.',
          'Promote failed',
        );
      },
    });
  }

  /**
   * Download each promote attachment as a File wrapped in a PendingAttachment.
   * A single failed image is skipped (the rest still come along) rather than
   * failing the whole promotion.
   */
  private async fetchPromoteAttachments(payload: PromoteToCodingResponse): Promise<PendingAttachment[]> {
    const pending: PendingAttachment[] = [];
    for (const ref of payload.attachments) {
      try {
        const res = await fetch(ref.url);
        if (!res.ok) continue;
        const blob = await res.blob();
        const file = new File([blob], ref.fileName, { type: blob.type || 'image/png' });
        pending.push({
          id: makeAttachmentId(),
          file,
          alt: ref.fileName,
          previewUrl: URL.createObjectURL(blob),
        });
      } catch {
        // Skip this image; keep the rest of the promotion intact.
      }
    }
    return pending;
  }

  toggleBrief(): void {
    this.briefDisclosure.set(!this.briefOpen());
  }

  saveSummary(): void {
    const draft = this.summaryDraft();
    if (draft === null || draft.length > this.summaryMaxLength || this.isRunning() || this.savingSummary()) return;
    const job = this.job();
    this.savingSummary.set(true);
    this.jobService.setJobSummary(job.id, draft.trim() || null, job.watchPath).subscribe({
      next: () => {
        this.savingSummary.set(false);
        if (this.job().taskKey !== job.taskKey) return;
        this.summaryDraft.set(null);
        this.briefDisclosure.set(null);
        this.summarySaved.emit();
      },
      error: () => {
        this.savingSummary.set(false);
        this.notifs.warning('The summary could not be saved. Try again.', 'Summary save failed');
      },
    });
  }

  phaseLabel(phase: string | null | undefined, entered?: string | null, steerSince?: string | null): string | null {
    return lifecyclePhaseLabel(phase, entered, steerSince, this.nowMs());
  }
}
