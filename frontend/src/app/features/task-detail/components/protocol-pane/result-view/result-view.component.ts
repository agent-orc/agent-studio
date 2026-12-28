import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { TaskState, type SummaryOutcome, type TaskDetail } from '../../../../../models/task.model';
import { laneTone } from '../../../../../models/lane-presentation';
import type { ProtocolVerdict } from '../protocol-verdict';
import { buildResultDocument } from '../result-document';
import { RESULT_CASE_META } from '../result-case';
import { BeautifulResultsComponent } from '../../beautiful-results/beautiful-results.component';
import type { GeneratedFileProvenanceView } from '../../generated-file-provenance.util';
import { TestEvidenceStatusComponent } from '../../../../test-evidence';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { protocolVerdictTone } from '../protocol-verdict-banner/protocol-verdict-tone';
import type { ResultMetric } from '../result-document';
import type { IconText } from '../../../../../models/icon-name';
import { IconComponent } from '../../../../../components/icon/icon.component';

const SUMMARY_OUTCOME_LABELS: Record<SummaryOutcome, string> = {
  'delivered': 'delivered',
  'delivered-via-operator-merge': 'delivered via operator merge',
  'parked-on-decision': 'parked on a decision',
  'failed': 'failed',
  'no-op': 'no change needed',
};

const SUMMARY_OUTCOME_TONES: Record<SummaryOutcome, StatusTone> = {
  'delivered': 'success',
  'delivered-via-operator-merge': 'success',
  'parked-on-decision': 'warning',
  'failed': 'danger',
  'no-op': 'neutral',
};

const METRIC_TONES: Readonly<Record<NonNullable<ResultMetric['tone']>, StatusTone | null>> = {
  ok: 'success',
  warn: 'warning',
  problem: 'danger',
  neutral: null,
};

const ASPECT_STATUS_TONES: Readonly<Record<string, StatusTone>> = {
  pass: 'success',
  warn: 'warning',
  concerns: 'warning',
  fail: 'danger',
  block: 'danger',
};

/** Indicator tone of a quality metric, or null for a plain neutral stat (AGT-3403). */
export function resultMetricTone(tone: ResultMetric['tone'] | null | undefined): StatusTone | null {
  return tone ? METRIC_TONES[tone] ?? null : null;
}

/** Tone of a raw aspect status in the Result aspect table; unknown stays neutral. */
export function resultAspectTone(status: string | null | undefined): StatusTone {
  const key = (status ?? '').trim().toLowerCase();
  return Object.hasOwn(ASPECT_STATUS_TONES, key) ? ASPECT_STATUS_TONES[key] : 'neutral';
}

/**
 * The Result view (Protocol -> Result redesign).
 *
 * Renders a finished run in the layered, shareable shape the operator asked
 * for, top to bottom:
 *
 *   1. **summary head** - the single emphasized outcome plus quiet grade /
 *      duration / tokens / commit stats, so "is this fine and how big is it?"
 *      answers at a glance;
 *   2. **overview** - a "problem -> solution" card with case-tuned labels,
 *      the one thing worth sharing;
 *   3. **detail** - the existing rich markdown body (What Was Done / Open
 *      Items / Notes / Images), delegated to <app-beautiful-results> so the
 *      redesign adds zero regression to source links, diffs, and image
 *      lightboxes.
 *
 * All structure/parse logic lives in the pure {@link buildResultDocument};
 * this component is a thin, OnPush projection of that document. Backward
 * compatible by construction: it builds the document from `status.md` + task
 * metadata, so every historical run renders without a backend change.
 */
@Component({
  selector: 'app-result-view',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [IconComponent, TooltipDirective, NgTemplateOutlet, BeautifulResultsComponent, TestEvidenceStatusComponent, StatusIndicatorComponent],
  templateUrl: './result-view.component.html',
  styleUrl: './result-view.component.scss',
})
export class ResultViewComponent {
  readonly detail = input.required<TaskDetail>();
  readonly verdict = input.required<ProtocolVerdict>();
  readonly provenance = input<GeneratedFileProvenanceView | null>(null);
  /** Icon of the copy button; the text is its accessible name and tooltip. */
  readonly copyAction = input<IconText>({ icon: 'clipboard-list', text: 'Copy protocol markdown' });

  /** Bubbled up from the detail body so the host opens the source viewer. */
  readonly openSource = output<{ path: string; line: number | null }>();
  readonly openWiki = output<string>();
  readonly openTask = output<string>();
  readonly navigateMetric = output<string>();
  readonly openDocument = output<string>();
  readonly copyRequested = output<void>();
  readonly moreActions = output<MouseEvent>();

  readonly doc = computed(() => buildResultDocument(this.detail(), this.verdict()));
  readonly caseMeta = computed(() => RESULT_CASE_META[this.doc().case.case]);
  readonly textScanHint = computed(() => this.verdict().signals.find(
    signal => signal.sourceLabel === 'text scan' && signal.label.startsWith('status text mentions:'),
  ) ?? null);
  readonly caseTone = computed(() => protocolVerdictTone(this.verdict()));

  /**
   * AGT-3873: the delivery state a generated report states first, when the
   * delivery is merged. AGT-3534 was merged and reviewed, yet its generated
   * report read only as a missing status.md under a "Pipeline failure" head.
   */
  readonly scaffoldDelivery = computed(() => {
    const info = this.detail().info;
    if (info.integration?.status !== 'integrated') return null;
    const branch = info.integration.integrationBranch || 'the integration branch';
    const reviewed = info.reviewProjection?.latestOutcome?.toLowerCase() === 'pass';
    return `The delivery is merged into ${branch}${reviewed ? ' and its review passed' : ''}.`;
  });
  readonly metricTone = resultMetricTone;
  readonly aspectTone = resultAspectTone;

  /**
   * Lane tone when the lane itself is the leading signal, else null. A card
   * parked in Human review then shows the Result header dot in the lane's own
   * colour, matching the header chip and the board column, instead of the
   * generic amber "needs-decision" tone (AGT-2715).
   */
  readonly laneTone = computed(() => {
    const lane = this.verdict().lane;
    return lane ? laneTone(lane) : null;
  });

  /**
   * Contradictions the closing Result assessment found between the card's
   * signals (AGT-3046). Empty means no block: a clean card shows nothing.
   */
  readonly inconsistencies = computed(() => {
    const state = this.detail().info.state;
    if (state === TaskState.Completed || state === TaskState.Archive) return [];
    return this.detail().summaryAssessment?.inconsistencies ?? [];
  });
  readonly assessmentOutcome = computed(() => {
    const outcome = this.detail().summaryAssessment?.outcome;
    return outcome ? SUMMARY_OUTCOME_LABELS[outcome] ?? outcome : null;
  });
  readonly assessmentTone = computed<StatusTone>(() => {
    const outcome = this.detail().summaryAssessment?.outcome;
    return (outcome && SUMMARY_OUTCOME_TONES[outcome]) || 'neutral';
  });
  readonly anyWorkMayBeLost = computed(() => this.inconsistencies().some(item => item.workMayBeLost));

  readonly latestAspectVerdicts = computed(() =>
    this.detail().info.reviewProjection?.attempts?.[0]?.aspects ?? []);

  /**
   * Which build graded the latest review attempt, when that matters: a
   * superseded worker release (AGT-2863) or a host that did not run the
   * Stable build (AGT-3689). The verdict stands; this only says who made it.
   */
  readonly gradingReleaseNotices = computed(() => {
    const attempt = this.detail().info.reviewProjection?.attempts?.[0];
    return [attempt?.workerReleaseStable, attempt?.workerReleaseSuperseded]
      .map(notice => notice?.trim())
      .filter((notice): notice is string => !!notice);
  });

  openResultReference(reference: { path: string; line: number | null }): void {
    const fileName = reference.path.split('/').pop() ?? reference.path;
    if (/^(?:aspect-[^/]+\.md|remote-review-(?:grade-)?[^/]+)$/i.test(fileName)) {
      this.openDocument.emit(fileName);
      return;
    }
    this.openSource.emit(reference);
  }
}
